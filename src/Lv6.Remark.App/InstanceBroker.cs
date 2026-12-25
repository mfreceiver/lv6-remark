using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using Lv6.Remark.Hosting;

namespace Lv6.Remark.App;

internal sealed record InstanceRequest(
    int Version,
    string Action,
    string? Path,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] InstanceForegroundGrant? Foreground = null)
{
    internal static InstanceRequest ForPath(string? path) =>
        new(1, path is null ? "activate" : "open", path);

    internal bool IsValid() => Version == 1 && (Action switch
    {
        "activate" => Path is null,
        "open" => Path is not null && System.IO.Path.IsPathFullyQualified(Path) && !Path.Contains('\0'),
        _ => false
    });
}

internal sealed class InstanceBroker : IDisposable
{
    private const int MessageLimit = 64 * 1024;
    private const byte Accepted = 1;
    private const byte Exiting = 2;
    private const byte Invalid = 3;
    private static readonly JsonSerializerOptions Protocol = new(JsonSerializerDefaults.Web);
    private readonly CancellationTokenSource _stop = new();
    private readonly Channel<InstanceRequest> _incoming = Channel.CreateUnbounded<InstanceRequest>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
    private readonly Task _listener;

    public InstanceBroker(string? pipeName = null)
    {
        _listener = ListenAsync(pipeName ?? Scope);
    }

    private static string Scope { get; } = MakeScope();
    public static string MutexName => OperatingSystem.IsWindows() ? $@"Local\{Scope}" : Scope;
    public ChannelReader<InstanceRequest> Incoming => _incoming.Reader;

    private static string MakeScope()
    {
        string identity = Environment.UserName;
        if (OperatingSystem.IsWindows())
        {
            using var user = WindowsIdentity.GetCurrent();
            using var process = Process.GetCurrentProcess();
            identity = $"{user.User?.Value ?? user.Name}:{process.SessionId}";
        }

        return $"{ProductInfo.TechnicalName}-{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..24]}";
    }

    /// <param name="foreground">转交前把前台权限交给主实例用的接缝；为空时取当前平台的默认实现（非 Windows 不做事）。</param>
    internal static async Task<byte?> TryForwardAsync(InstanceRequest request, CancellationToken ct, string? pipeName = null,
        InstanceForegroundPermission? foreground = null)
    {
        InstanceRequest baseRequest = request.Foreground is null ? request : request with { Foreground = null };
        byte[] baseBytes = JsonSerializer.SerializeToUtf8Bytes(baseRequest, Protocol);
        if (baseBytes.Length > MessageLimit)
        {
            return Invalid;
        }

        using var pipe = new NamedPipeClientStream(".", pipeName ?? Scope, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            // A short connect time allows re-election when the old instance has exited.
            await pipe.ConnectAsync(250, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return null;
        }

        // 连上之后、转交之前把前台权限交给主实例：主实例收到请求会调前台窗口接口，而它自己多半没有这项权限。
        // 授权只是附带结果，任何失败都照常转交；若附加诊断字段后超出上限，丢弃可选字段并发送原请求。
        InstanceForegroundGrant? grant;
        try
        {
            grant = (foreground ?? InstanceForegroundPermission.Default).Grant(pipe.SafePipeHandle);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            grant = new InstanceForegroundGrant { Outcome = InstanceForegroundGrant.FailedOutcome, Error = ex.HResult };
        }

        byte[] bytes = baseBytes;
        InstanceForegroundGrant? effectiveGrant = grant ?? request.Foreground;
        if (effectiveGrant is not null)
        {
            byte[] enrichedBytes = JsonSerializer.SerializeToUtf8Bytes(baseRequest with { Foreground = effectiveGrant }, Protocol);
            if (enrichedBytes.Length <= MessageLimit)
            {
                bytes = enrichedBytes;
            }
        }

        if (bytes.Length > MessageLimit)
        {
            return Invalid;
        }

        byte[] header = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(header, bytes.Length);
        await pipe.WriteAsync(header, ct).ConfigureAwait(false);
        await pipe.WriteAsync(bytes, ct).ConfigureAwait(false);
        await pipe.FlushAsync(ct).ConfigureAwait(false);
        await pipe.ReadExactlyAsync(header.AsMemory(0, 1), ct).ConfigureAwait(false);
        return header[0];
    }

    internal static string? ExplainStatus(byte status, string? path) => status switch
    {
        Accepted => null,
        Exiting => "程序正在退出，请稍后重新打开。",
        _ => path is null ? "已有实例暂未响应，请稍后重试。" :
            $"无法将“{path}”交给正在运行的 {ProductInfo.Name}。请切换到该窗口后重试。"
    };

    private async Task ListenAsync(string pipeName)
    {
        while (!_stop.IsCancellationRequested)
        {
            bool connected = false;
            try
            {
                using var server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                while (!_stop.IsCancellationRequested)
                {
                    await server.WaitForConnectionAsync(_stop.Token).ConfigureAwait(false);
                    connected = true;
                    // Finish one client exchange even if application shutdown has started.
                    using var exchange = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    await ReceiveAsync(server, exchange.Token).ConfigureAwait(false);
                    if (OperatingSystem.IsWindows())
                        break;

                    // Unix 监听套接字可能已有排队连接。只断开当前会话，销毁监听端会重置下一位客户端。
                    server.Disconnect();
                    connected = false;
                }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                bool clientDisconnected = connected && ex is IOException or OperationCanceledException;
                if (!clientDisconnected)
                    EditorServices.ReportError(nameof(InstanceBroker), "单实例监听失败，将重试。", ex);

                // 单个客户端中断或监听故障均可重试。
                try
                {
                    await Task.Delay(clientDisconnected ? 20 : 1000, _stop.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (_stop.IsCancellationRequested)
                {
                    break;
                }
            }
        }
    }

    private async Task ReceiveAsync(Stream server, CancellationToken ct)
    {
        byte[] header = new byte[sizeof(int)];
        await server.ReadExactlyAsync(header, ct).ConfigureAwait(false);
        int size = BinaryPrimitives.ReadInt32LittleEndian(header);
        byte status = Invalid;
        if (size is > 0 and <= MessageLimit)
        {
            var bytes = new byte[size];
            await server.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
            try
            {
                var request = ParseRequest(bytes);
                if (request is not null)
                {
                    status = _incoming.Writer.TryWrite(request) ? Accepted : Exiting;
                }
            }
            catch (JsonException)
            {
            }
        }

        header[0] = status;
        await server.WriteAsync(header.AsMemory(0, 1), ct).ConfigureAwait(false);
        await server.FlushAsync(ct).ConfigureAwait(false);
    }

    private static InstanceRequest? ParseRequest(ReadOnlyMemory<byte> bytes)
    {
        using var document = JsonDocument.Parse(bytes);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        int? version = null;
        string? action = null;
        string? path = null;
        JsonElement? foregroundElement = null;

        foreach (var property in document.RootElement.EnumerateObject())
        {
            string name;
            try
            {
                name = property.Name;
            }
            catch (InvalidOperationException)
            {
                // JsonProperty.Name 在遇到未配对 UTF-16 代理项时抛 InvalidOperationException；按无效帧拒绝，不断开监听管道。
                return null;
            }

            if (string.Equals(name, "version", StringComparison.OrdinalIgnoreCase))
            {
                version = property.Value.Deserialize<int>(Protocol);
            }
            else if (string.Equals(name, "action", StringComparison.OrdinalIgnoreCase))
            {
                action = property.Value.Deserialize<string?>(Protocol);
            }
            else if (string.Equals(name, "path", StringComparison.OrdinalIgnoreCase))
            {
                path = property.Value.Deserialize<string?>(Protocol);
            }
            else if (string.Equals(name, "foreground", StringComparison.OrdinalIgnoreCase))
            {
                foregroundElement = property.Value;
            }
        }

        if (version is not { } parsedVersion || action is null)
        {
            return null;
        }

        var candidate = new InstanceRequest(parsedVersion, action, path);
        if (!candidate.IsValid())
        {
            return null;
        }

        InstanceForegroundGrant? foreground = null;
        if (foregroundElement is { ValueKind: JsonValueKind.Object } fg)
        {
            try
            {
                foreground = fg.Deserialize<InstanceForegroundGrant>(Protocol);
            }
            catch (JsonException)
            {
            }
        }

        return foreground is null ? candidate : candidate with { Foreground = foreground };
    }

    public void StopAccepting() => _incoming.Writer.TryComplete();

    public void Dispose()
    {
        StopAccepting();
        _stop.Cancel();
        try
        {
            _listener.GetAwaiter().GetResult();
        }
        finally
        {
            _stop.Dispose();
        }
    }
}
