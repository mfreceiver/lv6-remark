using System.Buffers.Binary;
using BitMiracle.LibTiff.Classic;
using Xunit;

namespace Lv6.Remark.Tiff.Tests;

/// <summary>验证子目录归位和编码故障时的提交门禁。</summary>
public sealed class FtifWriteFailureTests
{
    [Fact]
    public void PinnedCodecOverwritesTheHeaderWithAnUnmodified70001BytePrivateField()
    {
        // 初始化与生产相同的私有标签注册。下方直接使用库写出未归位反例。
        TiffFixture.Encode(RegressionDocument());
        var payload = new byte[70_001];
        new Random(9001).NextBytes(payload);
        int parent = 0;
        int slots = 0;
        using var output = OrdinaryTiffTests.Fixture("wl4", tiff =>
        {
            for (byte image = 0; image < 3; image++)
            {
                OrdinaryTiffTests.SetFields(tiff, 1, 1, 8, Photometric.RGB, 3);
                OrdinaryTiffTests.Set(tiff, TiffTag.COMPRESSION, Compression.LZW);
                OrdinaryTiffTests.Set(tiff, TiffTag.PREDICTOR, Predictor.HORIZONTAL);
                if (image == 0)
                {
                    OrdinaryTiffTests.Set(tiff, (TiffTag)65002, payload.Length, payload);
                    OrdinaryTiffTests.Set(tiff, TiffTag.SUBIFD, 2, new long[2]);
                }

                OrdinaryTiffTests.WriteStrip(tiff, [1, 2, image]);
                Assert.True(tiff.WriteDirectory());
                if (image == 0)
                {
                    var written = new ClassicTiff(((MemoryStream)tiff.Clientdata()).ToArray());
                    parent = written.Parent;
                    slots = written.ValueOffset(written.Field(parent, 330));
                }
            }
        });

        var broken = new ClassicTiff(output.ToArray());
        Assert.True(broken.Get32(0) > parent);
        Assert.True(broken.Get32(4) > broken.Get32(0));
        Assert.Equal(0, broken.Get32(slots));
        Assert.Equal(0, broken.Get32(slots + 4));
        int rawTrace = broken.Field(parent, 65002);
        Assert.Equal(payload.Length, broken.Get32(rawTrace + 4));
        Assert.True(payload.AsSpan().SequenceEqual(broken.Bytes.AsSpan(broken.ValueOffset(rawTrace), payload.Length)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SamePostconditionAppliesToMisplacedAndCorrectOffsets(bool redirect)
    {
        var doc = RegressionDocument();
        using var output = new ObservedOutput(redirect);
        FtifWriter.Write(output, doc, TiffFixture.WriteOptions, TiffFixture.Ct);

        var raw = new ClassicTiff(output.ToArray());
        Assert.Equal(2, output.LibraryBackfills.Count);
        Assert.Equal(new long[] { 0, 4 }, output.LibraryBackfills.Select(fill => fill.Position));
        Assert.Equal(raw.Child(0), output.LibraryBackfills[0].Child);
        Assert.Equal(raw.Child(1), output.LibraryBackfills[1].Child);
        Assert.Equal(!redirect, output.RestoredHeader);
        TiffFixture.SamePixels(doc.BaseImage, FtifReader.Read(output, TiffFixture.ReadOptions, TiffFixture.Ct).BaseImage);
        TiffFixture.SamePixels(doc.Thumbnail, FtifReader.TryReadThumbnail(output, TiffFixture.ReadOptions, TiffFixture.Ct));
    }

    [Fact]
    public void UnexpectedBackfillIsNeverRepaired()
    {
        using var output = new ObservedOutput(redirect: false, corruptOffset: true);
        var ex = Assert.Throws<FtifException>(() =>
            FtifWriter.Write(output, RegressionDocument(), TiffFixture.WriteOptions, TiffFixture.Ct));
        Assert.Equal(FtifError.InvalidDirectory, ex.Code);
        Assert.Equal(2, output.LibraryBackfills.Count);
        Assert.False(output.RestoredHeader);
        Assert.NotEqual("II*\0"u8.ToArray(), output.ToArray()[..4]);
        Assert.True(output.CanRead);
    }

    [Fact]
    public void StrictReadbackRejectsDamageAfterTheBackfillHasBeenRestored()
    {
        using var output = new ObservedOutput(redirect: false, corruptManifest: true);
        var ex = Assert.Throws<FtifException>(() =>
            FtifWriter.Write(output, RegressionDocument(), TiffFixture.WriteOptions, TiffFixture.Ct));
        Assert.Equal(FtifError.HashMismatch, ex.Code);
        Assert.True(output.RestoredHeader);
        Assert.True(output.CanRead);
    }

    [Theory]
    [InlineData(0, "first-strip")]
    [InlineData(0, "last-strip")]
    [InlineData(0, "directory")]
    [InlineData(1, "first-strip")]
    [InlineData(1, "last-strip")]
    [InlineData(1, "directory")]
    [InlineData(2, "first-strip")]
    [InlineData(2, "last-strip")]
    [InlineData(2, "directory")]
    public void StreamWriteFailuresPreventTheWriterFromReturningAManifest(int image, string stage)
    {
        var doc = TiffFixture.Document(TiffFixture.Pattern(13, 65, PixelLayout.Rgb24));
        var options = TiffFixture.WriteOptions with { TargetStripBytes = 32 * doc.Composite.Stride };
        var baseline = new ClassicTiff(TiffFixture.Encode(doc, options));
        int directory = image == 0 ? baseline.Parent : baseline.Child(image - 1);
        int stripOffsets = baseline.Field(directory, 273);
        int target = stage switch
        {
            "first-strip" => baseline.Get32(baseline.ValueOffset(stripOffsets)),
            "last-strip" => baseline.Get32(baseline.ValueOffset(stripOffsets) + 4 * (baseline.Get32(stripOffsets + 4) - 1)),
            "directory" => directory,
            _ => throw new ArgumentOutOfRangeException(nameof(stage))
        };

        using var output = new FailAtWrite(target);
        var ex = Assert.Throws<FtifException>(() => FtifWriter.Write(output, doc, options, TiffFixture.Ct));
        Assert.Equal(FtifError.IoFailure, ex.Code);
        Assert.True(output.Injected);
        Assert.True(output.CanWrite);
    }

    [Fact]
    public void ChecksTheCodecReturnValueWhenItsDirectorySeekFails()
    {
        var doc = RegressionDocument();
        var raw = new ClassicTiff(TiffFixture.Encode(doc));
        using var output = new FailDirectorySeek(raw.Parent);
        var ex = Assert.Throws<FtifException>(() =>
            FtifWriter.Write(output, doc, TiffFixture.WriteOptions, TiffFixture.Ct));
        Assert.Equal(FtifError.CodecFailure, ex.Code);
        Assert.True(output.Injected);
    }

    private static FtifDocument RegressionDocument()
    {
        byte[] random = new byte[70_001];
        new Random(9001).NextBytes(random);
        var trace = JsonTrace(Convert.ToBase64String(random));
        return new FtifDocument(
            new PixelBuffer(1, 1, PixelLayout.Rgb24, new byte[] { 1, 2, 0 }),
            new PixelBuffer(1, 1, PixelLayout.Rgb24, new byte[] { 1, 2, 1 }),
            new PixelBuffer(1, 1, PixelLayout.Rgb24, new byte[] { 1, 2, 2 }),
            trace, new Dpi(96, 96), "0.1.0");
    }

    private static byte[] JsonTrace(string payload) =>
        System.Text.Encoding.UTF8.GetBytes(System.Text.Json.JsonSerializer.Serialize(payload));

    private sealed class ObservedOutput(bool redirect, bool corruptOffset = false, bool corruptManifest = false)
        : MemoryStream
    {
        private int _parent;
        private int _slot;

        internal List<(long Position, int Child)> LibraryBackfills { get; } = [];
        internal bool RestoredHeader { get; private set; }

        public override void Write(byte[] buffer, int offset, int count) =>
            WriteObserved(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer) => WriteObserved(buffer);

        private void WriteObserved(ReadOnlySpan<byte> buffer)
        {
            if (buffer.Length == 4 && Position is 0 or 4 && TryGetSlot())
            {
                int child = BinaryPrimitives.ReadInt32LittleEndian(buffer);
                LibraryBackfills.Add((Position, child));
                if (redirect)
                {
                    long previous = Position;
                    Position = _slot + previous;
                    WriteDirect(buffer);
                    Position = previous + buffer.Length;
                    return;
                }

                if (corruptOffset && Position == 0)
                {
                    Span<byte> invalid = stackalloc byte[4];
                    BinaryPrimitives.WriteInt32LittleEndian(invalid, _parent);
                    WriteDirect(invalid);
                    return;
                }
            }

            bool restoring = Position == 0 && LibraryBackfills.Count == 2
                && buffer.Length == 8 && buffer[..4].SequenceEqual("II*\0"u8);
            WriteDirect(buffer);
            if (restoring)
            {
                RestoredHeader = true;
                if (corruptManifest)
                {
                    var written = new ClassicTiff(GetBuffer());
                    int manifest = written.ValueOffset(written.Field(_parent, 65003));
                    int hash = GetBuffer().AsSpan(manifest, 280).IndexOf("sha256:"u8) + 7;
                    ref byte digit = ref GetBuffer()[manifest + hash];
                    digit = digit == (byte)'0' ? (byte)'1' : (byte)'0';
                }
            }
        }

        private void WriteDirect(ReadOnlySpan<byte> bytes)
        {
            byte[] copy = bytes.ToArray();
            base.Write(copy, 0, copy.Length);
        }

        private bool TryGetSlot()
        {
            if (_slot != 0)
                return true;
            if (Length < 16 || !GetBuffer().AsSpan(0, 4).SequenceEqual("II*\0"u8))
                return false;

            var raw = new ClassicTiff(GetBuffer());
            int ifd = raw.Parent;
            if (ifd < 8 || ifd + 2 > Length || ifd + 2L + 12L * raw.Count(ifd) + 4 > Length
                || !raw.Tags(ifd).Contains(330))
                return false;

            _parent = ifd;
            _slot = raw.ValueOffset(raw.Field(ifd, 330));
            return true;
        }
    }

    private sealed class FailAtWrite(long location) : MemoryStream
    {
        internal bool Injected { get; private set; }

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (!Injected && Position == location)
            {
                Injected = true;
                throw new IOException("测试磁盘写入失败。");
            }

            base.Write(buffer, offset, count);
        }
    }

    private sealed class FailDirectorySeek(long location) : MemoryStream
    {
        internal bool Injected { get; private set; }

        public override long Seek(long offset, SeekOrigin origin)
        {
            if (!Injected && offset == location && origin == SeekOrigin.Begin)
            {
                Injected = true;
                return -1;
            }

            return base.Seek(offset, origin);
        }
    }
}
