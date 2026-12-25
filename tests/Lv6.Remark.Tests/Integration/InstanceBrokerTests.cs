using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Lv6.Remark.App;
using Lv6.Remark.Hosting;
using Lv6.Remark.Hosting.Diagnostics;
using Lv6.Remark.Tests.Infrastructure;
using Xunit;

namespace Lv6.Remark.Tests.Integration;

/// <summary>使用独立命名空间验证单实例协议与重新选主所需的系统句柄行为。</summary>
[Collection(SettingsDiagnosticCollection.Name)]
public sealed class InstanceBrokerTests
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task BrokerForwardsRequestsAndAllowsNewPrimaryAfterExit()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        string scope = $"lv6-test-{Guid.NewGuid():N}";
        var request = InstanceRequest.ForPath(Path.GetFullPath("批注.ftif"));
        using (var primary = new Mutex(false, scope, out bool firstInstance))
        using (var broker = new InstanceBroker(scope))
        {
            Assert.True(firstInstance);
            using (var secondary = new Mutex(false, scope, out bool secondInstance))
                Assert.False(secondInstance);

            Assert.Null(InstanceBroker.ExplainStatus(
                (await InstanceBroker.TryForwardAsync(request, timeout.Token, scope))!.Value, request.Path));
            Assert.Equal(request, await broker.Incoming.ReadAsync(timeout.Token));

            broker.StopAccepting();
            byte? status = await InstanceBroker.TryForwardAsync(request, timeout.Token, scope);
            Assert.Contains("退出", InstanceBroker.ExplainStatus(status!.Value, request.Path));
        }

        Assert.Null(await InstanceBroker.TryForwardAsync(request, timeout.Token, scope));
        using var nextPrimary = new Mutex(false, scope, out bool reElected);
        Assert.True(reElected);
        using var nextBroker = new InstanceBroker(scope);
        var activate = InstanceRequest.ForPath(null);
        Assert.Equal((byte)1, await InstanceBroker.TryForwardAsync(activate, timeout.Token, scope));
        Assert.Equal(activate, await nextBroker.Incoming.ReadAsync(timeout.Token));
    }

    [Fact]
    public async Task QueuedClientSurvivesPreviousExchangeCompletion()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var ct = timeout.Token;
        string scope = $"lv6-test-{Guid.NewGuid():N}";
        using var broker = new InstanceBroker(scope);
        using var first = new NamedPipeClientStream(".", scope, PipeDirection.InOut, PipeOptions.Asynchronous);
        using var second = new NamedPipeClientStream(".", scope, PipeDirection.InOut, PipeOptions.Asynchronous);
        await first.ConnectAsync(ct);
        byte[] header = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(header, 65_537);
        await first.WriteAsync(header.AsMemory(0, 3), ct);

        // Unix 可在第一帧尚未收齐时完成排队连接。Windows 单实例管道需等前一客户端退出。
        Task queued = second.ConnectAsync(ct);
        if (!OperatingSystem.IsWindows())
            await queued;
        await first.WriteAsync(header.AsMemory(3), ct);
        await first.ReadExactlyAsync(header.AsMemory(0, 1), ct);
        Assert.Equal((byte)3, header[0]);
        first.Close();

        await queued;
        var valid = InstanceRequest.ForPath(null);
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(valid, WebJson);
        BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
        await second.WriteAsync(header, ct);
        await second.WriteAsync(payload, ct);
        await second.ReadExactlyAsync(header.AsMemory(0, 1), ct);
        Assert.Equal((byte)1, header[0]);
        Assert.Equal(valid, await broker.Incoming.ReadAsync(ct));
        Assert.False(broker.Incoming.TryRead(out _));
    }

    [Fact]
    public async Task BrokerRejectsInvalidRequestsAndStillAcceptsTheNextClient()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        string scope = $"lv6-test-{Guid.NewGuid():N}";
        using var broker = new InstanceBroker(scope);
        var ct = timeout.Token;

        var invalid = new InstanceRequest(1, "open", "relative.ftif");
        Assert.Equal((byte)3, await InstanceBroker.TryForwardAsync(invalid, ct, scope));
        string root = Path.GetPathRoot(Path.GetFullPath("test"))!;
        var oversized = InstanceRequest.ForPath(root + new string('a', 65_536));
        Assert.Equal((byte)3, await InstanceBroker.TryForwardAsync(oversized, ct, scope));

        using (var client = new NamedPipeClientStream(".", scope, PipeDirection.InOut, PipeOptions.Asynchronous))
        {
            await client.ConnectAsync(ct);
            byte[] header = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(header, 65_537);
            await client.WriteAsync(header, ct);
            await client.ReadExactlyAsync(header.AsMemory(0, 1), ct);
            Assert.Equal((byte)3, header[0]);
        }

        Assert.False(broker.Incoming.TryRead(out _));
        var valid = InstanceRequest.ForPath(null);
        Assert.Equal((byte)1, await InstanceBroker.TryForwardAsync(valid, ct, scope));
        Assert.Equal(valid, await broker.Incoming.ReadAsync(ct));
    }

    [Fact]
    public async Task SecondaryGrantsForegroundPermissionAndCarriesTheResultWithTheRequest()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        string scope = $"lv6-test-{Guid.NewGuid():N}";
        using var broker = new InstanceBroker(scope);
        var grantedTo = new List<uint>();
        var permission = new InstanceForegroundPermission(
            _ => ((uint?)4242, null),
            processId =>
            {
                grantedTo.Add(processId);
                return null;
            });
        var request = InstanceRequest.ForPath(null);

        Assert.Equal((byte)1, await InstanceBroker.TryForwardAsync(request, timeout.Token, scope, permission));

        // 先把前台权限交给主实例的进程号，请求的其余内容照旧送达。
        Assert.Equal([4242u], grantedTo);
        InstanceRequest received = await broker.Incoming.ReadAsync(timeout.Token);
        Assert.Equal(InstanceForegroundGrant.GrantedOutcome, received.Foreground?.Outcome);
        Assert.Equal(4242u, received.Foreground?.ProcessId);
        Assert.Null(received.Foreground?.Error);
        Assert.Equal(request with { Foreground = received.Foreground }, received);
    }

    [Fact]
    public async Task SecondaryReportsADeniedForegroundPermissionWithTheSystemErrorCode()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        string scope = $"lv6-test-{Guid.NewGuid():N}";
        using var broker = new InstanceBroker(scope);
        var permission = new InstanceForegroundPermission(_ => ((uint?)77, null), _ => 5);
        var request = InstanceRequest.ForPath(Path.GetFullPath("批注.ftif"));

        Assert.Equal((byte)1, await InstanceBroker.TryForwardAsync(request, timeout.Token, scope, permission));

        // 授权被拒不影响转交：结果连同系统错误码带回主实例。
        InstanceRequest received = await broker.Incoming.ReadAsync(timeout.Token);
        Assert.Equal(InstanceForegroundGrant.DeniedOutcome, received.Foreground?.Outcome);
        Assert.Equal(77u, received.Foreground?.ProcessId);
        Assert.Equal(5, received.Foreground?.Error);
        Assert.Equal(request with { Foreground = received.Foreground }, received);
    }

    [Fact]
    public async Task SecondaryStillForwardsTheRequestWhenThePrimaryProcessIdIsUnavailable()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        string scope = $"lv6-test-{Guid.NewGuid():N}";
        using var broker = new InstanceBroker(scope);
        int allowCalls = 0;
        var permission = new InstanceForegroundPermission(
            _ => (null, 87),
            _ =>
            {
                allowCalls++;
                return null;
            });
        var request = InstanceRequest.ForPath(null);

        Assert.Equal((byte)1, await InstanceBroker.TryForwardAsync(request, timeout.Token, scope, permission));

        // 取不到进程号就不授权（不能把权限交给随便一个进程），请求照常送达。
        Assert.Equal(0, allowCalls);
        InstanceRequest received = await broker.Incoming.ReadAsync(timeout.Token);
        Assert.Equal(InstanceForegroundGrant.NoProcessIdOutcome, received.Foreground?.Outcome);
        Assert.Null(received.Foreground?.ProcessId);
        Assert.Equal(87, received.Foreground?.Error);
        Assert.Equal(request with { Foreground = received.Foreground }, received);
    }

    [Theory]
    [InlineData(InstanceForegroundGrant.GrantedOutcome, EditorDiagnosticLevel.Information, "foreground-permission-granted", 4242u, null, "已授予主实例（进程 4242）")]
    [InlineData(InstanceForegroundGrant.DeniedOutcome, EditorDiagnosticLevel.Warning, "foreground-permission-denied", 4242u, 5, "系统拒绝（进程 4242，错误码 5）")]
    [InlineData(InstanceForegroundGrant.NoProcessIdOutcome, EditorDiagnosticLevel.Warning, "foreground-permission-no-process-id", null, 87, "取不到主实例的进程号（错误码 87）")]
    [InlineData(InstanceForegroundGrant.FailedOutcome, EditorDiagnosticLevel.Error, "foreground-permission-failed", null, -2147467259, "调用异常（-2147467259）")]
    public void PrimaryLogsTheForegroundGrantOutcome(
        string outcome, EditorDiagnosticLevel level, string result, uint? processId, int? error, string detail)
    {
        var events = new ConcurrentQueue<EditorDiagnosticEvent>();
        using var diagnosticsScope = DiagnosticsSinkScope.Install(events.Enqueue);
        InstanceForegroundReport.ReportGrant(new InstanceForegroundGrant { Outcome = outcome, ProcessId = processId, Error = error });

        // 结果进诊断日志：授权成功记一条信息，失败带系统错误码记警告或错误。
        EditorDiagnosticEvent recorded = Assert.Single(events);
        Assert.Equal(level, recorded.Level);
        Assert.Equal(nameof(InstanceBroker), recorded.Source);
        Assert.Equal(result, recorded.Operation?.Result);
        Assert.Contains(detail, recorded.Message);
    }

    [Fact]
    public void PrimaryLogsNothingWithoutAForegroundGrant()
    {
        var events = new ConcurrentQueue<EditorDiagnosticEvent>();
        using var diagnosticsScope = DiagnosticsSinkScope.Install(events.Enqueue);
        // 非 Windows 平台没有授权这回事；旧版二次启动或字段不合法时也不该冒出日志。
        InstanceForegroundReport.ReportGrant(null);
        InstanceForegroundReport.ReportGrant(new InstanceForegroundGrant());
        InstanceForegroundReport.ReportGrant(new InstanceForegroundGrant { Outcome = "something-else" });

        Assert.Empty(events);
    }

    [Fact]
    public async Task SecondaryDropsOptionalForegroundFieldWhen10950CharChinesePathExceedsLimit()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        string scope = $"lv6-test-{Guid.NewGuid():N}";
        using var broker = new InstanceBroker(scope);

        string root = Path.GetPathRoot(Path.GetFullPath("test"))!;
        const int targetLength = 10_950;
        const int chineseCount = 10_901;
        string path = root + new string('中', chineseCount) + new string('a', targetLength - root.Length - chineseCount);
        Assert.Equal(targetLength, path.Length);

        var request = InstanceRequest.ForPath(path);
        byte[] baseBytes = JsonSerializer.SerializeToUtf8Bytes(request, WebJson);
        byte[] withGrantBytes = JsonSerializer.SerializeToUtf8Bytes(
            request with { Foreground = new InstanceForegroundGrant { Outcome = InstanceForegroundGrant.GrantedOutcome, ProcessId = 4242 } },
            WebJson);
        Assert.True(baseBytes.Length <= 65_536, $"Base payload was {baseBytes.Length} bytes.");
        Assert.True(withGrantBytes.Length > 65_536, $"Granted payload was {withGrantBytes.Length} bytes.");
        Assert.DoesNotContain("\"foreground\"", Encoding.UTF8.GetString(baseBytes), StringComparison.Ordinal);

        var grantedTo = new List<uint>();
        var permission = new InstanceForegroundPermission(
            _ => ((uint?)4242, null),
            pid =>
            {
                grantedTo.Add(pid);
                return null;
            });

        Assert.Equal((byte)1, await InstanceBroker.TryForwardAsync(request, timeout.Token, scope, permission));
        Assert.Equal([4242u], grantedTo);
        InstanceRequest received = await broker.Incoming.ReadAsync(timeout.Token);
        Assert.Equal(path, received.Path);
        Assert.Null(received.Foreground);
    }

    [Fact]
    public async Task SecondaryPreservesForegroundAtExactLimitAndDropsItAtLimitPlusOne()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        string scope = $"lv6-test-{Guid.NewGuid():N}";
        using var broker = new InstanceBroker(scope);

        string root = Path.GetPathRoot(Path.GetFullPath("test"))!;
        var expectedGrant = new InstanceForegroundGrant
        {
            Outcome = InstanceForegroundGrant.GrantedOutcome,
            ProcessId = 4242
        };

        string exactPath = BuildPathForExactGrantedFrameLength(root, expectedGrant, 65_536);
        string overPath = BuildPathForExactGrantedFrameLength(root, expectedGrant, 65_537);

        var exactRequest = InstanceRequest.ForPath(exactPath);
        var overRequest = InstanceRequest.ForPath(overPath);
        Assert.Equal(65_536, JsonSerializer.SerializeToUtf8Bytes(exactRequest with { Foreground = expectedGrant }, WebJson).Length);
        Assert.Equal(65_537, JsonSerializer.SerializeToUtf8Bytes(overRequest with { Foreground = expectedGrant }, WebJson).Length);
        Assert.True(JsonSerializer.SerializeToUtf8Bytes(overRequest, WebJson).Length <= 65_536);

        var permission = new InstanceForegroundPermission(_ => ((uint?)4242, null), _ => null);

        Assert.Equal((byte)1, await InstanceBroker.TryForwardAsync(exactRequest, timeout.Token, scope, permission));
        InstanceRequest exactReceived = await broker.Incoming.ReadAsync(timeout.Token);
        Assert.Equal(exactPath, exactReceived.Path);
        Assert.Equal(InstanceForegroundGrant.GrantedOutcome, exactReceived.Foreground?.Outcome);
        Assert.Equal(4242u, exactReceived.Foreground?.ProcessId);
        Assert.Null(exactReceived.Foreground?.Error);

        Assert.Equal((byte)1, await InstanceBroker.TryForwardAsync(overRequest, timeout.Token, scope, permission));
        InstanceRequest overReceived = await broker.Incoming.ReadAsync(timeout.Token);
        Assert.Equal(overPath, overReceived.Path);
        Assert.Null(overReceived.Foreground);
    }

    [Fact]
    public async Task BrokerAcceptsLegacyPayloadExactlyAtLimitWithoutForegroundField()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        string scope = $"lv6-test-{Guid.NewGuid():N}";
        using var broker = new InstanceBroker(scope);

        string root = Path.GetPathRoot(Path.GetFullPath("test"))!;
        int emptyPayloadLength = JsonSerializer.SerializeToUtf8Bytes(InstanceRequest.ForPath(root), WebJson).Length;
        string maxPath = root + new string('a', 65_536 - emptyPayloadLength);
        var request = InstanceRequest.ForPath(maxPath);

        byte[] serialized = JsonSerializer.SerializeToUtf8Bytes(request, WebJson);
        Assert.Equal(65_536, serialized.Length);
        Assert.DoesNotContain("\"foreground\"", Encoding.UTF8.GetString(serialized), StringComparison.Ordinal);

        // 空授权沿用旧帧形状；即使尝试附加授权超限也会回退到原请求并被接收端接受。
        Assert.Equal((byte)1, await InstanceBroker.TryForwardAsync(request, timeout.Token, scope, new InstanceForegroundPermission()));
        InstanceRequest first = await broker.Incoming.ReadAsync(timeout.Token);
        Assert.Equal(maxPath, first.Path);
        Assert.Null(first.Foreground);

        var permission = new InstanceForegroundPermission(_ => ((uint?)4242, null), _ => null);
        Assert.Equal((byte)1, await InstanceBroker.TryForwardAsync(request, timeout.Token, scope, permission));
        InstanceRequest second = await broker.Incoming.ReadAsync(timeout.Token);
        Assert.Equal(maxPath, second.Path);
        Assert.Null(second.Foreground);
    }

    [Fact]
    public async Task SecondaryForwardsGrantedFrameWithinLimitWithoutNullErrorProperty()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        string scope = $"lv6-test-{Guid.NewGuid():N}";
        using var broker = new InstanceBroker(scope);

        string path = Path.GetFullPath("授权成功.ftif");
        var request = InstanceRequest.ForPath(path);
        var permission = new InstanceForegroundPermission(_ => ((uint?)5150, null), _ => null);

        Assert.Equal((byte)1, await InstanceBroker.TryForwardAsync(request, timeout.Token, scope, permission));

        InstanceRequest received = await broker.Incoming.ReadAsync(timeout.Token);
        Assert.Equal(path, received.Path);
        Assert.Equal(InstanceForegroundGrant.GrantedOutcome, received.Foreground?.Outcome);
        Assert.Equal(5150u, received.Foreground?.ProcessId);
        Assert.Null(received.Foreground?.Error);
        string json = JsonSerializer.Serialize(received, WebJson);
        Assert.DoesNotContain("\"error\"", json, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("", null)]
    [InlineData(",\"foreground\":null", null)]
    [InlineData(",\"foreground\":\"bad\"", null)]
    [InlineData(",\"foreground\":123", null)]
    [InlineData(",\"foreground\":{\"outcome\":99}", null)]
    [InlineData(",\"foreground\":{\"outcome\":\"granted\",\"processId\":\"bad\"}", null)]
    [InlineData(",\"foreground\":{\"outcome\":\"unknown\",\"extra\":true}", "unknown")]
    public async Task BrokerAcceptsValidRequestWhenOptionalForegroundFieldIsMalformedOrUnknown(string extraJson, string? expectedOutcome)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        string scope = $"lv6-test-{Guid.NewGuid():N}";
        using var broker = new InstanceBroker(scope);
        string path = Path.GetFullPath("兼容.ftif");
        string escapedPath = JsonEncodedText.Encode(path).ToString();
        string payload = $"{{\"version\":1,\"action\":\"open\",\"path\":\"{escapedPath}\"{extraJson}}}";

        Assert.Equal((byte)1, await SendRawFrameAsync(scope, payload, timeout.Token));
        InstanceRequest received = await broker.Incoming.ReadAsync(timeout.Token);
        Assert.Equal(path, received.Path);
        Assert.Equal(expectedOutcome, received.Foreground?.Outcome);

        // 核心请求字段类型错误仍必须拒绝。
        Assert.Equal((byte)3, await SendRawFrameAsync(scope, "{\"version\":\"bad\",\"action\":\"activate\",\"path\":null,\"foreground\":{\"outcome\":\"granted\"}}", timeout.Token));
        Assert.False(broker.Incoming.TryRead(out _));
    }

    [Fact]
    public async Task BrokerRejectsMalformedRootPropertyNameWithoutClosingListenerAndStillAcceptsTheNextClient()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        string scope = $"lv6-test-{Guid.NewGuid():N}";
        using var broker = new InstanceBroker(scope);

        Assert.Equal((byte)3, await SendRawFrameAsync(scope, """{"version":1,"action":"activate","\uD800":null}""", timeout.Token));
        Assert.False(broker.Incoming.TryRead(out _));

        Assert.Equal((byte)1, await SendRawFrameAsync(scope, """{"version":1,"action":"activate","path":null}""", timeout.Token));
        InstanceRequest received = await broker.Incoming.ReadAsync(timeout.Token);
        Assert.Equal(InstanceRequest.ForPath(null), received);
    }

    [Fact]
    public void PrimaryReportsKnownFactsOnlyForActivationOutcomeAndIsolatesQueryExceptions()
    {
        var events = new ConcurrentQueue<EditorDiagnosticEvent>();
        using var diagnosticsScope = DiagnosticsSinkScope.Install(events.Enqueue);
        // 1. 目标缺句柄：不查前台也不造假 0x0 / 进程 0。
        int foregroundCalls = 0;
        int pidCalls = 0;
        InstanceForegroundReport.ReportActivationOutcome(
            () => 0,
            () => { foregroundCalls++; return 0; },
            _ => { pidCalls++; return (0u, 0u); });
        Assert.Equal(0, foregroundCalls);
        Assert.Equal(0, pidCalls);
        EditorDiagnosticEvent unknownTarget = Assert.Single(events);
        Assert.Equal(EditorDiagnosticLevel.Warning, unknownTarget.Level);
        Assert.Equal("instance-activate-unknown", unknownTarget.Operation?.Result);
        Assert.DoesNotContain("0x0", unknownTarget.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("进程 0", unknownTarget.Message, StringComparison.Ordinal);
        events.Clear();

        // 2. 目标已取得前台。
        InstanceForegroundReport.ReportActivationOutcome(() => 0x100, () => 0x100, _ => (0u, 0u));
        EditorDiagnosticEvent fg = Assert.Single(events);
        Assert.Equal(EditorDiagnosticLevel.Information, fg.Level);
        Assert.Equal("instance-activate-foreground", fg.Operation?.Result);
        events.Clear();

        // 3. 空前台 HWND：不查 PID，不报 0x0 或进程 0。
        InstanceForegroundReport.ReportActivationOutcome(
            () => 0x100,
            () => 0,
            _ => { pidCalls++; return (0u, 0u); });
        Assert.Equal(0, pidCalls);
        EditorDiagnosticEvent noFg = Assert.Single(events);
        Assert.Equal(EditorDiagnosticLevel.Warning, noFg.Level);
        Assert.Equal("instance-activate-background", noFg.Operation?.Result);
        Assert.Contains("当前无前台窗口", noFg.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("0x0", noFg.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("进程 0", noFg.Message, StringComparison.Ordinal);
        events.Clear();

        // 4. 前台为其他有效 HWND。
        InstanceForegroundReport.ReportActivationOutcome(() => 0x100, () => 0x200, _ => (11u, 4321u));
        EditorDiagnosticEvent otherFg = Assert.Single(events);
        Assert.Equal(EditorDiagnosticLevel.Warning, otherFg.Level);
        Assert.Equal("instance-activate-background", otherFg.Operation?.Result);
        Assert.Contains("0x200", otherFg.Message, StringComparison.Ordinal);
        Assert.Contains("进程 4321", otherFg.Message, StringComparison.Ordinal);
        events.Clear();

        // 5. 前台 HWND 已失效（GetWindowThreadProcessId 返回 0）：只报已知句柄，不报进程 0。
        InstanceForegroundReport.ReportActivationOutcome(() => 0x100, () => 0x200, _ => (0u, 0u));
        EditorDiagnosticEvent staleFg = Assert.Single(events);
        Assert.Equal(EditorDiagnosticLevel.Warning, staleFg.Level);
        Assert.Equal("instance-activate-background", staleFg.Operation?.Result);
        Assert.Contains("0x200", staleFg.Message, StringComparison.Ordinal);
        Assert.Contains("进程未知", staleFg.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("进程 0", staleFg.Message, StringComparison.Ordinal);
        events.Clear();

        // 6. 诊断查询抛异常时隔离，不拦截后续导航。
        InstanceForegroundReport.ReportActivationOutcome(
            () => 0x100,
            () => throw new InvalidOperationException("simulated query failure"),
            _ => (0u, 0u));
        EditorDiagnosticEvent queryFailed = Assert.Single(events);
        Assert.Equal(EditorDiagnosticLevel.Warning, queryFailed.Level);
        Assert.Equal("instance-activate-check-failed", queryFailed.Operation?.Result);
        Assert.Equal(typeof(InvalidOperationException).FullName, queryFailed.ExceptionType);
    }

    private static string BuildPathForExactGrantedFrameLength(string root, InstanceForegroundGrant grant, int targetBytes)
    {
        // 每个 '中' 在 WebJson 下序列化为 6 字节（\u4E2D），每个 'a' 为 1 字节；先用中文逼近再补 'a' 精确对齐目标字节数。
        string prefix = root + new string('中', 10_880);
        int prefixBytes = JsonSerializer.SerializeToUtf8Bytes(
            InstanceRequest.ForPath(prefix) with { Foreground = grant },
            WebJson).Length;
        int remainingAscii = targetBytes - prefixBytes;
        Assert.True(remainingAscii >= 0, $"Prefix payload was {prefixBytes} bytes, exceeding {targetBytes}.");
        return prefix + new string('a', remainingAscii);
    }

    private static async Task<byte> SendRawFrameAsync(string scope, string json, CancellationToken ct)
    {
        byte[] payload = Encoding.UTF8.GetBytes(json);
        using var client = new NamedPipeClientStream(".", scope, PipeDirection.InOut, PipeOptions.Asynchronous);
        await client.ConnectAsync(ct);
        byte[] header = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
        await client.WriteAsync(header, ct);
        await client.WriteAsync(payload, ct);
        await client.FlushAsync(ct);
        await client.ReadExactlyAsync(header.AsMemory(0, 1), ct);
        return header[0];
    }
}
