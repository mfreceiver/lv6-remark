using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using SkiaSharp;
using Xunit;
using Xunit.Sdk;

namespace Lv6.Remark.Tests.Infrastructure;

/// <summary>用实际 Avalonia 像素验证 I4 断言能检出各类回归。</summary>
[Collection(UiTestCollection.Name)]
public sealed class CaptureFixtureTests
{
    [AvaloniaFact]
    public void CaptureFixture_DetectsDecorationChangedContentOmissionAndRevisionMismatch()
    {
        const int width = 64;
        const int height = 48;
        var content = new CaptureContent { Width = width, Height = height };
        var window = new Window { Content = content, Width = width, Height = height };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var size = new Size(width, height);
            content.Measure(size);
            content.Arrange(new Rect(size));

            using var target = new RenderTargetBitmap(new PixelSize(width, height), new Vector(96, 96));
            target.Render(content);
            using var png = new MemoryStream();
            target.Save(png, PngBitmapEncoderOptions.Default);
            png.Position = 0;
            using var rendered = SKBitmap.Decode(png);
            Assert.NotNull(rendered);
            Assert.Equal(SKColors.Transparent.Alpha, rendered.GetPixel(0, 0).Alpha);

            using var source = new SKBitmap(width, height);
            source.Erase(new SKColor(0, 0, 0, 0));
            var samples = new Dictionary<PixelPoint, SKColor>
            {
                [new PixelPoint(24, 20)] = SKColors.Red,
                [new PixelPoint(9, 9)] = SKColors.Blue,
                [new PixelPoint(16, 16)] = new SKColor(0, 0, 0, 0)
            };
            CaptureAssertions.Matches(source, rendered, 42, 42, 42, 42, samples);

            using var decorated = rendered.Copy();
            decorated.SetPixel(0, 0, SKColors.White);
            Assert.ThrowsAny<XunitException>(() => CaptureAssertions.Matches(source, decorated, 42, 42, 42, 42, samples));

            using var changed = rendered.Copy();
            changed.SetPixel(24, 20, SKColors.Green);
            Assert.ThrowsAny<XunitException>(() => CaptureAssertions.Matches(source, changed, 42, 42, 42, 42, samples));
            Assert.ThrowsAny<XunitException>(() => CaptureAssertions.Matches(source, source, 42, 42, 42, 42, samples));
            Assert.ThrowsAny<XunitException>(() => CaptureAssertions.Matches(source, rendered, 42, 42, 43, 42, samples));
        }
        finally
        {
            window.Close();
        }
    }

    private sealed class CaptureContent : Control
    {
        public override void Render(DrawingContext context)
        {
            context.FillRectangle(Brushes.Blue, new Rect(8, 8, 4, 4));
            context.FillRectangle(Brushes.Red, new Rect(20, 16, 16, 10));
        }
    }
}
