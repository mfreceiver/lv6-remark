using System.Globalization;
using Avalonia.Controls;
using Avalonia.Media;
using Lv6.Remark.Hosting;
using Lv6.Remark.Presentation.Rendering;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Presentation.Theming;
using Lv6.Remark.Presentation.ViewModels;
using Lv6.Remark.Core.Annotations;
using Lv6.Remark.Localization;

namespace Lv6.Remark.Presentation.Views;

public partial class EditorView
{
    private static readonly System.Text.CompositeFormat OutputHiddenEffectsMessageTextFormat = System.Text.CompositeFormat.Parse(Strings.Output_HiddenEffectsMessage);
    private async Task OnPreviewCompositeRequested()
    {
        if (TopLevel.GetTopLevel(this) is not Window owner)
            return;

        try
        {
            Lv6.Remark.Tiff.PixelBuffer? pixels;
            if (_captureForCopy is { } capture)
            {
                pixels = await capture(CancellationToken.None);
            }
            else
            {
                if (!await TryCommitActiveEditAsync(CancellationToken.None) || _editorCore.SourceImage is not { } source)
                    return;
                var sourcePixels = PixelBridge.FromBitmap(source);
                pixels = CaptureDocumentComposite(sourcePixels, _editorCore.Annotations, CancellationToken.None);
            }
            if (pixels is null)
                return;

            using var captured = PixelBridge.ToStraightBitmap(pixels, CancellationToken.None);
            using var bitmap = BitmapConversionHelpers.ToAvaloniBitmap(captured);
            double scale = owner.RenderScaling > 0 ? owner.RenderScaling : 1;
            var image = new Image
            {
                Source = bitmap,
                Width = captured.Width / scale,
                Height = captured.Height / scale,
                Stretch = Stretch.Fill,
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top
            };
            var preview = new Window
            {
                Title = Strings.Output_PreviewComposite + " (100%)",
                Width = 900,
                Height = 700,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Content = new ScrollViewer
                {
                    HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
                    VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
                    Content = image
                }
            };
            preview.ScalingChanged += (_, _) =>
            {
                image.Width = captured.Width / preview.RenderScaling;
                image.Height = captured.Height / preview.RenderScaling;
            };
            preview.KeyDown += (_, e) =>
            {
                if (e.Key == Avalonia.Input.Key.Escape) preview.Close();
            };
            await preview.ShowDialog(owner);
        }
        catch (Exception ex)
        {
            EditorServices.ReportWarning(nameof(EditorView), Strings.Output_PreviewFailed, ex);
            if (DataContext is MainViewModel model)
                model.ShowNotification(ex is ActiveEditException ? ex.Message : Strings.Output_PreviewFailed, EditorIcons.Error);
        }
    }

    internal static int CountHiddenEffects(IEnumerable<Annotation> annotations) =>
        annotations.Count(annotation => annotation is BaseEffectAnnotation { IsVisible: false });

    internal async Task<bool> ConfirmHiddenEffectsForOutputAsync()
    {
        int count = CountHiddenEffects(_editorCore.Annotations);
        if (count == 0)
            return true;

        if (TopLevel.GetTopLevel(this) is not Window owner)
            return false;

        long revision = _editorCore.Revision;
        var source = _editorCore.CurrentSource;
        bool proceed = await SaveChoiceDialog<bool>.ShowAsync(owner, Strings.Output_HiddenEffectsTitle,
            string.Format(CultureInfo.CurrentCulture, OutputHiddenEffectsMessageTextFormat, count),
            [(Strings.Output_ReturnToCheck, false), (Strings.Output_ContinueOutput, true)], false,
            CancellationToken.None, DialogTone.Warning);
        return proceed && revision == _editorCore.Revision && ReferenceEquals(source, _editorCore.CurrentSource);
    }
}
