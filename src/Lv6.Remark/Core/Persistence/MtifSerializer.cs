using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Lv6.Remark.Localization;
using Lv6.Remark.Tiff;

namespace Lv6.Remark.Core.Persistence;

/// <summary>Serializes and validates standalone UTF-8 JSONC <c>.mtif</c> annotation migration files.</summary>
public interface IMtifSerializer
{
    byte[] Serialize(AnnotationTrace trace, FtifLimits limits);
    AnnotationTrace Deserialize(ReadOnlyMemory<byte> utf8, FtifLimits limits);
}

/// <summary>
/// Wraps the strict v1 <see cref="ITraceSerializer"/> payload in an outer <c>.mtif</c> JSONC envelope.
/// Reading permits comments and an optional UTF-8 BOM, while rejecting duplicate properties, trailing commas,
/// invalid UTF-8, path-like source file names, unknown versions, and empty annotation arrays.
/// </summary>
public sealed class MtifSerializer : IMtifSerializer
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private const string FormatPropertyName = "format";
    private const string VersionPropertyName = "version";
    private const string TracePropertyName = "trace";
    private static readonly byte[] HeaderCommentBytes = Encoding.UTF8.GetBytes(
        "{\n" +
        "  // 六级截图标注工具 · 批注迁移文件\n" +
        "  // 本文件不包含原图像素。\n\n");

    private readonly ITraceSerializer _traceSerializer;

    public MtifSerializer() : this(new TraceSerializer())
    {
    }

    public MtifSerializer(ITraceSerializer traceSerializer)
    {
        ArgumentNullException.ThrowIfNull(traceSerializer);
        _traceSerializer = traceSerializer;
    }

    public byte[] Serialize(AnnotationTrace trace, FtifLimits limits) =>
        Serialize(trace, limits, MtifFormat.MaxFileBytes);

    internal byte[] Serialize(AnnotationTrace trace, FtifLimits limits, int maxFileBytes)
    {
        ArgumentNullException.ThrowIfNull(trace);
        ArgumentNullException.ThrowIfNull(limits);

        if (trace.Annotations is null || trace.Annotations.Count == 0)
            throw new JsonException(Strings.Mtif_NoAnnotations);

        ValidateSourceFileName(trace.Header?.Source?.FileName);

        byte[] traceBytes = _traceSerializer.Serialize(trace, limits);
        using var traceDoc = JsonDocument.Parse(traceBytes, new JsonDocumentOptions { MaxDepth = 64 });

        if (TryWriteEnvelope(traceDoc.RootElement, indented: true, maxFileBytes, out byte[]? formatted))
            return formatted!;

        if (TryWriteEnvelope(traceDoc.RootElement, indented: false, maxFileBytes, out byte[]? compact))
            return compact!;

        throw new MtifLimitException(Strings.Mtif_TooLarge);
    }

    public AnnotationTrace Deserialize(ReadOnlyMemory<byte> utf8, FtifLimits limits)
    {
        ArgumentNullException.ThrowIfNull(limits);

        if (utf8.Length == 0)
            throw new JsonException(Strings.Mtif_InvalidFile);
        if (utf8.Length > MtifFormat.MaxFileBytes)
            throw new MtifLimitException(Strings.Mtif_TooLarge);

        ReadOnlySpan<byte> span = utf8.Span;
        if (span.Length >= 3 && span[0] == 0xEF && span[1] == 0xBB && span[2] == 0xBF)
            span = span[3..];

        if (span.IsEmpty)
            throw new JsonException(Strings.Mtif_InvalidFile);

        // Reject invalid UTF-8 byte sequences strictly before parsing.
        try
        {
            _ = StrictUtf8.GetCharCount(span);
        }
        catch (DecoderFallbackException ex)
        {
            throw new JsonException(Strings.Mtif_InvalidFile, ex);
        }

        byte[] normalizedTrace = ExtractAndNormalizeEnvelope(span, limits, out TraceCanvas sourceCanvas);

        AnnotationTrace trace;
        try
        {
            trace = _traceSerializer.Deserialize(normalizedTrace, sourceCanvas, limits);
        }
        catch (TraceCompatibilityException ex)
        {
            throw new MtifCompatibilityException(ex.Version, ex.Discriminator, ex);
        }

        ValidateSourceFileName(trace.Header.Source.FileName);
        if (trace.Annotations.Count == 0)
            throw new JsonException(Strings.Mtif_EmptyAnnotations);

        return trace;
    }

    internal static void ValidateSourceFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
            throw new JsonException(Strings.Mtif_InvalidFile);

        if (fileName is "." or ".." || fileName.IndexOfAny(['/', '\\', '\0']) >= 0)
            throw new JsonException(Strings.Mtif_InvalidFile);

        foreach (char ch in fileName)
        {
            if (char.IsControl(ch))
                throw new JsonException(Strings.Mtif_InvalidFile);
        }

        // Reject root/drive prefixes such as "C:file.png" even without slashes.
        if (fileName.Length >= 2 && char.IsAsciiLetter(fileName[0]) && fileName[1] == ':')
            throw new JsonException(Strings.Mtif_InvalidFile);
    }

    private static bool TryWriteEnvelope(JsonElement traceRoot, bool indented, int maxFileBytes, out byte[]? result)
    {
        try
        {
            using var output = new BoundedEnvelopeWriter(maxFileBytes, injectIndentedHeader: indented);
            if (indented)
            {
                output.WriteRaw(HeaderCommentBytes);
                output.WriteRaw("  "u8);
                WriteJsonStringChunked(output, FormatPropertyName);
                output.WriteRaw(": "u8);
                WriteJsonStringChunked(output, MtifFormat.FormatId);
                output.WriteRaw(",\n  "u8);
                WriteJsonStringChunked(output, VersionPropertyName);
                output.WriteRaw(": "u8);
                output.WriteUtf8Chunked(MtifFormat.CurrentVersion.ToString(CultureInfo.InvariantCulture));
                output.WriteRaw(",\n  "u8);
                WriteJsonStringChunked(output, TracePropertyName);
                output.WriteRaw(": "u8);
                WriteJsonElementChunked(output, traceRoot, indented: true, depth: 1);
                output.WriteRaw("\n}\n"u8);
            }
            else
            {
                output.WriteRaw("{"u8);
                WriteJsonStringChunked(output, FormatPropertyName);
                output.WriteRaw(":"u8);
                WriteJsonStringChunked(output, MtifFormat.FormatId);
                output.WriteRaw(","u8);
                WriteJsonStringChunked(output, VersionPropertyName);
                output.WriteRaw(":"u8);
                output.WriteUtf8Chunked(MtifFormat.CurrentVersion.ToString(CultureInfo.InvariantCulture));
                output.WriteRaw(","u8);
                WriteJsonStringChunked(output, TracePropertyName);
                output.WriteRaw(":"u8);
                WriteJsonElementChunked(output, traceRoot, indented: false, depth: 0);
                output.WriteRaw("}\n"u8);
            }

            result = output.ToArray();
            return true;
        }
        catch (EnvelopeSizeExceededException)
        {
            result = null;
            return false;
        }
    }

    private static void WriteJsonElementChunked(BoundedEnvelopeWriter output, JsonElement element, bool indented, int depth)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                output.WriteRaw("{"u8);
                bool firstProp = true;
                foreach (var prop in element.EnumerateObject())
                {
                    if (!firstProp)
                        output.WriteRaw(","u8);
                    firstProp = false;
                    if (indented)
                    {
                        output.WriteRaw("\n"u8);
                        WriteIndent(output, depth + 1);
                    }
                    WriteJsonStringChunked(output, prop.Name);
                    output.WriteRaw(indented ? ": "u8 : ":"u8);
                    WriteJsonElementChunked(output, prop.Value, indented, depth + 1);
                }
                if (!firstProp && indented)
                {
                    output.WriteRaw("\n"u8);
                    WriteIndent(output, depth);
                }
                output.WriteRaw("}"u8);
                break;

            case JsonValueKind.Array:
                output.WriteRaw("["u8);
                bool firstItem = true;
                foreach (var item in element.EnumerateArray())
                {
                    if (!firstItem)
                        output.WriteRaw(","u8);
                    firstItem = false;
                    if (indented)
                    {
                        output.WriteRaw("\n"u8);
                        WriteIndent(output, depth + 1);
                    }
                    WriteJsonElementChunked(output, item, indented, depth + 1);
                }
                if (!firstItem && indented)
                {
                    output.WriteRaw("\n"u8);
                    WriteIndent(output, depth);
                }
                output.WriteRaw("]"u8);
                break;

            case JsonValueKind.String:
                WriteJsonStringChunked(output, element.GetString() ?? string.Empty);
                break;

            default:
                output.WriteUtf8Chunked(element.GetRawText());
                break;
        }
    }

    private static void WriteIndent(BoundedEnvelopeWriter output, int depth)
    {
        for (int i = 0; i < depth; i++)
            output.WriteRaw("  "u8);
    }

    private static void WriteJsonStringChunked(BoundedEnvelopeWriter output, string value)
    {
        output.WriteRaw("\""u8);
        const int sliceChars = 2048;
        Span<byte> escapeBuf = stackalloc byte[6];
        for (int start = 0; start < value.Length;)
        {
            int end = Math.Min(start + sliceChars, value.Length);
            if (end < value.Length && char.IsHighSurrogate(value[end - 1]))
                end--;

            int plainStart = start;
            for (int i = start; i < end; i++)
            {
                char ch = value[i];
                ReadOnlySpan<byte> escaped = ch switch
                {
                    '"' => "\\\""u8,
                    '\\' => "\\\\"u8,
                    '\b' => "\\b"u8,
                    '\f' => "\\f"u8,
                    '\n' => "\\n"u8,
                    '\r' => "\\r"u8,
                    '\t' => "\\t"u8,
                    _ when ch < 0x20 => FormatControlEscape(ch, escapeBuf),
                    _ => default
                };

                if (!escaped.IsEmpty)
                {
                    if (i > plainStart)
                        output.WriteUtf8Chunked(value.AsSpan(plainStart, i - plainStart));
                    output.WriteRaw(escaped);
                    plainStart = i + 1;
                }
            }

            if (end > plainStart)
                output.WriteUtf8Chunked(value.AsSpan(plainStart, end - plainStart));

            start = end;
        }
        output.WriteRaw("\""u8);
    }

    private static ReadOnlySpan<byte> FormatControlEscape(char ch, Span<byte> buffer)
    {
        buffer[0] = (byte)'\\';
        buffer[1] = (byte)'u';
        buffer[2] = (byte)'0';
        buffer[3] = (byte)'0';
        const string hex = "0123456789ABCDEF";
        buffer[4] = (byte)hex[(ch >> 4) & 0xF];
        buffer[5] = (byte)hex[ch & 0xF];
        return buffer;
    }

    internal sealed class EnvelopeSizeExceededException : Exception;

    /// <summary>
    /// Implements <see cref="IBufferWriter{T}"/> to stream JSON envelope bytes directly into fixed
    /// bounded chunks, aborting immediately when output would exceed <paramref name="maxBytes"/>.
    /// In indented mode it also injects the two-line header comment after the opening brace and
    /// normalizes line endings to LF.
    /// </summary>
    internal sealed class BoundedEnvelopeWriter(int maxBytes, bool injectIndentedHeader) : IBufferWriter<byte>, IDisposable
    {
        private const int ChunkSize = 16 * 1024;
        private const int MaxStagingBytes = 64 * 1024;
        private readonly List<(byte[] Buffer, int Used)> _chunks = [];
        private byte[] _staging = [];
        private int _length;
        private bool _headerInjected;
        private bool _overflowed;
        private bool _disposed;

        public int WrittenBytes => _length;
        public bool Overflowed => _overflowed;

        public void WriteRaw(ReadOnlySpan<byte> data)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_overflowed)
                throw new EnvelopeSizeExceededException();
            if (data.IsEmpty)
                return;

            EnsureFits(data.Length);
            AppendRaw(data);
        }

        public void WriteUtf8Chunked(ReadOnlySpan<char> chars)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_overflowed)
                throw new EnvelopeSizeExceededException();
            if (chars.IsEmpty)
                return;

            Span<byte> buf = stackalloc byte[512];
            Encoder encoder = Encoding.UTF8.GetEncoder();
            int offset = 0;
            while (offset < chars.Length)
            {
                encoder.Convert(chars[offset..], buf, flush: true, out int charsUsed, out int bytesUsed, out _);
                if (bytesUsed > 0)
                {
                    EnsureFits(bytesUsed);
                    AppendRaw(buf[..bytesUsed]);
                }
                offset += charsUsed;
            }
        }

        public void Advance(int count)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_overflowed)
                return;
            if (count < 0 || count > _staging.Length)
                throw new ArgumentOutOfRangeException(nameof(count));
            if (count == 0)
                return;

            WriteBytes(_staging.AsSpan(0, count));
        }

        public Memory<byte> GetMemory(int sizeHint = 0)
        {
            EnsureStaging(sizeHint);
            return _staging;
        }

        public Span<byte> GetSpan(int sizeHint = 0)
        {
            EnsureStaging(sizeHint);
            return _staging;
        }

        public void WriteTrailingNewline()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_overflowed)
                throw new EnvelopeSizeExceededException();

            EnsureFits(1);
            AppendRaw("\n"u8);
        }

        public byte[] ToArray()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_length == 0)
                return [];

            byte[] result = new byte[_length];
            int offset = 0;
            foreach (var (buffer, used) in _chunks)
            {
                if (used == 0)
                    continue;
                buffer.AsSpan(0, used).CopyTo(result.AsSpan(offset));
                offset += used;
            }
            return result;
        }

        private void EnsureStaging(int sizeHint)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_overflowed)
                throw new EnvelopeSizeExceededException();
            ArgumentOutOfRangeException.ThrowIfNegative(sizeHint);

            // Abort immediately once the output buffer is already at the hard cap.
            // In indented mode, allow reading the opening brace line before header replacement.
            if (_length >= maxBytes && (!injectIndentedHeader || _headerInjected))
            {
                _overflowed = true;
                throw new EnvelopeSizeExceededException();
            }

            long remaining = Math.Max(0, (long)maxBytes - _length);
            long maxAllowedHint = Math.Min(MaxStagingBytes, remaining + HeaderCommentBytes.Length + ChunkSize);
            if (sizeHint > maxAllowedHint)
            {
                _overflowed = true;
                throw new EnvelopeSizeExceededException();
            }

            int requested = Math.Min(MaxStagingBytes, Math.Max(sizeHint, ChunkSize));
            if (_staging.Length >= requested)
                return;

            if (_staging.Length > 0)
                ArrayPool<byte>.Shared.Return(_staging);

            _staging = ArrayPool<byte>.Shared.Rent(requested);
        }

        private void WriteBytes(ReadOnlySpan<byte> buffer)
        {
            if (!injectIndentedHeader)
            {
                EnsureFits(buffer.Length);
                AppendRaw(buffer);
                return;
            }

            int index = 0;
            if (!_headerInjected)
            {
                int newline = buffer.IndexOf((byte)'\n');
                if (newline < 0)
                    return;

                EnsureFits(HeaderCommentBytes.Length);
                AppendRaw(HeaderCommentBytes);
                _headerInjected = true;
                index = newline + 1;
            }

            while (index < buffer.Length)
            {
                int cr = buffer[index..].IndexOf((byte)'\r');
                ReadOnlySpan<byte> slice = cr < 0 ? buffer[index..] : buffer.Slice(index, cr);
                if (!slice.IsEmpty)
                {
                    EnsureFits(slice.Length);
                    AppendRaw(slice);
                }

                if (cr < 0)
                    break;
                index += cr + 1;
            }
        }

        private void AppendRaw(ReadOnlySpan<byte> data)
        {
            int offset = 0;
            while (offset < data.Length)
            {
                int remaining = maxBytes - _length;
                if (_chunks.Count == 0 || _chunks[^1].Used >= Math.Min(_chunks[^1].Buffer.Length, ChunkSize))
                {
                    int rentSize = Math.Max(1, Math.Min(ChunkSize, remaining));
                    _chunks.Add((ArrayPool<byte>.Shared.Rent(rentSize), 0));
                }

                int lastIndex = _chunks.Count - 1;
                var (chunk, used) = _chunks[lastIndex];
                int chunkCapacity = Math.Min(chunk.Length, ChunkSize);
                int toCopy = Math.Min(data.Length - offset, Math.Min(chunkCapacity - used, remaining));
                data.Slice(offset, toCopy).CopyTo(chunk.AsSpan(used));
                _chunks[lastIndex] = (chunk, used + toCopy);
                _length += toCopy;
                offset += toCopy;
            }
        }

        private void EnsureFits(int additionalBytes)
        {
            if (additionalBytes > maxBytes || _length > maxBytes - additionalBytes)
            {
                _overflowed = true;
                throw new EnvelopeSizeExceededException();
            }
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;

            if (_staging.Length > 0)
            {
                ArrayPool<byte>.Shared.Return(_staging);
                _staging = [];
            }

            foreach (var (buffer, _) in _chunks)
                ArrayPool<byte>.Shared.Return(buffer);
            _chunks.Clear();
        }
    }

    private static string ReadString(ref Utf8JsonReader reader)
    {
        try
        {
            return reader.GetString() ?? throw new JsonException(Strings.Mtif_InvalidFile);
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException)
        {
            throw new JsonException(Strings.Mtif_InvalidFile, ex);
        }
    }

    private static byte[] ExtractAndNormalizeEnvelope(ReadOnlySpan<byte> span, FtifLimits limits, out TraceCanvas sourceCanvas)
    {
        var readerOptions = new JsonReaderOptions
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = false,
            MaxDepth = MtifFormat.MaxEnvelopeDepth
        };

        var reader = new Utf8JsonReader(span, readerOptions);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            throw new JsonException(Strings.Mtif_InvalidFile);

        var rootKeys = new HashSet<string>(StringComparer.Ordinal);
        string? format = null;
        int? version = null;
        byte[]? normalizedTrace = null;
        TraceCanvas? canvas = null;
        string? sourceFileName = null;

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
                break;

            if (reader.TokenType != JsonTokenType.PropertyName)
                throw new JsonException(Strings.Mtif_InvalidFile);

            string key = ReadString(ref reader);
            if (!rootKeys.Add(key))
                throw new JsonException(Strings.Mtif_InvalidFile);

            if (!reader.Read())
                throw new JsonException(Strings.Mtif_InvalidFile);

            switch (key)
            {
                case "format":
                    if (reader.TokenType != JsonTokenType.String)
                        throw new JsonException(Strings.Mtif_InvalidFile);
                    format = ReadString(ref reader);
                    break;
                case "version":
                    if (reader.TokenType != JsonTokenType.Number || !reader.TryGetInt32(out int v) || v <= 0)
                        throw new JsonException(Strings.Mtif_InvalidFile);
                    version = v;
                    break;
                case "trace":
                    if (reader.TokenType != JsonTokenType.StartObject)
                        throw new JsonException(Strings.Mtif_InvalidFile);
                    normalizedTrace = NormalizeTraceObject(ref reader, limits, out canvas, out sourceFileName);
                    break;
                default:
                    // Reject duplicate properties even inside unknown top-level metadata.
                    ValidateAndSkipValue(ref reader, maxDepth: MtifFormat.MaxEnvelopeDepth);
                    break;
            }
        }

        if (reader.TokenType != JsonTokenType.EndObject || reader.Read())
            throw new JsonException(Strings.Mtif_InvalidFile);

        if (!string.Equals(format, MtifFormat.FormatId, StringComparison.Ordinal))
            throw new JsonException(Strings.Mtif_InvalidFile);

        if (version is not int outerVersion)
            throw new JsonException(Strings.Mtif_InvalidFile);

        if (outerVersion != MtifFormat.CurrentVersion)
            throw new MtifCompatibilityException(outerVersion, null);

        if (normalizedTrace is null || canvas is null)
            throw new JsonException(Strings.Mtif_InvalidFile);

        if (canvas.Width <= 0 || canvas.Height <= 0 || (long)canvas.Width * canvas.Height > limits.MaxPixels)
            throw new MtifLimitException(Strings.Mtif_InvalidFile);

        ValidateSourceFileName(sourceFileName);
        sourceCanvas = canvas;
        return normalizedTrace;
    }

    private static byte[] NormalizeTraceObject(
        ref Utf8JsonReader reader,
        FtifLimits limits,
        out TraceCanvas? canvas,
        out string? sourceFileName)
    {
        canvas = null;
        sourceFileName = null;

        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = false, SkipValidation = false });

        int objectStartDepth = reader.CurrentDepth;
        writer.WriteStartObject();
        var topKeys = new HashSet<string>(StringComparer.Ordinal);
        var depthKeys = new List<HashSet<string>>(capacity: 8) { topKeys };
        var pathStack = new List<string?>(capacity: 8);
        int? canvasWidth = null;
        int? canvasHeight = null;
        int? traceVersion = null;
        int arrayCountInRootAnnotations = -1;
        bool awaitingAnnotationsArray = false;
        bool inRootAnnotations = false;
        int rootAnnotationsDepth = -1;

        while (reader.Read())
        {
            if (buffer.WrittenCount > limits.MaxTraceBytes)
                throw new MtifLimitException(Strings.Mtif_TooLarge);

            switch (reader.TokenType)
            {
                case JsonTokenType.PropertyName:
                    {
                        string name = ReadString(ref reader);
                        if (!depthKeys[^1].Add(name))
                            throw new JsonException(Strings.Mtif_InvalidFile);

                        writer.WritePropertyName(name);
                        if (pathStack.Count < depthKeys.Count)
                            pathStack.Add(name);
                        else
                            pathStack[depthKeys.Count - 1] = name;

                        awaitingAnnotationsArray = depthKeys.Count == 1 && name == "annotations";
                        break;
                    }
                case JsonTokenType.StartObject:
                    awaitingAnnotationsArray = false;
                    if (inRootAnnotations && reader.CurrentDepth == rootAnnotationsDepth + 1)
                        arrayCountInRootAnnotations++;
                    writer.WriteStartObject();
                    depthKeys.Add(new HashSet<string>(StringComparer.Ordinal));
                    if (pathStack.Count < depthKeys.Count)
                        pathStack.Add(null);
                    else
                        pathStack[depthKeys.Count - 1] = null;
                    break;
                case JsonTokenType.EndObject:
                    awaitingAnnotationsArray = false;
                    writer.WriteEndObject();
                    depthKeys.RemoveAt(depthKeys.Count - 1);
                    if (depthKeys.Count == 0)
                    {
                        writer.Flush();
                        if (traceVersion is int tv && tv != TraceSerializer.CurrentVersion)
                            throw new MtifCompatibilityException(tv, null);
                        if (canvasWidth is int cw && canvasHeight is int ch)
                            canvas = new TraceCanvas(cw, ch);
                        if (arrayCountInRootAnnotations == 0)
                            throw new JsonException(Strings.Mtif_EmptyAnnotations);
                        if (buffer.WrittenCount > limits.MaxTraceBytes)
                            throw new MtifLimitException(Strings.Mtif_TooLarge);
                        return buffer.WrittenSpan.ToArray();
                    }
                    break;
                case JsonTokenType.StartArray:
                    if (awaitingAnnotationsArray)
                    {
                        awaitingAnnotationsArray = false;
                        inRootAnnotations = true;
                        rootAnnotationsDepth = reader.CurrentDepth;
                        arrayCountInRootAnnotations = 0;
                    }
                    writer.WriteStartArray();
                    break;
                case JsonTokenType.EndArray:
                    awaitingAnnotationsArray = false;
                    writer.WriteEndArray();
                    if (inRootAnnotations && reader.CurrentDepth == rootAnnotationsDepth)
                        inRootAnnotations = false;
                    break;
                case JsonTokenType.String:
                    {
                        awaitingAnnotationsArray = false;
                        string value = ReadString(ref reader);
                        writer.WriteStringValue(value);
                        if (depthKeys.Count == 2 && pathStack[0] == "source" && pathStack[1] == "fileName")
                            sourceFileName = value;
                        break;
                    }
                case JsonTokenType.Number:
                    {
                        awaitingAnnotationsArray = false;
                        ReadOnlySpan<byte> raw = reader.ValueSpan;
                        writer.WriteRawValue(raw, skipInputValidation: true);
                        if (depthKeys.Count == 1 && pathStack[0] == "version" && reader.TryGetInt32(out int v))
                            traceVersion = v;
                        else if (depthKeys.Count == 2 && pathStack[0] == "canvas")
                        {
                            if (pathStack[1] == "width" && reader.TryGetInt32(out int w))
                                canvasWidth = w;
                            else if (pathStack[1] == "height" && reader.TryGetInt32(out int h))
                                canvasHeight = h;
                        }
                        break;
                    }
                case JsonTokenType.True:
                    awaitingAnnotationsArray = false;
                    writer.WriteBooleanValue(true);
                    break;
                case JsonTokenType.False:
                    awaitingAnnotationsArray = false;
                    writer.WriteBooleanValue(false);
                    break;
                case JsonTokenType.Null:
                    awaitingAnnotationsArray = false;
                    writer.WriteNullValue();
                    break;
                default:
                    throw new JsonException(Strings.Mtif_InvalidFile);
            }
        }

        _ = objectStartDepth;
        throw new JsonException(Strings.Mtif_InvalidFile);
    }

    private static void ValidateAndSkipValue(ref Utf8JsonReader reader, int maxDepth)
    {
        if (reader.CurrentDepth > maxDepth)
            throw new JsonException(Strings.Mtif_InvalidFile);

        if (reader.TokenType == JsonTokenType.StartObject)
        {
            var keys = new HashSet<string>(StringComparer.Ordinal);
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                if (reader.TokenType != JsonTokenType.PropertyName)
                    throw new JsonException(Strings.Mtif_InvalidFile);
                string key = ReadString(ref reader);
                if (!keys.Add(key) || !reader.Read())
                    throw new JsonException(Strings.Mtif_InvalidFile);
                ValidateAndSkipValue(ref reader, maxDepth);
            }
            if (reader.TokenType != JsonTokenType.EndObject)
                throw new JsonException(Strings.Mtif_InvalidFile);
        }
        else if (reader.TokenType == JsonTokenType.StartArray)
        {
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                ValidateAndSkipValue(ref reader, maxDepth);
            if (reader.TokenType != JsonTokenType.EndArray)
                throw new JsonException(Strings.Mtif_InvalidFile);
        }
        else if (reader.TokenType == JsonTokenType.String)
        {
            _ = ReadString(ref reader);
        }
    }
}
