using System.Text;
using System.Text.Json;
using Xunit;

namespace Lv6.Remark.Tiff.Tests;

/// <summary>验证 <c>FtifMetadata</c> 的 ASCII、版本、清单、摘要、轨迹尺寸与 UTF-8 校验契约。</summary>
public sealed class FtifMetadataTests
{
    private const ushort SignatureTag = 65000;
    private const ushort VersionTag = 65001;
    private const ushort TraceTag = 65002;
    private const ushort ManifestTag = 65003;
    private const ushort AppVersionTag = 65004;

    private const ushort ByteType = 1;
    private const ushort AsciiType = 2;
    private const ushort ShortType = 3;
    private const ushort LongType = 4;
    private const ushort UndefinedType = 7;

    private const int StringLimit = 256;
    private const int ManifestLimit = 64 << 10;
    private const int TraceLimit = 16 << 20;

    private const string NotAsciiMessage = "TIFF 标签 65004 不是 ASCII 字符串。";
    private const string InvalidAppVersionAsciiMessage = "TIFF 标签 65004 的 ASCII 字符串无效。";
    private const string InvalidManifestAsciiMessage = "TIFF 标签 65003 的 ASCII 字符串无效。";
    private const string InvalidAppVersionWriteMessage = "应用版本必须为简短的 ASCII 字符串。";
    private const string InvalidManifestMessage = "无法验证工程清单。";
    private const string OverlapMessage = "TIFF 标签数据与父目录重叠。";
    private const string AppVersionLimitMessage = "TIFF 标签 65004 的数据长度超限。";
    private const string ManifestLimitMessage = "TIFF 标签 65003 的数据长度超限。";
    private const string TraceLimitMessage = "图像或轨迹超过允许的大小。";
    private const string InvalidTraceTagMessage = "压缩轨迹标签无效。";
    private const string InvalidDeflateMessage = "轨迹 Deflate 数据损坏或不完整。";
    private const string InvalidTraceUtf8Message = "轨迹必须为无 BOM 的 UTF-8 字节。";

    [Theory]
    [InlineData("wrong-type-byte", FtifError.InvalidDirectory, NotAsciiMessage)]
    [InlineData("wrong-type-short", FtifError.InvalidDirectory, NotAsciiMessage)]
    [InlineData("count-zero", FtifError.InvalidDirectory, NotAsciiMessage)]
    [InlineData("count-one", FtifError.InvalidDirectory, NotAsciiMessage)]
    [InlineData("missing-nul", FtifError.InvalidDirectory, InvalidAppVersionAsciiMessage)]
    [InlineData("embedded-nul", FtifError.InvalidDirectory, InvalidAppVersionAsciiMessage)]
    [InlineData("non-ascii-high-byte", FtifError.InvalidDirectory, InvalidAppVersionAsciiMessage)]
    [InlineData("utf8-multibyte", FtifError.InvalidDirectory, InvalidAppVersionAsciiMessage)]
    [InlineData("control-tab", FtifError.InvalidDirectory, InvalidAppVersionAsciiMessage)]
    [InlineData("control-lf", FtifError.InvalidDirectory, InvalidAppVersionAsciiMessage)]
    [InlineData("control-cr", FtifError.InvalidDirectory, InvalidAppVersionAsciiMessage)]
    [InlineData("control-unit-sep", FtifError.InvalidDirectory, InvalidAppVersionAsciiMessage)]
    [InlineData("del-char", FtifError.InvalidDirectory, InvalidAppVersionAsciiMessage)]
    [InlineData("overlap-parent-dir", FtifError.InvalidDirectory, OverlapMessage)]
    [InlineData("exceeds-string-limit", FtifError.LimitExceeded, AppVersionLimitMessage)]
    public void ReadAsciiRejectsInvalidAppVersionTagShapeAndEncoding(
        string mutation,
        FtifError expectedError,
        string expectedMessage)
    {
        byte[] healthy = EncodeHealthy();
        var parent = (uint)new ClassicTiff(healthy).Parent;
        byte[] mutated = mutation switch
        {
            "wrong-type-byte" => ReplaceTag(healthy, AppVersionTag, ByteType, 6, "0.1.0\0"u8),
            "wrong-type-short" => ReplaceTag(healthy, AppVersionTag, ShortType, 3, new byte[6]),
            "count-zero" => ReplaceTag(healthy, AppVersionTag, AsciiType, 0, []),
            "count-one" => ReplaceTag(healthy, AppVersionTag, AsciiType, 1, [0]),
            "missing-nul" => ReplaceTag(healthy, AppVersionTag, AsciiType, 5, "0.1.0"u8),
            "embedded-nul" => ReplaceTag(healthy, AppVersionTag, AsciiType, 6, "0.1\00\0"u8),
            "non-ascii-high-byte" => ReplaceTag(healthy, AppVersionTag, AsciiType, 5, [(byte)'0', (byte)'.', (byte)'1', 0x80, 0]),
            "utf8-multibyte" => ReplaceUtf8WithNul(healthy, AppVersionTag, "版本"),
            "control-tab" => ReplaceTag(healthy, AppVersionTag, AsciiType, 4, "0\t1\0"u8),
            "control-lf" => ReplaceTag(healthy, AppVersionTag, AsciiType, 4, "0\n1\0"u8),
            "control-cr" => ReplaceTag(healthy, AppVersionTag, AsciiType, 4, "0\r1\0"u8),
            "control-unit-sep" => ReplaceTag(healthy, AppVersionTag, AsciiType, 4, [(byte)'0', 0x1f, (byte)'1', 0]),
            "del-char" => ReplaceTag(healthy, AppVersionTag, AsciiType, 4, [(byte)'0', 0x7f, (byte)'1', 0]),
            "overlap-parent-dir" => ReplaceTag(healthy, AppVersionTag, AsciiType, 6, [], forcedOffset: parent),
            "exceeds-string-limit" => ReplaceOversizedAscii(healthy, AppVersionTag, StringLimit + 1),
            _ => throw new ArgumentOutOfRangeException(nameof(mutation))
        };

        AssertReadDoesNotMutate(mutated, stream =>
        {
            var ex = Assert.Throws<FtifException>(() => FtifReader.Verify(stream, TiffFixture.ReadOptions, TiffFixture.Ct));
            Assert.Equal(expectedError, ex.Code);
            Assert.Equal(expectedMessage, ex.Message);

            var recovered = FtifReader.Read(stream, TiffFixture.ReadOptions, TiffFixture.Ct);
            Assert.Equal(FtifState.Editable, recovered.State);
            Assert.Null(recovered.AppVersion);
            Assert.Contains(expectedError, recovered.Warnings);
        });
    }

    [Fact]
    public void ReadAsciiAllowsPrintableAsciiBoundaryAtMaxLengthMinusOne()
    {
        string version = " ~" + new string('v', StringLimit - 3);
        Assert.Equal(StringLimit - 1, version.Length);
        var doc = TiffFixture.Document(TiffFixture.Pattern(13, 65, PixelLayout.Rgb24)) with { AppVersion = version };
        byte[] encoded = TiffFixture.Encode(doc);

        AssertReadDoesNotMutate(encoded, stream =>
        {
            _ = FtifReader.Verify(stream, TiffFixture.ReadOptions, TiffFixture.Ct);
            var read = FtifReader.Read(stream, TiffFixture.ReadOptions, TiffFixture.Ct);
            Assert.Equal(FtifState.Editable, read.State);
            Assert.Equal(version, read.AppVersion);
        });
    }

    [Theory]
    [MemberData(nameof(InvalidAppVersions))]
    public void ValidateAppVersionRejectsInvalidValuesBeforeWriting(string? version)
    {
        var doc = TiffFixture.Document(TiffFixture.Pattern(5, 5, PixelLayout.Rgb24)) with { AppVersion = version! };
        using var output = new MemoryStream();

        var manifestEx = Assert.Throws<FtifException>(() =>
            FtifWriter.ExpectedManifest(doc, TiffFixture.WriteOptions, TiffFixture.Ct));
        Assert.Equal(FtifError.InvalidDirectory, manifestEx.Code);
        Assert.Equal(InvalidAppVersionWriteMessage, manifestEx.Message);

        var writeEx = Assert.Throws<FtifException>(() =>
            FtifWriter.Write(output, doc, TiffFixture.WriteOptions, TiffFixture.Ct));
        Assert.Equal(FtifError.InvalidDirectory, writeEx.Code);
        Assert.Equal(InvalidAppVersionWriteMessage, writeEx.Message);
        Assert.Equal(0, output.Length);
    }

    public static TheoryData<string?> InvalidAppVersions() =>
    [
        new TheoryDataRow<string?>(null),
        string.Empty,
        new string('a', StringLimit),
        "1.0\t2",
        "1.0\n2",
        "1.0\r2",
        "1.0\0",
        "1.0\x1f",
        "1.0\x7f",
        "版本1.0",
        "1.0\u00e9"
    ];

    [Theory]
    [InlineData("wrong-type")]
    [InlineData("too-short")]
    [InlineData("too-long")]
    [InlineData("missing-nul")]
    [InlineData("wrong-text")]
    [InlineData("overlap-parent-dir")]
    public void HasSignatureRejectsMalformedSignatureTags(string mutation)
    {
        byte[] healthy = EncodeHealthy();
        uint parent = (uint)new ClassicTiff(healthy).Parent;
        byte[] mutated = mutation switch
        {
            "wrong-type" => ReplaceTag(healthy, SignatureTag, ByteType, 11, "LV6-REMARK\0"u8),
            "too-short" => ReplaceTag(healthy, SignatureTag, AsciiType, 10, "LV6-REMARK"u8),
            "too-long" => ReplaceTag(healthy, SignatureTag, AsciiType, 12, "LV6-REMARK \0"u8),
            "missing-nul" => ReplaceTag(healthy, SignatureTag, AsciiType, 11, "LV6-REMARKX"u8),
            "wrong-text" => ReplaceTag(healthy, SignatureTag, AsciiType, 11, "LV6-REMARX\0"u8),
            "overlap-parent-dir" => ReplaceTag(healthy, SignatureTag, AsciiType, 11, [], forcedOffset: parent),
            _ => throw new ArgumentOutOfRangeException(nameof(mutation))
        };

        AssertReadDoesNotMutate(mutated, stream =>
        {
            Assert.Equal(TiffKind.Standard, FtifReader.Probe(stream, TiffFixture.ReadOptions));
            var ex = Assert.Throws<FtifException>(() => FtifReader.Verify(stream, TiffFixture.ReadOptions, TiffFixture.Ct));
            Assert.Equal(FtifError.InvalidDirectory, ex.Code);
            Assert.Equal("未找到工程签名。", ex.Message);
        });
    }

    [Theory]
    [InlineData("missing-version", FtifError.InvalidDirectory, null)]
    [InlineData("wrong-type-long", FtifError.InvalidDirectory, null)]
    [InlineData("wrong-count-two", FtifError.InvalidDirectory, null)]
    [InlineData("version-zero", FtifError.UnsupportedVersion, (ushort)0)]
    [InlineData("version-two", FtifError.UnsupportedVersion, (ushort)2)]
    public void ReadVersionRejectsMissingInvalidTypeAndUnsupportedValues(
        string mutation,
        FtifError expectedError,
        ushort? expectedReadVersion)
    {
        byte[] healthy = EncodeHealthy();
        byte[] mutated = mutation switch
        {
            "missing-version" => RenameTag(healthy, VersionTag, 65009),
            "wrong-type-long" => ReplaceTag(healthy, VersionTag, LongType, 1, [1, 0, 0, 0]),
            "wrong-count-two" => ReplaceTag(healthy, VersionTag, ShortType, 2, [1, 0, 0, 0]),
            "version-zero" => ReplaceTag(healthy, VersionTag, ShortType, 1, [0, 0]),
            "version-two" => ReplaceTag(healthy, VersionTag, ShortType, 1, [2, 0]),
            _ => throw new ArgumentOutOfRangeException(nameof(mutation))
        };

        AssertReadDoesNotMutate(mutated, stream =>
        {
            var verifyEx = Assert.Throws<FtifException>(() =>
                FtifReader.Verify(stream, TiffFixture.ReadOptions, TiffFixture.Ct));
            Assert.Equal(expectedError, verifyEx.Code);

            if (expectedReadVersion is ushort unsupported)
            {
                var read = FtifReader.Read(stream, TiffFixture.ReadOptions, TiffFixture.Ct);
                Assert.Equal(FtifState.FlatReadOnly, read.State);
                Assert.Equal(unsupported, read.UnsupportedContainerVersion);
                Assert.Contains(FtifError.UnsupportedVersion, read.Warnings);
            }
            else
            {
                var readEx = Assert.Throws<FtifException>(() =>
                    FtifReader.Read(stream, TiffFixture.ReadOptions, TiffFixture.Ct));
                Assert.Equal(expectedError, readEx.Code);
            }
        });
    }

    [Fact]
    public void ReadManifestAllowsJsonWhitespaceAndRejectsDisallowedBytesAndBounds()
    {
        byte[] healthy = EncodeHealthy();
        var (baseHash, traceHash, compositeHash) = ReadManifestHashes(healthy);
        string pretty = "{\r\n\t\"v\": 1,\n\t\"canvas\": [13, 65],\r\n\t\"base\": \"" + baseHash
            + "\",\n\t\"trace\": \"" + traceHash + "\",\n\t\"composite\": \"" + compositeHash + "\"\r\n}";

        byte[] withWhitespace = ReplaceManifestString(healthy, pretty);
        AssertReadDoesNotMutate(withWhitespace, stream =>
        {
            var manifest = FtifReader.Verify(stream, TiffFixture.ReadOptions, TiffFixture.Ct);
            Assert.Equal(1, manifest.V);
            Assert.Equal([13, 65], manifest.Canvas);
            Assert.Equal(baseHash, manifest.Base);
            Assert.Equal(traceHash, manifest.Trace);
            Assert.Equal(compositeHash, manifest.Composite);
        });

        string valid = ReadManifestJson(healthy);
        byte[] validBytes = Encoding.ASCII.GetBytes(valid);
        byte[] invalidNoNul = ReplaceTag(healthy, ManifestTag, AsciiType, (uint)validBytes.Length, validBytes);
        AssertManifestError(invalidNoNul, FtifError.InvalidDirectory, InvalidManifestAsciiMessage);

        // Insert each disallowed byte inside otherwise valid JSON whitespace positions so
        // rejection is guaranteed to come from ReadAscii/IsAscii rather than JsonDocument.Parse.
        foreach (byte bad in new byte[] { 0x08, 0x0b, 0x1f, 0x7f, 0x80 })
        {
            byte[] payload = [validBytes[0], bad, .. validBytes.AsSpan(1), 0];
            byte[] mutated = ReplaceTag(healthy, ManifestTag, AsciiType, (uint)payload.Length, payload);
            AssertManifestError(mutated, FtifError.InvalidDirectory, InvalidManifestAsciiMessage);
        }

        byte[] oversized = ReplaceOversizedAscii(healthy, ManifestTag, ManifestLimit + 1);
        AssertManifestError(oversized, FtifError.LimitExceeded, ManifestLimitMessage);

        uint parent = (uint)new ClassicTiff(healthy).Parent;
        byte[] overlapping = ReplaceTag(healthy, ManifestTag, AsciiType, (uint)(validBytes.Length + 1), [], forcedOffset: parent);
        AssertManifestError(overlapping, FtifError.InvalidDirectory, OverlapMessage);
    }

    [Theory]
    [InlineData("root-array", "none")]
    [InlineData("root-string", "none")]
    [InlineData("root-null", "none")]
    [InlineData("root-number", "none")]
    [InlineData("invalid-json", "json")]
    [InlineData("trailing-garbage", "json")]
    [InlineData("depth-exceeded", "json-depth")]
    [InlineData("missing-v", "none")]
    [InlineData("missing-canvas", "none")]
    [InlineData("missing-base", "none")]
    [InlineData("missing-trace", "none")]
    [InlineData("missing-composite", "none")]
    [InlineData("extra-unknown-field", "none")]
    [InlineData("duplicate-key-five-fields", "none")]
    [InlineData("duplicate-key-six-fields", "none")]
    [InlineData("version-zero", "none")]
    [InlineData("version-two", "none")]
    [InlineData("version-negative", "none")]
    [InlineData("version-string", "invalid-op")]
    [InlineData("version-bool", "invalid-op")]
    [InlineData("version-float", "format")]
    [InlineData("version-overflow", "format")]
    [InlineData("canvas-not-array", "invalid-op")]
    [InlineData("canvas-empty", "none")]
    [InlineData("canvas-one", "none")]
    [InlineData("canvas-three", "none")]
    [InlineData("canvas-width-zero", "none")]
    [InlineData("canvas-height-zero", "none")]
    [InlineData("canvas-width-negative", "none")]
    [InlineData("canvas-height-negative", "none")]
    [InlineData("canvas-float", "format")]
    [InlineData("canvas-string", "invalid-op")]
    [InlineData("canvas-bool", "invalid-op")]
    [InlineData("canvas-overflow", "format")]
    public void ReadManifestRejectsMalformedSchemaAndFieldValues(string mutation, string expectedInner)
    {
        byte[] healthy = EncodeHealthy();
        var (b, t, c) = ReadManifestHashes(healthy);
        string manifest = mutation switch
        {
            "root-array" => "[]",
            "root-string" => "\"manifest\"",
            "root-null" => "null",
            "root-number" => "123",
            "invalid-json" => "{invalid",
            "trailing-garbage" => $"{BuildManifest("1", "[13,65]", Quote(b), Quote(t), Quote(c))} {{}}",
            "depth-exceeded" => BuildManifest("1", "[[[[[1]]]]]", Quote(b), Quote(t), Quote(c)),
            "missing-v" => $"{{\"canvas\":[13,65],\"base\":{Quote(b)},\"trace\":{Quote(t)},\"composite\":{Quote(c)}}}",
            "missing-canvas" => $"{{\"v\":1,\"base\":{Quote(b)},\"trace\":{Quote(t)},\"composite\":{Quote(c)}}}",
            "missing-base" => $"{{\"v\":1,\"canvas\":[13,65],\"trace\":{Quote(t)},\"composite\":{Quote(c)}}}",
            "missing-trace" => $"{{\"v\":1,\"canvas\":[13,65],\"base\":{Quote(b)},\"composite\":{Quote(c)}}}",
            "missing-composite" => $"{{\"v\":1,\"canvas\":[13,65],\"base\":{Quote(b)},\"trace\":{Quote(t)}}}",
            "extra-unknown-field" => $"{{\"v\":1,\"canvas\":[13,65],\"base\":{Quote(b)},\"trace\":{Quote(t)},\"composite\":{Quote(c)},\"extra\":1}}",
            "duplicate-key-five-fields" => $"{{\"v\":1,\"v\":1,\"canvas\":[13,65],\"base\":{Quote(b)},\"trace\":{Quote(t)}}}",
            "duplicate-key-six-fields" => $"{{\"v\":1,\"v\":1,\"canvas\":[13,65],\"base\":{Quote(b)},\"trace\":{Quote(t)},\"composite\":{Quote(c)}}}",
            "version-zero" => BuildManifest("0", "[13,65]", Quote(b), Quote(t), Quote(c)),
            "version-two" => BuildManifest("2", "[13,65]", Quote(b), Quote(t), Quote(c)),
            "version-negative" => BuildManifest("-1", "[13,65]", Quote(b), Quote(t), Quote(c)),
            "version-string" => BuildManifest("\"1\"", "[13,65]", Quote(b), Quote(t), Quote(c)),
            "version-bool" => BuildManifest("true", "[13,65]", Quote(b), Quote(t), Quote(c)),
            "version-float" => BuildManifest("1.5", "[13,65]", Quote(b), Quote(t), Quote(c)),
            "version-overflow" => BuildManifest("999999999999", "[13,65]", Quote(b), Quote(t), Quote(c)),
            "canvas-not-array" => BuildManifest("1", "{}", Quote(b), Quote(t), Quote(c)),
            "canvas-empty" => BuildManifest("1", "[]", Quote(b), Quote(t), Quote(c)),
            "canvas-one" => BuildManifest("1", "[13]", Quote(b), Quote(t), Quote(c)),
            "canvas-three" => BuildManifest("1", "[13,65,1]", Quote(b), Quote(t), Quote(c)),
            "canvas-width-zero" => BuildManifest("1", "[0,65]", Quote(b), Quote(t), Quote(c)),
            "canvas-height-zero" => BuildManifest("1", "[13,0]", Quote(b), Quote(t), Quote(c)),
            "canvas-width-negative" => BuildManifest("1", "[-13,65]", Quote(b), Quote(t), Quote(c)),
            "canvas-height-negative" => BuildManifest("1", "[13,-65]", Quote(b), Quote(t), Quote(c)),
            "canvas-float" => BuildManifest("1", "[13.5,65]", Quote(b), Quote(t), Quote(c)),
            "canvas-string" => BuildManifest("1", "[\"13\",65]", Quote(b), Quote(t), Quote(c)),
            "canvas-bool" => BuildManifest("1", "[true,65]", Quote(b), Quote(t), Quote(c)),
            "canvas-overflow" => BuildManifest("1", "[999999999999,65]", Quote(b), Quote(t), Quote(c)),
            _ => throw new ArgumentOutOfRangeException(nameof(mutation))
        };

        byte[] mutated = ReplaceManifestString(healthy, manifest);
        AssertReadDoesNotMutate(mutated, stream =>
        {
            var verifyEx = Assert.Throws<FtifException>(() =>
                FtifReader.Verify(stream, TiffFixture.ReadOptions, TiffFixture.Ct));
            Assert.Equal(FtifError.InvalidDirectory, verifyEx.Code);
            Assert.Equal(InvalidManifestMessage, verifyEx.Message);
            AssertManifestInnerException(verifyEx, expectedInner);

            var readEx = Assert.Throws<FtifException>(() =>
                FtifReader.Read(stream, TiffFixture.ReadOptions, TiffFixture.Ct));
            Assert.Equal(FtifError.InvalidDirectory, readEx.Code);
            Assert.Equal(InvalidManifestMessage, readEx.Message);
            AssertManifestInnerException(readEx, expectedInner);
        });
    }

    [Fact]
    public void ReadManifestRejectsCanvasExceedingDefaultPixelLimit()
    {
        byte[] healthy = EncodeHealthy();
        var (b, t, c) = ReadManifestHashes(healthy);
        string manifest = BuildManifest("1", "[20000,20000]", Quote(b), Quote(t), Quote(c));
        byte[] mutated = ReplaceManifestString(healthy, manifest);

        AssertManifestError(mutated, FtifError.LimitExceeded, TraceLimitMessage);
    }

    [Theory]
    [MemberData(nameof(InvalidHashCases))]
    public void ReadManifestRejectsInvalidHashFormats(string field, string rawJsonValue, string expectedInner)
    {
        byte[] healthy = EncodeHealthy();
        var (b, t, c) = ReadManifestHashes(healthy);
        string baseJson = field == "base" ? rawJsonValue : Quote(b);
        string traceJson = field == "trace" ? rawJsonValue : Quote(t);
        string compositeJson = field == "composite" ? rawJsonValue : Quote(c);

        byte[] mutated = ReplaceManifestString(healthy, BuildManifest("1", "[13,65]", baseJson, traceJson, compositeJson));
        AssertReadDoesNotMutate(mutated, stream =>
        {
            var verifyEx = Assert.Throws<FtifException>(() =>
                FtifReader.Verify(stream, TiffFixture.ReadOptions, TiffFixture.Ct));
            Assert.Equal(FtifError.InvalidDirectory, verifyEx.Code);
            Assert.Equal(InvalidManifestMessage, verifyEx.Message);
            AssertManifestInnerException(verifyEx, expectedInner);

            var readEx = Assert.Throws<FtifException>(() =>
                FtifReader.Read(stream, TiffFixture.ReadOptions, TiffFixture.Ct));
            Assert.Equal(FtifError.InvalidDirectory, readEx.Code);
            Assert.Equal(InvalidManifestMessage, readEx.Message);
            AssertManifestInnerException(readEx, expectedInner);
        });
    }

    public static TheoryData<string, string, string> InvalidHashCases()
    {
        string[] fields = ["base", "trace", "composite"];
        (string Value, string Inner)[] badValues =
        [
            ("\"\"", "none"),
            ("null", "none"),
            ("123", "invalid-op"),
            ("true", "invalid-op"),
            (Quote("sha256:" + new string('a', 63)), "none"),
            (Quote("sha256:" + new string('a', 65)), "none"),
            (Quote("sha512:" + new string('a', 64)), "none"),
            (Quote("SHA256:" + new string('a', 64)), "none"),
            (Quote("sha256:" + new string('A', 64)), "none"),
            (Quote("sha256:" + new string('0', 63) + "g"), "none"),
            (Quote("sha256:" + new string('0', 31) + "-" + new string('0', 32)), "none"),
            (Quote("sha256:" + new string('0', 63) + " "), "none")
        ];

        var data = new TheoryData<string, string, string>();
        foreach (string field in fields)
        {
            foreach (var (value, inner) in badValues)
                data.Add(field, value, inner);
        }

        return data;
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("utf8-bom")]
    [InlineData("lone-ff")]
    [InlineData("truncated-2byte")]
    [InlineData("overlong")]
    [InlineData("surrogate")]
    public void PackTraceRejectsEmptyBomAndInvalidUtf8(string kind)
    {
        byte[] trace = kind switch
        {
            "empty" => [],
            "utf8-bom" => [0xef, 0xbb, 0xbf, (byte)'{', (byte)'}'],
            "lone-ff" => [0xff],
            "truncated-2byte" => [0xc3],
            "overlong" => [0xc0, 0xaf],
            "surrogate" => [0xed, 0xa0, 0x80],
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };

        var doc = TiffFixture.Document(TiffFixture.Pattern(5, 5, PixelLayout.Rgb24)) with { TraceUtf8 = trace };
        var ex = Assert.Throws<FtifException>(() =>
            FtifWriter.ExpectedManifest(doc, TiffFixture.WriteOptions, TiffFixture.Ct));
        Assert.Equal(FtifError.InvalidTrace, ex.Code);
        Assert.Equal(InvalidTraceUtf8Message, ex.Message);
    }

    [Fact]
    public void SnapshotAndPackTraceEnforceConfiguredAndHardSizeLimits()
    {
        var baseDoc = TiffFixture.Document(TiffFixture.Pattern(5, 5, PixelLayout.Rgb24));

        // Note: Lv6.Remark.Tiff only exposes InternalsVisibleTo to Lv6.Remark, not to this test assembly.
        // Via public FtifWriter.ExpectedManifest, uncompressed limits are enforced by SnapshotTrace first.
        var traceTooSmall = new FtifWriteOptions(new FtifLimits(MaxTraceBytes: baseDoc.TraceUtf8.Length - 1));
        var traceLimitEx = Assert.Throws<FtifException>(() =>
            FtifWriter.ExpectedManifest(baseDoc, traceTooSmall, TiffFixture.Ct));
        Assert.Equal(FtifError.LimitExceeded, traceLimitEx.Code);
        Assert.Equal(TraceLimitMessage, traceLimitEx.Message);

        // Hard TraceLimit (16 MiB) overrides a larger configured MaxTraceBytes.
        byte[] overHardLimit = new byte[TraceLimit + 1];
        Array.Fill(overHardLimit, (byte)' ');
        var overHardDoc = baseDoc with { TraceUtf8 = overHardLimit };
        var higherConfigured = new FtifWriteOptions(new FtifLimits(MaxTraceBytes: 20 << 20));
        var hardLimitEx = Assert.Throws<FtifException>(() =>
            FtifWriter.ExpectedManifest(overHardDoc, higherConfigured, TiffFixture.Ct));
        Assert.Equal(FtifError.LimitExceeded, hardLimitEx.Code);
        Assert.Equal(TraceLimitMessage, hardLimitEx.Message);

        // Valid uncompressed trace within MaxTraceBytes passes SnapshotTrace and ValidateUtf8,
        // so MaxCompressedTraceBytes is enforced directly by PackTrace.
        var packedTooSmall = new FtifWriteOptions(new FtifLimits(MaxCompressedTraceBytes: 4));
        var packedLimitEx = Assert.Throws<FtifException>(() =>
            FtifWriter.ExpectedManifest(baseDoc, packedTooSmall, TiffFixture.Ct));
        Assert.Equal(FtifError.LimitExceeded, packedLimitEx.Code);
        Assert.Equal(TraceLimitMessage, packedLimitEx.Message);
    }

    [Theory]
    [InlineData("missing-trace-tag", FtifError.InvalidDirectory, "TIFF 目录缺少标签 65002。")]
    [InlineData("wrong-type-byte", FtifError.InvalidTrace, InvalidTraceTagMessage)]
    [InlineData("wrong-type-ascii", FtifError.InvalidTrace, InvalidTraceTagMessage)]
    [InlineData("count-zero", FtifError.InvalidTrace, InvalidTraceTagMessage)]
    [InlineData("overlap-parent-dir", FtifError.InvalidDirectory, OverlapMessage)]
    [InlineData("corrupt-deflate", FtifError.InvalidTrace, InvalidDeflateMessage)]
    [InlineData("truncated-deflate", FtifError.InvalidTrace, InvalidDeflateMessage)]
    [InlineData("deflate-empty-payload", FtifError.InvalidTrace, InvalidTraceUtf8Message)]
    [InlineData("deflate-utf8-bom", FtifError.InvalidTrace, InvalidTraceUtf8Message)]
    [InlineData("deflate-invalid-utf8-continuation", FtifError.InvalidTrace, InvalidTraceUtf8Message)]
    [InlineData("deflate-invalid-utf8-truncated", FtifError.InvalidTrace, InvalidTraceUtf8Message)]
    [InlineData("deflate-invalid-utf8-surrogate", FtifError.InvalidTrace, InvalidTraceUtf8Message)]
    public void ReadTraceRejectsInvalidTagBoundsDeflateAndUtf8(
        string mutation,
        FtifError expectedError,
        string expectedMessage)
    {
        byte[] healthy = EncodeHealthy();
        var raw = new ClassicTiff(healthy);
        int traceEntry = raw.Field(raw.Parent, TraceTag);
        int packedLength = raw.Get32(traceEntry + 4);
        byte[] packed = healthy.AsSpan(raw.ValueOffset(traceEntry), packedLength).ToArray();
        uint parent = (uint)raw.Parent;

        byte[] mutated = mutation switch
        {
            "missing-trace-tag" => RenameTag(healthy, TraceTag, 65008),
            "wrong-type-byte" => ReplaceTag(healthy, TraceTag, ByteType, 1, [0]),
            "wrong-type-ascii" => ReplaceTag(healthy, TraceTag, AsciiType, 4, "[]\0\0"u8),
            "count-zero" => ReplaceTag(healthy, TraceTag, UndefinedType, 0, []),
            "overlap-parent-dir" => ReplaceTag(healthy, TraceTag, UndefinedType, 10, [], forcedOffset: parent),
            "corrupt-deflate" => ReplaceTag(healthy, TraceTag, UndefinedType, 4, [0xff, 0xff, 0xff, 0xff]),
            "truncated-deflate" => ReplaceTag(healthy, TraceTag, UndefinedType, (uint)(packed.Length - 1), packed.AsSpan(0, packed.Length - 1)),
            // RFC 1951 final fixed-Huffman end-of-block (BFINAL=1, BTYPE=01, sym=256):
            // non-empty Deflate tag that decompresses to 0 bytes so ValidateUtf8 is actually reached.
            "deflate-empty-payload" => ReplaceTag(healthy, TraceTag, UndefinedType, 2, [0x03, 0x00]),
            "deflate-utf8-bom" => ReplacePackedTrace(healthy, [0xef, 0xbb, 0xbf, (byte)'{', (byte)'}']),
            "deflate-invalid-utf8-continuation" => ReplacePackedTrace(healthy, [0x80]),
            "deflate-invalid-utf8-truncated" => ReplacePackedTrace(healthy, [0xe4, 0xb8]),
            "deflate-invalid-utf8-surrogate" => ReplacePackedTrace(healthy, [0xed, 0xa0, 0x80]),
            _ => throw new ArgumentOutOfRangeException(nameof(mutation))
        };

        AssertReadDoesNotMutate(mutated, stream =>
        {
            var verifyEx = Assert.Throws<FtifException>(() =>
                FtifReader.Verify(stream, TiffFixture.ReadOptions, TiffFixture.Ct));
            Assert.Equal(expectedError, verifyEx.Code);
            Assert.Equal(expectedMessage, verifyEx.Message);

            var read = FtifReader.Read(stream, TiffFixture.ReadOptions, TiffFixture.Ct);
            Assert.Equal(FtifState.FlatReadOnly, read.State);
            Assert.Contains(expectedError, read.Warnings);
            Assert.True(read.TraceUtf8.IsEmpty);
        });
    }

    [Fact]
    public void ReadTraceEnforcesExactDecompressedAndCompressedBoundaries()
    {
        var doc = TiffFixture.Document(TiffFixture.Pattern(13, 65, PixelLayout.Rgb24));
        byte[] encoded = TiffFixture.Encode(doc);
        var raw = new ClassicTiff(encoded);
        int packedLength = raw.Get32(raw.Field(raw.Parent, TraceTag) + 4);
        int traceLength = doc.TraceUtf8.Length;

        AssertReadDoesNotMutate(encoded, stream =>
        {
            var exact = new FtifReadOptions(new FtifLimits(MaxTraceBytes: traceLength, MaxCompressedTraceBytes: packedLength));
            _ = FtifReader.Verify(stream, exact, TiffFixture.Ct);

            var oneByteShortTrace = new FtifReadOptions(new FtifLimits(MaxTraceBytes: traceLength - 1, MaxCompressedTraceBytes: packedLength));
            var decompEx = Assert.Throws<FtifException>(() =>
                FtifReader.Verify(stream, oneByteShortTrace, TiffFixture.Ct));
            Assert.Equal(FtifError.LimitExceeded, decompEx.Code);
            Assert.Equal(TraceLimitMessage, decompEx.Message);

            var recovered = FtifReader.Read(stream, oneByteShortTrace, TiffFixture.Ct);
            Assert.Equal(FtifState.FlatReadOnly, recovered.State);
            Assert.Contains(FtifError.LimitExceeded, recovered.Warnings);

            var oneByteShortPacked = new FtifReadOptions(new FtifLimits(MaxTraceBytes: traceLength, MaxCompressedTraceBytes: packedLength - 1));
            var packedEx = Assert.Throws<FtifException>(() =>
                FtifReader.Verify(stream, oneByteShortPacked, TiffFixture.Ct));
            Assert.Equal(FtifError.LimitExceeded, packedEx.Code);
            Assert.Equal("TIFF 标签 65002 的数据长度超限。", packedEx.Message);
        });
    }

    private static void AssertManifestInnerException(FtifException ex, string expectedInner)
    {
        switch (expectedInner)
        {
            case "none":
                Assert.Null(ex.InnerException);
                break;
            case "json":
                Assert.IsType<JsonException>(ex.InnerException, exactMatch: false);
                break;
            case "json-depth":
                var jsonEx = Assert.IsType<JsonException>(ex.InnerException, exactMatch: false);
                Assert.Contains("depth", jsonEx.Message, StringComparison.OrdinalIgnoreCase);
                break;
            case "invalid-op":
                Assert.IsType<InvalidOperationException>(ex.InnerException);
                break;
            case "format":
                Assert.IsType<FormatException>(ex.InnerException);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(expectedInner));
        }
    }

    private static byte[] EncodeHealthy() =>
        TiffFixture.Encode(TiffFixture.Document(TiffFixture.Pattern(13, 65, PixelLayout.Rgb24)));

    private static void AssertManifestError(byte[] bytes, FtifError expected, string expectedMessage)
    {
        AssertReadDoesNotMutate(bytes, stream =>
        {
            var verifyEx = Assert.Throws<FtifException>(() =>
                FtifReader.Verify(stream, TiffFixture.ReadOptions, TiffFixture.Ct));
            Assert.Equal(expected, verifyEx.Code);
            Assert.Equal(expectedMessage, verifyEx.Message);

            var readEx = Assert.Throws<FtifException>(() =>
                FtifReader.Read(stream, TiffFixture.ReadOptions, TiffFixture.Ct));
            Assert.Equal(expected, readEx.Code);
            Assert.Equal(expectedMessage, readEx.Message);
        });
    }

    private static void AssertReadDoesNotMutate(byte[] bytes, Action<MemoryStream> action)
    {
        byte[] snapshot = bytes.ToArray();
        using var stream = new MemoryStream(bytes, writable: false);
        action(stream);
        Assert.Equal(snapshot, bytes);
    }

    private static string ReadManifestJson(byte[] bytes)
    {
        var raw = new ClassicTiff(bytes);
        int field = raw.Field(raw.Parent, ManifestTag);
        int offset = raw.ValueOffset(field);
        int count = raw.Get32(field + 4);
        return Encoding.ASCII.GetString(bytes, offset, count - 1);
    }

    private static (string Base, string Trace, string Composite) ReadManifestHashes(byte[] bytes)
    {
        using var doc = JsonDocument.Parse(ReadManifestJson(bytes));
        var root = doc.RootElement;
        return (
            root.GetProperty("base").GetString()!,
            root.GetProperty("trace").GetString()!,
            root.GetProperty("composite").GetString()!);
    }

    private static string BuildManifest(string v, string canvas, string baseJson, string traceJson, string compositeJson) =>
        $"{{\"v\":{v},\"canvas\":{canvas},\"base\":{baseJson},\"trace\":{traceJson},\"composite\":{compositeJson}}}";

    private static string Quote(string value) => JsonSerializer.Serialize(value);

    private static byte[] ReplaceManifestString(byte[] source, string manifest)
    {
        byte[] payload = [.. Encoding.ASCII.GetBytes(manifest), 0];
        return ReplaceTag(source, ManifestTag, AsciiType, (uint)payload.Length, payload);
    }

    private static byte[] ReplaceUtf8WithNul(byte[] source, ushort tag, string text)
    {
        byte[] payload = [.. Encoding.UTF8.GetBytes(text), 0];
        return ReplaceTag(source, tag, AsciiType, (uint)payload.Length, payload);
    }

    private static byte[] ReplaceOversizedAscii(byte[] source, ushort tag, int count)
    {
        byte[] payload = new byte[count];
        Array.Fill(payload, (byte)'a');
        payload[^1] = 0;
        return ReplaceTag(source, tag, AsciiType, (uint)count, payload);
    }

    private static byte[] ReplacePackedTrace(byte[] source, ReadOnlySpan<byte> uncompressed)
    {
        byte[] packed = TiffFixture.Compress(uncompressed);
        return ReplaceTag(source, TraceTag, UndefinedType, (uint)packed.Length, packed);
    }

    private static byte[] RenameTag(byte[] source, ushort oldTag, ushort newTag)
    {
        byte[] copy = source.ToArray();
        var raw = new ClassicTiff(copy);
        raw.Set16(raw.Field(raw.Parent, oldTag), newTag);
        return copy;
    }

    private static byte[] ReplaceTag(
        byte[] source,
        ushort tag,
        ushort type,
        uint count,
        ReadOnlySpan<byte> payload,
        uint? forcedOffset = null)
    {
        int elementSize = type switch
        {
            3 or 8 => 2,
            4 or 9 or 11 or 13 => 4,
            5 or 10 or 12 => 8,
            _ => 1
        };
        long byteLength = (long)count * elementSize;
        bool append = forcedOffset is null && byteLength > 4;

        byte[] copy = append ? new byte[source.Length + payload.Length] : source.ToArray();
        if (append)
        {
            source.CopyTo(copy, 0);
            payload.CopyTo(copy.AsSpan(source.Length));
        }

        var raw = new ClassicTiff(copy);
        int field = raw.Field(raw.Parent, tag);
        raw.Set16(field + 2, type);
        raw.Set32(field + 4, count);
        copy.AsSpan(field + 8, 4).Clear();

        if (forcedOffset is uint offset)
            raw.Set32(field + 8, offset);
        else if (append)
            raw.Set32(field + 8, (uint)source.Length);
        else
            payload.Slice(0, Math.Min(payload.Length, 4)).CopyTo(copy.AsSpan(field + 8, 4));

        return copy;
    }
}
