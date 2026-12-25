using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lv6.Remark.Core.Annotations;
using Lv6.Remark.Hosting;
using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.Rendering;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Presentation.Views;
using Lv6.Remark.Tests.Browser;
using Lv6.Remark.Tests.Persistence;
using Lv6.Remark.Tiff;
using SkiaSharp;
using Xunit;

namespace Lv6.Remark.Tests.Editor;

/// <summary>用实际 FTIF 文件验证浏览回退与编辑只读提示。</summary>
public sealed class ProjectRecoveryTests
{
    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BrowserIdentifiesWhetherItShowsTheBaseOrThumbnail(bool damageThumbnail)
    {
        using var files = new BrowserTestFiles();
        var ct = TestContext.Current.CancellationToken;
        byte[] healthy = CreateProject(ct, width: 512);
        byte[] damaged = (byte[])healthy.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(FindFieldValue(damaged, 273), 1);
        if (damageThumbnail)
        {
            int subIfdOffsets = (int)BinaryPrimitives.ReadUInt32LittleEndian(FindFieldValue(damaged, 330));
            BinaryPrimitives.WriteUInt32LittleEndian(damaged.AsSpan(subIfdOffsets + 4), uint.MaxValue);
        }

        string path = files.Add("成图损坏.ftif", damaged);
        string good = files.Add("完整工程.ftif", healthy);
        var session = new ImageSessionService();
        var window = new BrowserWindow(session, null, files.DriveProvider);
        try
        {
            window.Show();
            Assert.True(await window.OpenFolderAsync(files.Directory, ct));
            var image = Assert.IsType<Image>(window.FindControl<Image>("PreviewImage"));
            var notice = Assert.IsType<TextBlock>(window.FindControl<TextBlock>("PreviewNotice"));
            session.SelectInBrowser(path);
            await WaitForPreviewAsync(image, ct);
            Assert.Equal(256, window.DisplayedPreviewLongestEdge);
            if (damageThumbnail)
            {
                window.FindControl<RadioButton>("PreviewActual")!.RaiseEvent(new RoutedEventArgs(RadioButton.ClickEvent));
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                while (!window.DisplayedPreviewIsFullResolution)
                    await Task.Delay(20, timeout.Token);
            }
            using (var bitmap = BitmapConversionHelpers.ToSKBitmap(Assert.IsAssignableFrom<Bitmap>(image.Source)))
            {
                Assert.Equal(damageThumbnail ? SKColors.Blue : SKColors.Red, bitmap.GetPixel(0, 0));
                Assert.Equal(damageThumbnail ? 512 : 256, bitmap.Width);
            }
            Assert.True(notice.IsEffectivelyVisible);
            Assert.Equal(damageThumbnail ? Strings.BrowserPreview_ShowingBaseImage : Strings.BrowserPreview_ShowingThumbnail,
                notice.Text);

            var importer = new ImageImportDispatcher(new FtifCodec(PersistenceFixture.Limits),
                PersistenceFixture.Serializer, PersistenceFixture.Limits);
            var repair = Assert.IsType<ImportedDocument>(await importer.OpenAsync(new(path, ImportPurpose.Edit), ct));
            Assert.True(repair.NeedsCompositeRebuild);
            Assert.False(repair.FlatReadOnly);
            Assert.IsType<RectangleAnnotation>(Assert.Single(repair.Objects));
            Assert.Equal(damaged, File.ReadAllBytes(path));

            session.SelectInBrowser(good);
            await WaitForPreviewAsync(image, ct);
            Assert.False(notice.IsEffectivelyVisible);
            using var full = BitmapConversionHelpers.ToSKBitmap(Assert.IsAssignableFrom<Bitmap>(image.Source));
            Assert.Equal(SKColors.Red, full.GetPixel(0, 0));

            if (damageThumbnail)
                await SaveRecoveredProjectAsync(repair, importer, ct);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData(0, "只读（容器版本 0，本程序支持版本 1）")]
    [InlineData(3, "只读（容器版本 3 高于本程序支持的 1）")]
    public async Task UnsupportedContainerVersionAppearsInReadOnlyDialogAndEditorStatus(ushort version, string expected)
    {
        using var files = new BrowserTestFiles();
        var ct = TestContext.Current.CancellationToken;
        var data = CreateProject(ct);
        BinaryPrimitives.WriteUInt16LittleEndian(FindFieldValue(data, 65001), version);
        string path = files.Add("未来版本.ftif", data);
        var importer = new ImageImportDispatcher(new FtifCodec(PersistenceFixture.Limits),
            PersistenceFixture.Serializer, PersistenceFixture.Limits);
        var document = Assert.IsType<ImportedDocument>(await importer.OpenAsync(new(path, ImportPurpose.Edit), ct));
        Assert.True(document.FlatReadOnly);
        Assert.Equal(expected, document.Notice);

        var window = new EditorWindow(new ImageEditorOptions());
        try
        {
            NavigationReason? requested = null;
            window.ConfigureNavigation((reason, _) =>
            {
                requested = reason;
                window.ReportNavigationStatus(null);
                return Task.CompletedTask;
            });
            window.Show();
            var confirm = EditorSaveDialogs.ConfirmReadOnlyAsync(window, document, ct);
            Dispatcher.UIThread.RunJobs();
            var dialog = Assert.Single(window.OwnedWindows);
            Assert.Contains(dialog.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == "不支持的版本");
            Assert.Contains(dialog.GetVisualDescendants().OfType<TextBlock>(),
                text => text.Text?.Contains(expected, StringComparison.Ordinal) == true);
            var accept = Assert.Single(dialog.GetVisualDescendants().OfType<Button>(), b => Equals(b.Content, "只读打开"));
            accept.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(await confirm);

            long revision = window.Workspace.InstallDocument(window.Model, document);
            window.SetActiveDocument(new EditorSession(Guid.NewGuid(), path, EntryOrigin.DirectFile,
                true, true, revision, revision, default));
            window.SetDocumentNotice(document.Notice);
            var status = Assert.IsType<TextBlock>(window.FindControl<TextBlock>("NavigationStatus"));
            Assert.True(status.IsEffectivelyVisible);
            Assert.Equal(expected, status.Text);
            Assert.False(window.Model.CanEditDocument);
            window.SetNavigationAvailability(previous: false, next: true);
            window.FocusCanvas();
            window.Workspace.RaiseEvent(new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.Right,
                KeyModifiers = KeyModifiers.Control
            });
            Assert.Equal(NavigationReason.Next, requested);
            Assert.Equal(expected, status.Text);
            window.ReportNavigationStatus("无法打开下一张。");
            Assert.Contains(expected, status.Text);
            Assert.Contains("无法打开下一张。", status.Text);
            window.ResetDocument();
            Assert.Null(status.Text);
        }
        finally
        {
            window.CloseAfterApproval();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PreviewCannotOfferRepairForAnUnreadableTrace(bool unknownType)
    {
        using var files = new BrowserTestFiles();
        var ct = TestContext.Current.CancellationToken;
        var data = CreateProject(ct, changeTrace: trace => unknownType
            ? trace.Replace("\"Rectangle\"", "\"FutureAnnotation\"", StringComparison.Ordinal)
            : trace[..^1]);
        BinaryPrimitives.WriteUInt32LittleEndian(FindFieldValue(data, 273), 1);
        int subIfdOffsets = (int)BinaryPrimitives.ReadUInt32LittleEndian(FindFieldValue(data, 330));
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(subIfdOffsets + 4), uint.MaxValue);
        string path = files.Add("无法重建.ftif", data);
        var limits = PersistenceFixture.Limits;
        var importer = new ImageImportDispatcher(new FtifCodec(limits), PersistenceFixture.Serializer, limits);

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => importer.OpenAsync(new(path, ImportPurpose.Preview), ct));

        Assert.Equal(Strings.BrowserPreview_CompositeAndTraceUnreadable, error.Message);
        Assert.IsAssignableFrom<JsonException>(error.InnerException);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PreviewPreservesIoErrorsFromEitherRead(bool composite)
    {
        using var files = new BrowserTestFiles();
        var ct = TestContext.Current.CancellationToken;
        string path = files.Add("读取失败.ftif", CreateProject(ct));
        var codec = new RecoveryCodec(composite);
        var importer = new ImageImportDispatcher(codec, PersistenceFixture.Serializer, PersistenceFixture.Limits);

        var error = await Assert.ThrowsAsync<FtifException>(() => importer.OpenAsync(new(path, ImportPurpose.Preview), ct));

        Assert.Same(codec.IoError, error);
    }

    [Fact]
    public async Task UnsupportedVersionWithoutNumberUsesGeneralNotice()
    {
        using var files = new BrowserTestFiles();
        var ct = TestContext.Current.CancellationToken;
        string path = files.Add("未知版本.ftif", CreateProject(ct));
        var codec = new RecoveryCodec(false) { VersionUnknown = true };
        var importer = new ImageImportDispatcher(codec, PersistenceFixture.Serializer, PersistenceFixture.Limits);

        var document = Assert.IsType<ImportedDocument>(await importer.OpenAsync(new(path, ImportPurpose.Edit), ct));

        Assert.True(document.FlatReadOnly);
        Assert.Equal(Strings.EditorWindow_ReadOnlyUnsupportedVersion, document.Notice);
    }

    private static async Task SaveRecoveredProjectAsync(ImportedDocument repair, IImageImportDispatcher importer,
        CancellationToken ct)
    {
        var window = new EditorWindow(new ImageEditorOptions());
        try
        {
            window.Show();
            long revision = window.Workspace.InstallDocument(window.Model, repair);
            var active = new SaveSession(Guid.NewGuid(), repair.Path, true, false, revision, revision - 1, repair.OpeningStamp);
            var host = new TestHost(active);
            var limits = PersistenceFixture.Limits;
            var serializer = PersistenceFixture.Serializer;
            var capture = window.Workspace.CreateDocumentCapture(host, () => repair, _ => Task.FromResult(true),
                serializer, limits, "1.0.0");
            var save = new SaveService(new DocumentOperationGate(), host, new TestDialogs(), capture,
                new FtifCodec(limits), serializer, limits, "1.0.0");
            var outcome = Assert.IsType<SaveOutcome.Committed>(await save.SaveAsync(new(active.Id, SaveIntent.Save), ct));
            Assert.Equal(repair.Path, outcome.FtifPath);
            var reopened = Assert.IsType<ImportedDocument>(await importer.OpenAsync(new(repair.Path, ImportPurpose.Edit), ct));
            Assert.False(reopened.NeedsCompositeRebuild);
            Assert.Equal(repair.BaseOrFlat.ComputeSha256(), reopened.BaseOrFlat.ComputeSha256());
            Assert.Equal(Assert.Single(repair.Objects).Id, Assert.Single(reopened.Objects).Id);
        }
        finally
        {
            window.CloseAfterApproval();
        }
    }

    internal static byte[] CreateProject(CancellationToken ct, int width = 16, Func<string, string>? changeTrace = null)
    {
        const int height = 16;
        var source = new PixelBuffer(width, height, PixelLayout.Rgb24,
            Enumerable.Repeat(new byte[] { 0, 0, 255 }, width * height).SelectMany(pixel => pixel).ToArray());
        var composite = new PixelBuffer(width, height, PixelLayout.Rgb24,
            Enumerable.Repeat(new byte[] { 255, 0, 0 }, width * height).SelectMany(pixel => pixel).ToArray());
        byte[] trace = PersistenceFixture.Trace(width, height, [new RectangleAnnotation()]);
        if (changeTrace is not null)
            trace = Encoding.UTF8.GetBytes(changeTrace(Encoding.UTF8.GetString(trace)));
        using var stream = new MemoryStream();
        FtifWriter.Write(stream, new FtifDocument(composite, source, PixelBridge.Resize(composite, 256, ct),
            trace, PersistenceFixture.DefaultDpi, "1.0.0"),
            new FtifWriteOptions(PersistenceFixture.Limits), ct);
        return stream.ToArray();
    }

    internal static Span<byte> FindFieldValue(byte[] bytes, ushort tag)
    {
        int ifd = (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4));
        int count = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(ifd));
        for (int i = 0; i < count; i++)
        {
            var entry = bytes.AsSpan(ifd + 2 + i * 12, 12);
            if (BinaryPrimitives.ReadUInt16LittleEndian(entry) == tag)
                return entry[8..];
        }
        throw new InvalidDataException($"标签 {tag} 缺失。");
    }

    private static async Task WaitForPreviewAsync(Image image, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        while (image.Source is null)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(20, timeout.Token);
        }
    }

    private sealed class RecoveryCodec(bool failComposite) : IFtifCodec
    {
        internal FtifException IoError { get; } = new(FtifError.IoFailure, "读取失败。");
        internal bool VersionUnknown { get; init; }

        public TiffKind Probe(Stream input) => TiffKind.Lv6;
        public FtifReadResult Read(Stream input, CancellationToken ct) => VersionUnknown
            ? new FtifReadResult(FtifState.FlatReadOnly, null, PersistenceFixture.Pixels, null, default, null,
                PersistenceFixture.DefaultDpi, null, [FtifError.UnsupportedVersion])
            : throw IoError;
        public PixelBuffer ReadComposite(Stream input, CancellationToken ct) => throw (failComposite
            ? IoError : new FtifException(FtifError.InvalidDirectory, "成图损坏。"));
        public PixelBuffer? TryReadThumbnail(Stream input, CancellationToken ct) => null;
        public PixelBuffer ReadFirstPage(Stream input, out Dpi dpi, CancellationToken ct) => throw new NotSupportedException();
        public Manifest Write(Stream output, FtifDocument document, CancellationToken ct) => throw new NotSupportedException();
        public Manifest ExpectedManifest(FtifDocument document, CancellationToken ct) => throw new NotSupportedException();
        public Manifest Verify(Stream input, CancellationToken ct) => throw new NotSupportedException();
        public void WriteFlat(Stream output, PixelBuffer composite, Dpi dpi, CancellationToken ct) => throw new NotSupportedException();
    }
}
