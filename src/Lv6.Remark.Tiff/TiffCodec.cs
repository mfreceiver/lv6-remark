using System.Buffers.Binary;
using BitMiracle.LibTiff.Classic;
using NativeTiff = BitMiracle.LibTiff.Classic.Tiff;

namespace Lv6.Remark.Tiff;

internal sealed class TiffCodec : TiffStream
{
    internal const ushort Signature = 65000;
    internal const ushort Version = 65001;
    internal const ushort Trace = 65002;
    internal const ushort Manifest = 65003;
    internal const ushort AppVersion = 65004;
    internal const ushort SubIfds = 330;
    internal const string SignatureValue = "LV6-REMARK";
    internal const string ClassicLimitMessage = "预计文件将超出经典 TIFF 的大小限制。请选择平面图格式导出。";

    private readonly record struct Overlay(long Start, byte[] Bytes);

    private readonly Stream _stream;
    private readonly Overlay[] _overlays;
    private readonly bool _writing;
    private readonly CancellationToken _ct;
    private string? _error;
    private FtifException? _streamFailure;
    private static readonly TiffErrorHandler PreviousErrorHandler;

    static TiffCodec()
    {
        NativeTiff.TiffExtendProc? previous = null;
        TiffFieldInfo[] fields =
        [
            Ascii(Signature, "Lv6Signature"),
            new((TiffTag)Version, 1, 1, TiffType.SHORT, FieldBit.Custom, true, false, "Lv6FormatVersion"),
            new((TiffTag)Trace, TiffFieldInfo.Variable2, TiffFieldInfo.Variable2,
                TiffType.UNDEFINED, FieldBit.Custom, true, true, "Lv6Trace"),
            Ascii(Manifest, "Lv6Manifest"),
            Ascii(AppVersion, "Lv6AppVersion")
        ];
        previous = NativeTiff.SetTagExtender(tiff =>
        {
            previous?.Invoke(tiff);
            tiff.MergeFieldInfo(fields, fields.Length);
        });
        PreviousErrorHandler = NativeTiff.SetErrorHandler(new CodecErrorHandler());
    }

    private static TiffFieldInfo Ascii(ushort tag, string name) =>
        new((TiffTag)tag, TiffFieldInfo.Variable, TiffFieldInfo.Variable, TiffType.ASCII,
            FieldBit.Custom, true, false, name);

    private TiffCodec(Stream stream, bool writing, CancellationToken ct, params Overlay[] overlays)
    {
        _stream = stream;
        _writing = writing;
        _ct = ct;
        _overlays = overlays;
    }

    internal static TiffCodec ForWrite(Stream output, CancellationToken ct) => new(output, true, ct);

    internal static TiffCodec ForImage(TiffDirectory directory, IEnumerable<TiffEntry> codecFields,
        CancellationToken ct)
    {
        var file = directory.File;
        var entries = codecFields.OrderBy(entry => entry.Tag).ToArray();
        // 仅让编解码器看到已经验证的像素字段。原位置及所有条带/瓦片偏移保持不变。
        var table = new byte[file.CountSize + entries.Length * file.EntrySize + file.OffsetSize];
        file.WriteCount(table, entries.Length);
        var overlays = new List<Overlay> { new(0, file.Header), new(directory.Range.Start, table) };
        for (int i = 0; i < entries.Length; i++)
            entries[i].Raw.Span.CopyTo(table.AsSpan(file.CountSize + i * file.EntrySize));

        if (file.Big && !file.LittleEndian)
            NormalizeBigEndianBigTiff(directory, table, entries, overlays, ct);

        return new TiffCodec(file.Input, false, ct, overlays.ToArray());
    }

    private static void NormalizeBigEndianBigTiff(TiffDirectory directory, Span<byte> table,
        TiffEntry[] entries, List<Overlay> overlays, CancellationToken ct)
    {
        // 2.4.660 无法读取大端 BigTIFF；此处转换已验证的元数据，8 位像素块原样读取。
        byte[] header = [73, 73, 43, 0, 8, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0];
        BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(8), directory.Range.Start);
        overlays[0] = new Overlay(0, header);

        BinaryPrimitives.WriteInt64LittleEndian(table, entries.Length);
        var file = directory.File;
        for (int i = 0; i < entries.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            var entry = entries[i];
            var raw = table.Slice(file.CountSize + i * file.EntrySize, file.EntrySize);
            raw[..2].Reverse();
            raw.Slice(2, 2).Reverse();
            raw.Slice(4, 8).Reverse();
            var value = raw[file.ValueIndex..];
            int size = entry.UnsignedSize;
            if (entry.ExternalRange() is { } range)
            {
                value.Reverse();
                if (size > 1)
                {
                    byte[] data = entry.Bytes(TiffImage.MaxBlockBytes);
                    ReverseElements(data, size);
                    overlays.Add(new Overlay(range.Start, data));
                }
            }
            else
            {
                ReverseElements(value[..checked((int)entry.Count * size)], size);
            }
        }
    }

    private static void ReverseElements(Span<byte> values, int size)
    {
        if (size == 1)
            return;

        for (int i = 0; i < values.Length; i += size)
            values.Slice(i, size).Reverse();
    }

    internal NativeTiff Open()
    {
        _stream.Position = 0;
        var tiff = NativeTiff.ClientOpen("Lv6.Remark", _writing ? "wl4" : "rhc", this, this);
        if (tiff is not null)
            return tiff;

        throw Failure("无法打开 TIFF 编解码器。");
    }

    internal void Check(bool success, string message)
    {
        _ct.ThrowIfCancellationRequested();
        if (_streamFailure is not null || _error is not null || !success)
            throw Failure(message);
    }

    private FtifException Failure(string message) => _streamFailure
        ?? new FtifException(FtifError.CodecFailure, _error is null ? message : $"{message} {_error}");

    internal void Set(NativeTiff tiff, TiffTag tag, params object[] values)
        => Check(tiff.SetField(tag, values), $"无法设置 TIFF 标签 {(int)tag}。");

    public override int Read(object clientData, byte[] buffer, int offset, int count)
    {
        _ct.ThrowIfCancellationRequested();
        long start = _stream.Position;
        int read = 0;
        while (read < count)
        {
            int length;
            try
            {
                length = _stream.Read(buffer, offset + read, count - read);
            }
            catch (IOException ex)
            {
                throw RememberStreamFailure(ex);
            }

            if (length == 0)
                break;

            read += length;
        }

        foreach (var overlay in _overlays)
        {
            long from = Math.Max(start, overlay.Start);
            long to = Math.Min(start + read, overlay.Start + overlay.Bytes.Length);
            if (from < to)
                overlay.Bytes.AsSpan((int)(from - overlay.Start), (int)(to - from))
                    .CopyTo(buffer.AsSpan(offset + (int)(from - start)));
        }

        return read;
    }

    public override void Write(object clientData, byte[] buffer, int offset, int count)
    {
        Check(true, "无法写入 TIFF 数据。");
        if (count > uint.MaxValue - _stream.Position)
            throw RememberStreamFailure(new FtifException(FtifError.LimitExceeded, ClassicLimitMessage));

        try
        {
            _stream.Write(buffer, offset, count);
        }
        catch (IOException ex)
        {
            throw RememberStreamFailure(ex);
        }
    }

    public override long Seek(object clientData, long offset, SeekOrigin origin)
    {
        try
        {
            long actual = _stream.Seek(offset, origin);
            if (actual < 0 || (origin == SeekOrigin.Begin && actual != offset))
                _error ??= "无法定位 TIFF 数据。";

            return actual;
        }
        catch (IOException ex)
        {
            throw RememberStreamFailure(ex);
        }
    }

    public override long Size(object clientData)
    {
        try
        {
            return _stream.Length;
        }
        catch (IOException ex)
        {
            throw RememberStreamFailure(ex);
        }
    }

    public override void Close(object clientData) { }

    // LibTiff.Net 的部分写入路径会捕获流异常并只返回 false。
    private FtifException RememberStreamFailure(IOException error)
        => _streamFailure ??= error as FtifException ?? StreamFailure(error);

    private sealed class CodecErrorHandler : TiffErrorHandler
    {
        public override void ErrorHandler(NativeTiff tiff, string method, string format, params object[] args)
        {
            if (tiff?.Clientdata() is TiffCodec codec)
                codec._error ??= $"{method}: {string.Format(format, args)}";
            else
                PreviousErrorHandler?.ErrorHandler(tiff, method, format, args);
        }

        public override void WarningHandler(NativeTiff tiff, string method, string format, params object[] args)
        {
            if (tiff?.Clientdata() is not TiffCodec codec)
            {
                PreviousErrorHandler?.WarningHandler(tiff, method, format, args);
                return;
            }

            // LibTiff.NET 2.4.660 在 LZW 解码不足时仍可能返回请求的字节数。
            // 仅把明确的像素短读交给 Check 处理，缺少 EOI 本身不证明像素不完整。
            if (format.StartsWith("LZWDecode: Not enough data at scanline", StringComparison.Ordinal))
                codec._error ??= $"{method}: {string.Format(System.Globalization.CultureInfo.InvariantCulture, format, args)}";
        }
    }

    internal static Dpi NormalizeDpi(Dpi dpi) => new(ValidDpi(dpi.X), ValidDpi(dpi.Y));

    private static double ValidDpi(double value) => double.IsFinite(value) && value > 0 ? value : 96;

    internal static FtifException StreamFailure(IOException inner)
        => new(FtifError.IoFailure, "无法读写 TIFF 文件。", inner);
}
