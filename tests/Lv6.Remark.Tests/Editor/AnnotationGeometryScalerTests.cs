using Lv6.Remark.Core.Annotations;
using Lv6.Remark.Core.Persistence;
using SkiaSharp;
using Xunit;

namespace Lv6.Remark.Tests.Editor;

/// <summary>Verifies pure geometry scaling across all 13 concrete <see cref="Annotation"/> subclasses.</summary>
public sealed class AnnotationGeometryScalerTests
{
    public static TheoryData<double> Scales => [0.25, 0.5, 1.0, 1.5, 2.0, 2.0 / 3.0];

    [Fact]
    public void ConcreteAnnotationSubclassesMatchExplicitSet()
    {
        var concrete = typeof(Annotation).Assembly.GetTypes()
            .Where(t => !t.IsAbstract && typeof(Annotation).IsAssignableFrom(t))
            .Select(t => t.Name)
            .Order(StringComparer.Ordinal)
            .ToArray();

        string[] expected =
        [
            nameof(ArrowAnnotation),
            nameof(AverageAnnotation),
            nameof(BlurAnnotation),
            nameof(EllipseAnnotation),
            nameof(FreehandAnnotation),
            nameof(HighlightAnnotation),
            nameof(LineAnnotation),
            nameof(MagnifyAnnotation),
            nameof(NumberAnnotation),
            nameof(PixelateAnnotation),
            nameof(RectangleAnnotation),
            nameof(SpeechBalloonAnnotation),
            nameof(TextAnnotation)
        ];

        Assert.Equal(expected, concrete);
    }

    [Theory]
    [MemberData(nameof(Scales))]
    public void ScaleGeometry_AllShapesAndStyles_ScalesCoordinatesOnly(double scale)
    {
        var rect = new RectangleAnnotation
        {
            StartPoint = new SKPoint(100, 200),
            EndPoint = new SKPoint(400, 500),
            StrokeWidth = 6,
            CornerRadius = 10,
            RotationAngle = 25,
            ShadowEnabled = true,
            ShadowBlurRadius = 7,
            ShadowOffsetX = 3,
            ShadowOffsetY = 4,
            ShadowOpacity = 0.6,
            IsSelected = true,
            ZIndex = 9
        };
        var scaledRect = Assert.IsType<RectangleAnnotation>(AnnotationGeometryScaler.ScaleGeometry(rect, scale));
        AssertPoint(rect.StartPoint, scaledRect.StartPoint, scale);
        AssertPoint(rect.EndPoint, scaledRect.EndPoint, scale);
        Assert.Equal(6, scaledRect.StrokeWidth);
        Assert.Equal(10, scaledRect.CornerRadius);
        Assert.Equal(25, scaledRect.RotationAngle);
        Assert.Equal(3, scaledRect.ShadowOffsetX);
        Assert.Equal(4, scaledRect.ShadowOffsetY);
        Assert.Equal(7, scaledRect.ShadowBlurRadius);
        Assert.Equal(0.6, scaledRect.ShadowOpacity);
        Assert.False(scaledRect.IsSelected);
        Assert.Equal(0, scaledRect.ZIndex);
        Assert.Equal(new SKPoint(100, 200), rect.StartPoint); // original untouched

        var ellipse = new EllipseAnnotation
        {
            StartPoint = new SKPoint(50, 80),
            EndPoint = new SKPoint(250, 180),
            StrokeWidth = 4,
            BorderStyle = BorderStyle.Dash
        };
        var scaledEllipse = Assert.IsType<EllipseAnnotation>(AnnotationGeometryScaler.ScaleGeometry(ellipse, scale));
        AssertPoint(ellipse.StartPoint, scaledEllipse.StartPoint, scale);
        AssertPoint(ellipse.EndPoint, scaledEllipse.EndPoint, scale);
        Assert.Equal(4, scaledEllipse.StrokeWidth);
        Assert.Equal(BorderStyle.Dash, scaledEllipse.BorderStyle);

        var line = new LineAnnotation
        {
            StartPoint = new SKPoint(20, 30),
            EndPoint = new SKPoint(220, 130),
            CurvePoint = new SKPoint(120, 10),
            CurvePointActivated = true,
            StrokeWidth = 5
        };
        var scaledLine = Assert.IsType<LineAnnotation>(AnnotationGeometryScaler.ScaleGeometry(line, scale));
        AssertPoint(line.StartPoint, scaledLine.StartPoint, scale);
        AssertPoint(line.EndPoint, scaledLine.EndPoint, scale);
        AssertPoint(line.CurvePoint, scaledLine.CurvePoint, scale);
        Assert.True(scaledLine.CurvePointActivated);
        Assert.Equal(5, scaledLine.StrokeWidth);

        var arrow = new ArrowAnnotation
        {
            StartPoint = new SKPoint(40, 50),
            EndPoint = new SKPoint(300, 200),
            Style = ArrowStyle.Modern,
            CurvePoint = new SKPoint(150, 40),
            CurvePointActivated = true,
            StrokeWidth = 7
        };
        var scaledArrow = Assert.IsType<ArrowAnnotation>(AnnotationGeometryScaler.ScaleGeometry(arrow, scale));
        AssertPoint(arrow.StartPoint, scaledArrow.StartPoint, scale);
        AssertPoint(arrow.EndPoint, scaledArrow.EndPoint, scale);
        AssertPoint(arrow.CurvePoint, scaledArrow.CurvePoint, scale);
        Assert.True(scaledArrow.CurvePointActivated);
        Assert.Equal(ArrowStyle.Modern, scaledArrow.Style);
        Assert.Equal(7, scaledArrow.StrokeWidth);

        var pen = new FreehandAnnotation
        {
            StartPoint = new SKPoint(10, 10),
            EndPoint = new SKPoint(90, 90),
            Points = [new SKPoint(10, 10), new SKPoint(40, 80), new SKPoint(90, 90)],
            SmoothingTolerance = 3.5f,
            StrokeWidth = 5
        };
        var scaledPen = Assert.IsType<FreehandAnnotation>(AnnotationGeometryScaler.ScaleGeometry(pen, scale));
        Assert.NotSame(pen.Points, scaledPen.Points);
        for (int i = 0; i < pen.Points.Count; i++)
            AssertPoint(pen.Points[i], scaledPen.Points[i], scale);
        Assert.Equal(3.5f, scaledPen.SmoothingTolerance);
        Assert.Equal(5, scaledPen.StrokeWidth);
    }

    [Theory]
    [MemberData(nameof(Scales))]
    public void ScaleGeometry_TextBalloonNumber_KeepsTextStylesAndAvoidsDoubleTailScale(double scale)
    {
        var text = new TextAnnotation
        {
            StartPoint = new SKPoint(100, 100),
            EndPoint = new SKPoint(500, 220),
            Text = "测试文本",
            FontSize = 48,
            BackgroundColor = "#FF112233",
            BackgroundPadding = 12,
            BackgroundBorder = true,
            BackgroundBorderWidth = 3,
            IsBold = true,
            IsItalic = true
        };
        var scaledText = Assert.IsType<TextAnnotation>(AnnotationGeometryScaler.ScaleGeometry(text, scale));
        AssertPoint(text.StartPoint, scaledText.StartPoint, scale);
        AssertPoint(text.EndPoint, scaledText.EndPoint, scale);
        Assert.Equal(48, scaledText.FontSize);
        Assert.Equal("#FF112233", scaledText.BackgroundColor);
        Assert.Equal(12, scaledText.BackgroundPadding);
        Assert.True(scaledText.BackgroundBorder);
        Assert.Equal(3, scaledText.BackgroundBorderWidth);
        Assert.Equal("测试文本", scaledText.Text);

        // Uninitialized balloon tail MUST be resolved on original bounds before scaling.
        var defaultBalloon = new SpeechBalloonAnnotation
        {
            StartPoint = new SKPoint(100, 100),
            EndPoint = new SKPoint(300, 200),
            FontSize = 36,
            CornerRadius = 15,
            TailPointInitialized = false,
            TailPoint = default
        };
        SKPoint originalDefaultTail = defaultBalloon.GetEffectiveTailPoint();
        var scaledBalloon = Assert.IsType<SpeechBalloonAnnotation>(AnnotationGeometryScaler.ScaleGeometry(defaultBalloon, scale));
        AssertPoint(originalDefaultTail, scaledBalloon.TailPoint, scale);
        Assert.True(scaledBalloon.TailPointInitialized);
        Assert.Equal(36, scaledBalloon.FontSize);
        Assert.Equal(15, scaledBalloon.CornerRadius);

        var number = new NumberAnnotation
        {
            StartPoint = new SKPoint(80, 120),
            EndPoint = new SKPoint(120, 160),
            Number = 4,
            FontSize = 30,
            TailPoint = new SKPoint(160, 200),
            TailPointInitialized = true
        };
        var scaledNumber = Assert.IsType<NumberAnnotation>(AnnotationGeometryScaler.ScaleGeometry(number, scale));
        AssertPoint(number.StartPoint, scaledNumber.StartPoint, scale);
        AssertPoint(number.TailPoint, scaledNumber.TailPoint, scale);
        Assert.Equal(30, scaledNumber.FontSize);
        Assert.Equal(4, scaledNumber.Number);
    }

    [Theory]
    [MemberData(nameof(Scales))]
    public void ScaleGeometry_EffectsAndMagnify_ClearsCacheAndScalesSourcePoint(double scale)
    {
        using var bitmap = new SKBitmap(64, 64);
        using var highlight = new HighlightAnnotation { StartPoint = new(10, 10), EndPoint = new(50, 40), Amount = 12 };
        using var blur = new BlurAnnotation { StartPoint = new(10, 10), EndPoint = new(50, 40), Amount = 14 };
        using var pixelate = new PixelateAnnotation { StartPoint = new(10, 10), EndPoint = new(50, 40), Amount = 16 };
        using var average = new AverageAnnotation { StartPoint = new(10, 10), EndPoint = new(50, 40) };
        average.UpdateEffect(bitmap);
        Assert.NotNull(average.EffectBitmap);
        using var scaledAverage = Assert.IsType<AverageAnnotation>(AnnotationGeometryScaler.ScaleGeometry(average, scale));
        Assert.Equal(average.Id, scaledAverage.Id);
        Assert.Null(scaledAverage.EffectBitmap);
        AssertPoint(average.StartPoint, scaledAverage.StartPoint, scale);
        AssertPoint(average.EndPoint, scaledAverage.EndPoint, scale);
        using var magnifyExplicit = new MagnifyAnnotation
        {
            StartPoint = new(600, 300),
            EndPoint = new(1000, 700),
            SourcePoint = new(200, 160),
            Amount = 3
        };
        using var magnifyDefault = new MagnifyAnnotation
        {
            StartPoint = new(100, 200),
            EndPoint = new(300, 400),
            Amount = 2
        };

        highlight.UpdateEffect(bitmap);
        blur.UpdateEffect(bitmap);
        pixelate.UpdateEffect(bitmap);
        Assert.NotNull(blur.EffectBitmap);

        using var sHighlight = Assert.IsType<HighlightAnnotation>(AnnotationGeometryScaler.ScaleGeometry(highlight, scale));
        using var sBlur = Assert.IsType<BlurAnnotation>(AnnotationGeometryScaler.ScaleGeometry(blur, scale));
        using var sPixelate = Assert.IsType<PixelateAnnotation>(AnnotationGeometryScaler.ScaleGeometry(pixelate, scale));
        using var sMagnifyExplicit = Assert.IsType<MagnifyAnnotation>(AnnotationGeometryScaler.ScaleGeometry(magnifyExplicit, scale));
        using var sMagnifyDefault = Assert.IsType<MagnifyAnnotation>(AnnotationGeometryScaler.ScaleGeometry(magnifyDefault, scale));

        Assert.Null(sHighlight.EffectBitmap);
        Assert.Null(sBlur.EffectBitmap);
        Assert.Null(sPixelate.EffectBitmap);
        Assert.Equal(12, sHighlight.Amount);
        Assert.Equal(14, sBlur.Amount);
        Assert.Equal(16, sPixelate.Amount);
        AssertPoint(magnifyExplicit.SourcePoint, sMagnifyExplicit.SourcePoint, scale);
        Assert.Equal(3, sMagnifyExplicit.Amount);
        AssertPoint(new SKPoint(200, 300), sMagnifyDefault.SourcePoint, scale);
        Assert.Equal(2, sMagnifyDefault.Amount);
    }

    [Fact]
    public void ScaleGeometry_NegativeAndOversizedCoordinatesBehaveAsSpecified()
    {
        var negative = new RectangleAnnotation
        {
            StartPoint = new SKPoint(-20, -10),
            EndPoint = new SKPoint(100, 50)
        };
        var scaled = Assert.IsType<RectangleAnnotation>(AnnotationGeometryScaler.ScaleGeometry(negative, 0.5));
        AssertPoint(negative.StartPoint, scaled.StartPoint, 0.5);
        AssertPoint(negative.EndPoint, scaled.EndPoint, 0.5);

        var oversized = new RectangleAnnotation
        {
            StartPoint = new SKPoint(0, 0),
            EndPoint = new SKPoint(80_000_000, 10)
        };
        Assert.Throws<InvalidDataException>(() => AnnotationGeometryScaler.ScaleGeometry(oversized, 2.0));
    }

    [Fact]
    public void ScaleGeometry_RejectsUnknownSubclass()
    {
        var unknown = new UnknownTestAnnotation();
        Assert.Throws<NotSupportedException>(() => AnnotationGeometryScaler.ScaleGeometry(unknown, 1.0));
    }

    private static void AssertPoint(SKPoint original, SKPoint actual, double scale)
    {
        Assert.Equal((float)(original.X * scale), actual.X, precision: 3);
        Assert.Equal((float)(original.Y * scale), actual.Y, precision: 3);
    }

    private sealed class UnknownTestAnnotation : Annotation
    {
        public override AnnotationCategory Category => AnnotationCategory.Shapes;
        public override bool HitTest(SKPoint point, float tolerance = 10) => false;
    }
}
