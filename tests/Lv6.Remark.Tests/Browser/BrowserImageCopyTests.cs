using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Lv6.Remark.Hosting.Diagnostics;
using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Presentation.Views;
using Lv6.Remark.Tests.Editor;
using Lv6.Remark.Tests.Infrastructure;
using Lv6.Remark.Tiff;
using SkiaSharp;
using Xunit;

namespace Lv6.Remark.Tests.Browser;

[Collection(SettingsDiagnosticCollection.Name)]
public sealed class BrowserImageCopyTests
{
    private static readonly FtifLimits Limits = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [AvaloniaFact]
    public async Task CopiesSavedFtifCompositeAtOriginalSize()
    {
        using var files = new BrowserTestFiles();
        // ProjectRecoveryTests.CreateProject 写出蓝底（#0000FF）与红成图（#FF0000），宽 512 大于缩略图 256。
        string path = files.Add("project.ftif", ProjectRecoveryTests.CreateProject(Ct, width: 512));
        var window = new BrowserWindow();
        try
        {
            var clipboard = Assert.IsType<IClipboard>(window.Clipboard, exactMatch: false);
            var service = new BrowserImageCopyService(Limits, new FtifCodec(Limits));

            var outcome = await service.CopyAsync(path, () => clipboard, () => true, Ct);

            var succeeded = Assert.IsType<BrowserImageCopyOutcome.Succeeded>(outcome);
            Assert.Equal(512, succeeded.Width);
            Assert.Equal(16, succeeded.Height);
            Assert.False(service.IsBusy);

            using var copied = await clipboard.TryGetBitmapAsync();
            Assert.NotNull(copied);
            using var decoded = DecodeBitmap(copied);
            Assert.Equal(512, decoded.Width);
            Assert.Equal(16, decoded.Height);
            Assert.Equal(SKColors.Red, decoded.GetPixel(0, 0));
            Assert.Equal(SKColors.Red, decoded.GetPixel(511, 15));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task CopiesPlainImageAtOriginalSize()
    {
        using var files = new BrowserTestFiles();
        string path = files.Add("large.png", CreateSolidPng(640, 400, new SKColor(18, 120, 210, 255)));
        var window = new BrowserWindow();
        try
        {
            var clipboard = Assert.IsType<IClipboard>(window.Clipboard, exactMatch: false);
            var service = new BrowserImageCopyService(Limits, new FtifCodec(Limits));

            var outcome = await service.CopyAsync(path, () => clipboard, () => true, Ct);

            var succeeded = Assert.IsType<BrowserImageCopyOutcome.Succeeded>(outcome);
            Assert.Equal(640, succeeded.Width);
            Assert.Equal(400, succeeded.Height);

            using var copied = await clipboard.TryGetBitmapAsync();
            Assert.NotNull(copied);
            using var decoded = DecodeBitmap(copied);
            Assert.Equal(640, decoded.Width);
            Assert.Equal(400, decoded.Height);
            Assert.Equal(new SKColor(18, 120, 210, 255), decoded.GetPixel(320, 200));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task CopiesPlainTiffAtOriginalSize()
    {
        using var files = new BrowserTestFiles();
        var pixels = new PixelBuffer(
            320,
            24,
            PixelLayout.Rgb24,
            Enumerable.Repeat(new byte[] { 40, 180, 90 }, 320 * 24).SelectMany(p => p).ToArray());
        using var buffer = new MemoryStream();
        TiffEncoder.Write(buffer, pixels, new Dpi(96, 96), new FtifWriteOptions(Limits), Ct);
        string path = files.Add("plain.tif", buffer.ToArray());

        var window = new BrowserWindow();
        try
        {
            var clipboard = Assert.IsType<IClipboard>(window.Clipboard, exactMatch: false);
            var service = new BrowserImageCopyService(Limits, new FtifCodec(Limits));

            var outcome = await service.CopyAsync(path, () => clipboard, () => true, Ct);

            var succeeded = Assert.IsType<BrowserImageCopyOutcome.Succeeded>(outcome);
            Assert.Equal(320, succeeded.Width);
            Assert.Equal(24, succeeded.Height);

            using var copied = await clipboard.TryGetBitmapAsync();
            Assert.NotNull(copied);
            using var decoded = DecodeBitmap(copied);
            Assert.Equal(320, decoded.Width);
            Assert.Equal(24, decoded.Height);
            Assert.Equal(new SKColor(40, 180, 90, 255), decoded.GetPixel(10, 10));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RejectsBrokenFtifCompositeWithoutFallback(bool damageThumbnail)
    {
        using var files = new BrowserTestFiles();
        byte[] healthy = ProjectRecoveryTests.CreateProject(Ct, width: 512);
        byte[] damaged = (byte[])healthy.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(ProjectRecoveryTests.FindFieldValue(damaged, 273), 1);
        if (damageThumbnail)
        {
            int subIfdOffsets = (int)BinaryPrimitives.ReadUInt32LittleEndian(ProjectRecoveryTests.FindFieldValue(damaged, 330));
            BinaryPrimitives.WriteUInt32LittleEndian(damaged.AsSpan(subIfdOffsets + 4), uint.MaxValue);
        }

        string path = files.Add("damaged.ftif", damaged);
        var window = new BrowserWindow();
        try
        {
            var clipboard = Assert.IsType<IClipboard>(window.Clipboard, exactMatch: false);
            await clipboard.ClearAsync();
            var service = new BrowserImageCopyService(Limits, new FtifCodec(Limits));

            var outcome = await service.CopyAsync(path, () => clipboard, () => true, Ct);

            var failed = Assert.IsType<BrowserImageCopyOutcome.Failed>(outcome);
            Assert.Equal(Strings.Browser_ExportCompositeUnreadable, failed.UserMessage);
            Assert.Null(await clipboard.TryGetBitmapAsync());
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task RejectsConcurrentCopy()
    {
        using var files = new BrowserTestFiles();
        string firstPath = files.Add("first.tif", CreatePlainTiff(40, 20, 200, 30, 30));
        string secondPath = files.Add("second.png", CreateSolidPng(80, 60, SKColors.Green));

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var codec = new BlockingFirstPageCodec(new FtifCodec(Limits), () =>
        {
            entered.TrySetResult();
            release.Task.GetAwaiter().GetResult();
        });

        var window = new BrowserWindow();
        try
        {
            var clipboard = Assert.IsType<IClipboard>(window.Clipboard, exactMatch: false);
            var service = new BrowserImageCopyService(Limits, codec);

            var firstTask = service.CopyAsync(firstPath, () => clipboard, () => true, Ct);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
            Assert.True(service.IsBusy);

            var secondOutcome = await service.CopyAsync(secondPath, () => clipboard, () => true, Ct);
            Assert.IsType<BrowserImageCopyOutcome.Busy>(secondOutcome);

            release.SetResult();
            var firstOutcome = await firstTask;
            Assert.IsType<BrowserImageCopyOutcome.Succeeded>(firstOutcome);
            Assert.False(service.IsBusy);

            using var copied = await clipboard.TryGetBitmapAsync();
            Assert.NotNull(copied);
            using var decoded = DecodeBitmap(copied);
            Assert.Equal(40, decoded.Width);
            Assert.Equal(20, decoded.Height);
            Assert.Equal(new SKColor(200, 30, 30, 255), decoded.GetPixel(0, 0));

            var retryOutcome = await service.CopyAsync(secondPath, () => clipboard, () => true, Ct);
            Assert.IsType<BrowserImageCopyOutcome.Succeeded>(retryOutcome);
        }
        finally
        {
            release.TrySetResult();
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task RejectsCopyWhenFileChangesDuringPrepare()
    {
        using var files = new BrowserTestFiles();
        string path = files.Add("changing.png", CreateSolidPng(32, 32, SKColors.Blue));
        byte[] replacement = CreateSolidPng(64, 64, SKColors.Yellow);
        int reads = 0;

        var window = new BrowserWindow();
        try
        {
            var clipboard = Assert.IsType<IClipboard>(window.Clipboard, exactMatch: false);
            await clipboard.ClearAsync();
            var service = new BrowserImageCopyService(Limits, new FtifCodec(Limits), _ =>
            {
                int count = Interlocked.Increment(ref reads);
                if (count == 2)
                {
                    File.WriteAllBytes(path, replacement);
                    return new FileObjectId(1, 2, 3);
                }

                return new FileObjectId(1, 1, 1);
            });

            var outcome = await service.CopyAsync(path, () => clipboard, () => true, Ct);

            var failed = Assert.IsType<BrowserImageCopyOutcome.Failed>(outcome);
            Assert.Equal(Strings.Browser_FileChangedRetry, failed.UserMessage);
            Assert.Null(await clipboard.TryGetBitmapAsync());
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task RejectsCopyWhenFileReplacedDuringGetClipboard()
    {
        using var files = new BrowserTestFiles();
        string path = files.Add("original.png", CreateSolidPng(32, 32, SKColors.Blue));
        string replacementPath = files.Add("replacement.tmp", CreateSolidPng(64, 64, SKColors.Yellow));
        var window = new BrowserWindow();
        try
        {
            var clipboard = Assert.IsType<IClipboard>(window.Clipboard, exactMatch: false);
            await clipboard.ClearAsync();
            var service = new BrowserImageCopyService(Limits, new FtifCodec(Limits));

            var outcome = await service.CopyAsync(
                path,
                () =>
                {
                    File.Move(replacementPath, path, overwrite: true);
                    return clipboard;
                },
                () => true,
                Ct);

            var failed = Assert.IsType<BrowserImageCopyOutcome.Failed>(outcome);
            Assert.Equal(Strings.Browser_FileChangedRetry, failed.UserMessage);
            Assert.Null(await clipboard.TryGetBitmapAsync());
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task RejectsCopyOfFtifWithInvalidManifestAndDecodableParent()
    {
        using var files = new BrowserTestFiles();
        byte[] healthy = ProjectRecoveryTests.CreateProject(Ct, width: 512);
        byte[] damaged = (byte[])healthy.Clone();
        int manifestOffset = (int)BinaryPrimitives.ReadUInt32LittleEndian(ProjectRecoveryTests.FindFieldValue(damaged, 65003));
        damaged[manifestOffset] = (byte)'!';
        string path = files.Add("invalid-manifest.ftif", damaged);

        // 确认父 IFD 仍可被宽松模式解码，验证复制路径没有退回跳过清单校验。
        using (var probe = File.OpenRead(path))
        {
            var recovered = FtifReader.ReadComposite(probe, new FtifReadOptions(Limits), out _, Ct);
            Assert.Equal(512, recovered.Width);
            Assert.Equal(16, recovered.Height);
        }

        var window = new BrowserWindow();
        try
        {
            var clipboard = Assert.IsType<IClipboard>(window.Clipboard, exactMatch: false);
            await clipboard.ClearAsync();
            var service = new BrowserImageCopyService(Limits, new FtifCodec(Limits));

            var outcome = await service.CopyAsync(path, () => clipboard, () => true, Ct);

            var failed = Assert.IsType<BrowserImageCopyOutcome.Failed>(outcome);
            Assert.Equal(Strings.Browser_ExportCompositeUnreadable, failed.UserMessage);
            Assert.Null(await clipboard.TryGetBitmapAsync());
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task RejectsCopyExceedingPeakWorkingMemory()
    {
        using var files = new BrowserTestFiles();
        string path = files.Add("too-large.png", CreateSolidPng(64, 64, SKColors.Purple));
        var window = new BrowserWindow();
        try
        {
            var clipboard = Assert.IsType<IClipboard>(window.Clipboard, exactMatch: false);
            await clipboard.ClearAsync();
            var service = new BrowserImageCopyService(Limits, new FtifCodec(Limits), maxPeakWorkingBytes: 1024);

            var outcome = await service.CopyAsync(path, () => clipboard, () => true, Ct);

            var failed = Assert.IsType<BrowserImageCopyOutcome.Failed>(outcome);
            Assert.Equal(Strings.Browser_CopyImageTooLarge, failed.UserMessage);
            Assert.Null(await clipboard.TryGetBitmapAsync());
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task ValidatesPeakWorkingMemoryWithEncodedAndDecodedOverhead()
    {
        const int width = 64;
        const int height = 64;
        const long pixels = width * height;
        Assert.Equal(16L, BrowserImageCopyService.EstimatedPeakBytesPerPixel);

        long exactBudget = pixels * BrowserImageCopyService.EstimatedPeakBytesPerPixel;
        BrowserImageCopyService.ValidatePixelLimits(width, height, Limits, exactBudget);
        var exactMinusOne = Assert.ThrowsAny<IOException>(() =>
            BrowserImageCopyService.ValidatePixelLimits(width, height, Limits, exactBudget - 1));
        Assert.Equal(Strings.Browser_CopyImageTooLarge, exactMinusOne.Message);
        var twelveBytesPerPixel = Assert.ThrowsAny<IOException>(() =>
            BrowserImageCopyService.ValidatePixelLimits(width, height, Limits, pixels * 12L));
        Assert.Equal(Strings.Browser_CopyImageTooLarge, twelveBytesPerPixel.Message);

        using var files = new BrowserTestFiles();
        string path = files.Add("budget-edge.png", CreateSolidPng(width, height, SKColors.Purple));
        var window = new BrowserWindow();
        try
        {
            var clipboard = Assert.IsType<IClipboard>(window.Clipboard, exactMatch: false);
            await clipboard.ClearAsync();
            var service = new BrowserImageCopyService(
                Limits,
                new FtifCodec(Limits),
                maxPeakWorkingBytes: pixels * 12L);

            var outcome = await service.CopyAsync(path, () => clipboard, () => true, Ct);

            var failed = Assert.IsType<BrowserImageCopyOutcome.Failed>(outcome);
            Assert.Equal(Strings.Browser_CopyImageTooLarge, failed.UserMessage);
            Assert.Null(await clipboard.TryGetBitmapAsync());
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task ReleasesEncodedPngBeforeSetDataAndAbortsWhenBeforeSetDataThrows()
    {
        using var encoded = SKData.CreateCopy(CreateSolidPng(16, 16, SKColors.Cyan));
        var steps = new List<string>();
        var window = new BrowserWindow();
        try
        {
            var clipboard = Assert.IsType<IClipboard>(window.Clipboard, exactMatch: false);
            await clipboard.ClearAsync();

            var ex = await Assert.ThrowsAsync<IOException>(() =>
                ImageClipboardWriter.CopyPngAsync(
                    clipboard,
                    encoded,
                    beforeSetData: () =>
                    {
                        steps.Add("beforeSetData");
                        throw new IOException(Strings.Browser_FileChangedRetry);
                    },
                    releaseEncodedPng: () => steps.Add("releaseEncodedPng"),
                    ct: Ct));

            Assert.Equal(Strings.Browser_FileChangedRetry, ex.Message);
            Assert.Equal(["releaseEncodedPng", "beforeSetData"], steps);
            Assert.Null(await clipboard.TryGetBitmapAsync());
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task ReportsClipboardBusyWithoutErrorLog()
    {
        using var files = new BrowserTestFiles();
        string path = files.Add("busy.png", CreateSolidPng(16, 16, SKColors.Orange));
        var events = new ConcurrentQueue<EditorDiagnosticEvent>();
        using var diagnostics = DiagnosticsSinkScope.Install(events.Enqueue);

        var window = new BrowserWindow();
        try
        {
            var clipboard = Assert.IsType<IClipboard>(window.Clipboard, exactMatch: false);
            var service = new BrowserImageCopyService(
                Limits,
                new FtifCodec(Limits),
                writePng: (_, _, _) => Task.FromException(new FakeClipboardBusyException()));

            var outcome = await service.CopyAsync(path, () => clipboard, () => true, Ct);

            var failed = Assert.IsType<BrowserImageCopyOutcome.Failed>(outcome);
            Assert.Equal(Strings.Transfer_ClipboardBusy, failed.UserMessage);
            Assert.DoesNotContain(events, e => e.Level == EditorDiagnosticLevel.Error);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task ContextMenuCopyImageUsesToastOnSuccessAndStatusOnFailure()
    {
        using var files = new BrowserTestFiles();
        string validPath = files.Add("ok.png", CreateSolidPng(24, 24, SKColors.Teal));
        string brokenFtif = files.Add("bad.ftif", [1, 2, 3, 4]);
        var window = new BrowserWindow();
        try
        {
            var validMenu = BrowserEntryMenu.Create(window, validPath).Menu;
            var ftifMenu = BrowserEntryMenu.Create(window, brokenFtif).Menu;

            var validItem = Assert.Single(validMenu.Items.OfType<MenuItem>(), i => i.Name == "CopyImageMenuItem");
            var ftifItem = Assert.Single(ftifMenu.Items.OfType<MenuItem>(), i => i.Name == "CopyImageMenuItem");
            Assert.Equal(Strings.Browser_CopyImage, validItem.Header);
            Assert.Null(validItem.InputGesture);
            Assert.Equal(Strings.Browser_CopyImage, ftifItem.Header);
            Assert.Null(ftifItem.InputGesture);

            await window.CopyImageAsync(validPath);
            Dispatcher.UIThread.RunJobs();
            Assert.NotNull(window.Toast.Current);
            Assert.Equal(Strings.Browser_CopyImageSucceeded, window.Toast.Current!.Content.Title);
            Assert.Equal("ok.png", window.Toast.Current.Content.Text);
            Assert.Equal(0, window.InteractionGuardCountForTest);

            await window.CopyImageAsync(brokenFtif);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(Strings.Browser_ExportCompositeUnreadable, window.FindControl<TextBlock>("StatusText")!.Text);
            Assert.Equal(0, window.InteractionGuardCountForTest);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task CancelsWithoutWritingWhenWindowIsNoLongerAlive()
    {
        using var files = new BrowserTestFiles();
        string path = files.Add("alive.png", CreateSolidPng(20, 20, SKColors.Coral));
        bool alive = true;
        var window = new BrowserWindow();
        try
        {
            var clipboard = Assert.IsType<IClipboard>(window.Clipboard, exactMatch: false);
            await clipboard.ClearAsync();
            var service = new BrowserImageCopyService(Limits, new FtifCodec(Limits), _ =>
            {
                alive = false;
                return new FileObjectId(1, 1, 1);
            });

            var outcome = await service.CopyAsync(path, () => clipboard, () => alive, Ct);

            Assert.IsType<BrowserImageCopyOutcome.Cancelled>(outcome);
            Assert.Null(await clipboard.TryGetBitmapAsync());
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task CopiesAlphaPreservedForTransparentPng()
    {
        using var files = new BrowserTestFiles();
        string path = files.Add("alpha.png", CreateSolidPng(32, 32, new SKColor(20, 140, 220, 128)));
        var window = new BrowserWindow();
        try
        {
            var clipboard = Assert.IsType<IClipboard>(window.Clipboard, exactMatch: false);
            var service = new BrowserImageCopyService(Limits, new FtifCodec(Limits));

            var outcome = await service.CopyAsync(path, () => clipboard, () => true, Ct);

            Assert.IsType<BrowserImageCopyOutcome.Succeeded>(outcome);
            using var copied = await clipboard.TryGetBitmapAsync();
            Assert.NotNull(copied);
            using var decoded = DecodeBitmap(copied);
            Assert.Equal((byte)128, decoded.GetPixel(10, 10).Alpha);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData("photo.tif", ".tif")]
    [InlineData("photo.ftif", ".ftif")]
    public async Task DisguisedExtensionFailsWithRenameHintWithoutTouchingTheFile(string fileName, string claimedExtension)
    {
        using var files = new BrowserTestFiles();
        byte[] png = CreateSolidPng(32, 32, SKColors.Blue);
        string path = files.Add(fileName, png);
        string renamed = Path.Combine(files.Directory, "photo.png");
        var window = new BrowserWindow();
        try
        {
            var clipboard = Assert.IsType<IClipboard>(window.Clipboard, exactMatch: false);
            var service = new BrowserImageCopyService(Limits, new FtifCodec(Limits));

            // 复制图片没有对话框可以征询更名：给出与打开链路一致的原因，文件保持原样。
            var outcome = await service.CopyAsync(path, () => clipboard, () => true, Ct);

            var failed = Assert.IsType<BrowserImageCopyOutcome.Failed>(outcome);
            Assert.Equal(ImportMessageFormats.Format(ImportMessageFormats.ExtensionMismatch, fileName, "PNG", claimedExtension, "photo.png"), failed.UserMessage);
            Assert.Null(await clipboard.TryGetBitmapAsync());
            Assert.Equal(png, await File.ReadAllBytesAsync(path, Ct));
            Assert.False(File.Exists(renamed));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData("huge.ftif", "png")]
    [InlineData("huge.png", "tiff")]
    public async Task DisguisedOversizedImageHitsMemoryLimitBeforeFullDecode(string fileName, string actualFormat)
    {
        using var files = new BrowserTestFiles();
        byte[] content = actualFormat == "png"
            ? CreateSolidPng(128, 128, SKColors.Red)
            : CreatePlainTiff(128, 128, 255, 0, 0);
        string path = files.Add(fileName, content);
        var window = new BrowserWindow();
        bool plainDecoded = false;
        try
        {
            var clipboard = Assert.IsType<IClipboard>(window.Clipboard, exactMatch: false);
            var codec = new BlockingFirstPageCodec(new FtifCodec(Limits), () => plainDecoded = true);
            // 128×128 像素超过 1024 像素的预算上限：必须在完整解码像素前拒绝。
            var service = new BrowserImageCopyService(Limits, codec, maxPeakWorkingBytes: 1024 * 16);

            var outcome = await service.CopyAsync(path, () => clipboard, () => true, Ct);

            var failed = Assert.IsType<BrowserImageCopyOutcome.Failed>(outcome);
            Assert.Equal(Strings.Browser_CopyImageTooLarge, failed.UserMessage);
            Assert.False(plainDecoded);
        }
        finally
        {
            window.Close();
        }
    }

    private static byte[] CreateSolidPng(int width, int height, SKColor color)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        bitmap.Erase(color);
        using var image = SKImage.FromBitmap(bitmap);
        using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
        return encoded.ToArray();
    }

    private static byte[] CreatePlainTiff(int width, int height, byte r, byte g, byte b)
    {
        var pixels = new PixelBuffer(
            width,
            height,
            PixelLayout.Rgb24,
            Enumerable.Repeat(new[] { r, g, b }, width * height).SelectMany(p => p).ToArray());
        using var buffer = new MemoryStream();
        TiffEncoder.Write(buffer, pixels, new Dpi(96, 96), new FtifWriteOptions(Limits), Ct);
        return buffer.ToArray();
    }

    private static SKBitmap DecodeBitmap(Bitmap bitmap)
    {
        using var stream = new MemoryStream();
        bitmap.Save(stream, PngBitmapEncoderOptions.Default);
        stream.Position = 0;
        return SKBitmap.Decode(stream) ?? throw new InvalidDataException("无法解码剪贴板位图。");
    }

    private sealed class BlockingFirstPageCodec(IFtifCodec inner, Action onReadFirstPage) : IFtifCodec
    {
        public TiffKind Probe(Stream input) => inner.Probe(input);
        public FtifReadResult Read(Stream input, CancellationToken ct) => inner.Read(input, ct);
        public ReadOnlyMemory<byte> TryReadTrace(Stream input, CancellationToken ct) => inner.TryReadTrace(input, ct);
        public PixelBuffer ReadComposite(Stream input, CancellationToken ct) => inner.ReadComposite(input, ct);
        public PixelBuffer? TryReadThumbnail(Stream input, CancellationToken ct) => inner.TryReadThumbnail(input, ct);

        public PixelBuffer ReadFirstPage(Stream input, out Dpi dpi, CancellationToken ct)
        {
            onReadFirstPage();
            return inner.ReadFirstPage(input, out dpi, ct);
        }

        public Manifest Write(Stream output, FtifDocument document, CancellationToken ct) => inner.Write(output, document, ct);
        public Manifest ExpectedManifest(FtifDocument document, CancellationToken ct) => inner.ExpectedManifest(document, ct);
        public Manifest Verify(Stream input, CancellationToken ct) => inner.Verify(input, ct);
        public void WriteFlat(Stream output, PixelBuffer composite, Dpi dpi, CancellationToken ct) =>
            inner.WriteFlat(output, composite, dpi, ct);
    }

    private sealed class FakeClipboardBusyException() : ExternalException("clipboard-busy", unchecked((int)0x800401D0));
}
