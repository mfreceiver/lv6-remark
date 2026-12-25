using Lv6.Remark.Tiff;

namespace Lv6.Remark.Presentation.Services;

/// <summary>文件事务与导入分派使用的 TIFF 编解码边界。</summary>
public interface IFtifCodec
{
    TiffKind Probe(Stream input);
    FtifReadResult Read(Stream input, CancellationToken ct);
    /// <summary>仅读取并校验轨迹，无法验证时返回空数据。</summary>
    ReadOnlyMemory<byte> TryReadTrace(Stream input, CancellationToken ct) => default;
    PixelBuffer ReadComposite(Stream input, CancellationToken ct);
    /// <summary>校验工程签名后读取成图及其分辨率；默认实现转发到无分辨率版本并返回 96 DPI。</summary>
    PixelBuffer ReadComposite(Stream input, out Dpi dpi, CancellationToken ct)
    {
        dpi = new Dpi(96, 96);
        return ReadComposite(input, ct);
    }
    PixelBuffer? TryReadThumbnail(Stream input, CancellationToken ct);
    PixelBuffer ReadFirstPage(Stream input, out Dpi dpi, CancellationToken ct);
    Manifest Write(Stream output, FtifDocument document, CancellationToken ct);
    /// <summary>按 TIFF 层规范化规则计算文档应产生的清单，与 <see cref="Write"/> 共用同一来源。</summary>
    Manifest ExpectedManifest(FtifDocument document, CancellationToken ct);
    Manifest Verify(Stream input, CancellationToken ct);
    void WriteFlat(Stream output, PixelBuffer composite, Dpi dpi, CancellationToken ct);
}

/// <summary>从编辑器的流事务调用 TIFF 小库。</summary>
public sealed class FtifCodec(FtifLimits limits) : IFtifCodec
{
    private readonly FtifReadOptions _read = new(limits);
    private readonly FtifWriteOptions _write = new(limits);

    public TiffKind Probe(Stream input) => FtifReader.Probe(input, _read);
    public FtifReadResult Read(Stream input, CancellationToken ct) => FtifReader.Read(input, _read, ct);
    /// <summary>仅读取并校验轨迹，无法验证时返回空数据。</summary>
    public ReadOnlyMemory<byte> TryReadTrace(Stream input, CancellationToken ct) => FtifReader.TryReadTrace(input, _read, ct);
    public PixelBuffer ReadComposite(Stream input, CancellationToken ct) => FtifReader.ReadComposite(input, _read, ct);
    public PixelBuffer ReadComposite(Stream input, out Dpi dpi, CancellationToken ct) =>
        FtifReader.ReadComposite(input, _read, out dpi, ct);
    internal PixelBuffer ReadVerifiedComposite(Stream input, out Dpi dpi, CancellationToken ct) =>
        FtifReader.ReadVerifiedComposite(input, _read, out dpi, ct);
    public PixelBuffer? TryReadThumbnail(Stream input, CancellationToken ct) => FtifReader.TryReadThumbnail(input, _read, ct);
    public PixelBuffer ReadFirstPage(Stream input, out Dpi dpi, CancellationToken ct) =>
        FtifReader.ReadFirstPage(input, _read, out dpi, ct);
    public Manifest Write(Stream output, FtifDocument document, CancellationToken ct) =>
        FtifWriter.Write(output, document, _write, ct);
    public Manifest ExpectedManifest(FtifDocument document, CancellationToken ct) =>
        FtifWriter.ExpectedManifest(document, _write, ct);
    public Manifest Verify(Stream input, CancellationToken ct) => FtifReader.Verify(input, _read, ct);
    public void WriteFlat(Stream output, PixelBuffer composite, Dpi dpi, CancellationToken ct) =>
        TiffEncoder.Write(output, composite, dpi, _write, ct);
}
