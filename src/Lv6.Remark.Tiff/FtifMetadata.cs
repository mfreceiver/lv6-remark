using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace Lv6.Remark.Tiff;

internal static class FtifMetadata
{
    internal const int StringLimit = 256;
    internal const int ManifestLimit = 64 << 10;
    private const int TraceLimit = 16 << 20;
    private const int CompressedTraceLimit = 17 << 20;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly JsonSerializerOptions ManifestJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    internal static string ReadAscii(TiffDirectory directory, ushort tag, int maxLength)
    {
        var entry = directory.Require(tag);
        if (entry.Type != 2 || entry.Count < 2)
            throw TiffFile.Invalid($"TIFF 标签 {tag} 不是 ASCII 字符串。");

        ValidatePayload(directory, entry);
        byte[] bytes = entry.Bytes(maxLength);
        if (bytes[^1] != 0 || !IsAscii(bytes.AsSpan(0, bytes.Length - 1), tag == TiffCodec.Manifest))
            throw TiffFile.Invalid($"TIFF 标签 {tag} 的 ASCII 字符串无效。");

        return Encoding.ASCII.GetString(bytes, 0, bytes.Length - 1);
    }

    private static bool IsAscii(ReadOnlySpan<byte> bytes, bool allowJsonWhitespace)
    {
        foreach (byte value in bytes)
        {
            if (value is < 32 or > 126 && !(allowJsonWhitespace && value is 9 or 10 or 13))
                return false;
        }

        return true;
    }

    internal static void ValidateAppVersion(string version)
    {
        if (string.IsNullOrEmpty(version) || version.Length >= StringLimit
            || !version.All(ch => ch is >= ' ' and <= '~'))
            throw TiffFile.Invalid("应用版本必须为简短的 ASCII 字符串。");
    }

    internal static bool HasSignature(TiffDirectory directory)
    {
        int length = TiffCodec.SignatureValue.Length + 1;
        if (!directory.Entries.TryGetValue(TiffCodec.Signature, out var entry) ||
            entry.Type != 2 || entry.Count != (ulong)length)
            return false;

        try
        {
            ValidatePayload(directory, entry);
            byte[] raw = entry.Bytes(length);
            return raw[^1] == 0 &&
                Encoding.ASCII.GetString(raw, 0, length - 1) == TiffCodec.SignatureValue;
        }
        catch (FtifException)
        {
            return false;
        }
    }

    internal static ushort ReadVersion(TiffDirectory directory)
    {
        var entry = directory.Require(TiffCodec.Version);
        entry.Require(3, 1);
        return (ushort)entry.Unsigned(0);
    }

    internal static string? ReadAppVersion(TiffDirectory directory) =>
        directory.Entries.ContainsKey(TiffCodec.AppVersion)
            ? ReadAscii(directory, TiffCodec.AppVersion, StringLimit) : null;

    internal static Manifest ReadManifest(TiffDirectory directory, FtifLimits limits)
    {
        string raw = ReadAscii(directory, TiffCodec.Manifest, ManifestLimit);
        try
        {
            using var json = JsonDocument.Parse(raw, new JsonDocumentOptions { MaxDepth = 4 });
            var value = json.RootElement;
            if (value.ValueKind != JsonValueKind.Object)
                throw InvalidManifest();

            var names = new HashSet<string>();
            foreach (var property in value.EnumerateObject())
            {
                if (property.Name is not ("v" or "canvas" or "base" or "trace" or "composite")
                    || !names.Add(property.Name))
                    throw InvalidManifest();
            }

            if (names.Count != 5 || value.GetProperty("v").GetInt32() != 1)
                throw InvalidManifest();

            var canvas = value.GetProperty("canvas");
            if (canvas.GetArrayLength() != 2)
                throw InvalidManifest();

            int width = canvas[0].GetInt32();
            int height = canvas[1].GetInt32();
            if (width <= 0 || height <= 0)
                throw InvalidManifest();

            PixelBuffer.ByteLength(width, height, PixelLayout.Rgb24, limits.MaxPixels);
            return new Manifest(1, [width, height], ReadHash(value, "base"), ReadHash(value, "trace"),
                ReadHash(value, "composite"));
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            throw InvalidManifest(ex);
        }
    }

    private static string ReadHash(JsonElement value, string name)
    {
        string? hash = value.GetProperty(name).GetString();
        if (hash?.Length != 71 || !hash.StartsWith("sha256:", StringComparison.Ordinal))
            throw InvalidManifest();

        foreach (char ch in hash.AsSpan(7))
        {
            if (ch is not (>= '0' and <= '9' or >= 'a' and <= 'f'))
                throw InvalidManifest();
        }

        return hash;
    }

    private static FtifException InvalidManifest(Exception? inner = null)
        => new(FtifError.InvalidDirectory, "无法验证工程清单。", inner);

    internal static string SerializeManifest(Manifest value) => JsonSerializer.Serialize(value, ManifestJson);

    internal static byte[] SnapshotTrace(ReadOnlyMemory<byte> trace, FtifLimits limits)
    {
        if (trace.Length > Math.Min(limits.MaxTraceBytes, TraceLimit))
            throw TraceTooLarge();

        return trace.ToArray();
    }

    internal static byte[] PackTrace(ReadOnlySpan<byte> trace, FtifLimits limits, CancellationToken ct)
    {
        if (trace.Length > Math.Min(limits.MaxTraceBytes, TraceLimit))
            throw TraceTooLarge();

        ValidateUtf8(trace);
        using var buffer = new MemoryStream();
        using (var deflate = new DeflateStream(buffer, CompressionLevel.Optimal, leaveOpen: true))
        {
            while (!trace.IsEmpty)
            {
                ct.ThrowIfCancellationRequested();
                int count = Math.Min(64 << 10, trace.Length);
                deflate.Write(trace[..count]);
                trace = trace[count..];
            }
        }

        if (buffer.Length > Math.Min(limits.MaxCompressedTraceBytes, CompressedTraceLimit))
            throw TraceTooLarge();

        return buffer.ToArray();
    }

    internal static byte[] ReadTrace(TiffDirectory directory, FtifLimits limits, CancellationToken ct)
    {
        var entry = directory.Require(TiffCodec.Trace);
        if (entry.Type != 7 || entry.Count == 0)
            throw new FtifException(FtifError.InvalidTrace, "压缩轨迹标签无效。");

        ValidatePayload(directory, entry);
        int allowed = Math.Min(limits.MaxTraceBytes, TraceLimit);
        int compressedLimit = Math.Min(limits.MaxCompressedTraceBytes, CompressedTraceLimit);
        using var source = new DeflateInput(entry.Bytes(compressedLimit));
        using var deflate = new DeflateStream(source, CompressionMode.Decompress);
        using var output = new MemoryStream();
        var scratch = new byte[64 << 10];
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                int count = deflate.Read(scratch, 0, (int)Math.Min(scratch.Length, allowed - output.Length + 1));
                if (count == 0)
                    break;
                if (count > allowed - output.Length)
                    throw TraceTooLarge();

                output.Write(scratch, 0, count);
            }
        }
        catch (InvalidDataException ex)
        {
            throw new FtifException(FtifError.InvalidTrace, "轨迹 Deflate 数据损坏或不完整。", ex);
        }

        byte[] trace = output.ToArray();
        ValidateUtf8(trace);
        return trace;
    }

    private static void ValidateUtf8(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty || bytes.StartsWith("\uFEFF"u8))
            throw new FtifException(FtifError.InvalidTrace, "轨迹必须为无 BOM 的 UTF-8 字节。");

        try
        {
            StrictUtf8.GetCharCount(bytes);
        }
        catch (DecoderFallbackException ex)
        {
            throw new FtifException(FtifError.InvalidTrace, "轨迹必须为无 BOM 的 UTF-8 字节。", ex);
        }
    }

    private static FtifException TraceTooLarge()
        => new(FtifError.LimitExceeded, "图像或轨迹超过允许的大小。");

    private static void ValidatePayload(TiffDirectory directory, TiffEntry entry)
    {
        if (entry.ExternalRange() is { } range && range.Overlaps(directory.Range))
            throw TiffFile.Invalid("TIFF 标签数据与父目录重叠。");
    }

    private sealed class DeflateInput(byte[] bytes) : MemoryStream(bytes, writable: false)
    {
        // DeflateStream 在记录尚未结束时也可返回 EOF。要求它自己读到 Deflate 结束标志。
        public override int Read(byte[] buffer, int offset, int count) => Check(base.Read(buffer, offset, count), count);
        public override int Read(Span<byte> buffer) => Check(base.Read(buffer), buffer.Length);

        private static int Check(int read, int requested) => read != 0 || requested == 0 ? read
            : throw new InvalidDataException("Deflate 数据提前结束。");
    }
}
