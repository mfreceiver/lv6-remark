using Lv6.Remark.Core.Annotations;
using Lv6.Remark.Core.Persistence;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Presentation.Views;
using Lv6.Remark.Tests.Persistence;
using Lv6.Remark.Tiff;
using SkiaSharp;

namespace Lv6.Remark.Tests.Integration;

internal static class ReproProjectBuilder
{
    internal static void Write(string path, CancellationToken ct)
    {
        const int width = 878, height = 656;
        var source = CreateCheckerboard(width, height);
        var view = new EditorView();
        try
        {
            var core = view.EditorCore;
            core.LoadImage(PixelBridge.ToBitmap(source, ct));
            view.RestoreAnnotations(CreateAnnotations());
            var composite = view.CaptureDocumentComposite(source, core.Annotations, ct);
            var thumbnail = PixelBridge.OnWhite(PixelBridge.Resize(composite, 256, ct), ct);

            const string appVersion = "0.3.0";
            var time = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
            var header = new TraceHeader(TraceSerializer.CurrentVersion, $"lv6-remark {appVersion}", time, time,
                new TraceSource("checkerboard.png", "RGB24"), new TraceCanvas(width, height));
            byte[] trace = PersistenceFixture.Serializer.Serialize(new AnnotationTrace(header, core.Annotations),
                PersistenceFixture.Limits);

            using var output = File.Create(path);
            FtifWriter.Write(output, new FtifDocument(composite, source, thumbnail, trace,
                PersistenceFixture.DefaultDpi, appVersion), new FtifWriteOptions(PersistenceFixture.Limits), ct);
        }
        finally
        {
            view.DisposeWorkspace();
        }
    }

    private static PixelBuffer CreateCheckerboard(int width, int height)
    {
        const int squareSize = 24;
        var pixels = new byte[width * height * 3];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int offset = (y * width + x) * 3;
                byte shade = (x / squareSize + y / squareSize) % 2 == 0 ? (byte)240 : (byte)192;
                pixels[offset] = pixels[offset + 1] = pixels[offset + 2] = shade;
            }
        }
        return new PixelBuffer(width, height, PixelLayout.Rgb24, pixels);
    }

    // 按 v0.3.0 故障报告的标注几何和叠放顺序构造，非空气泡使用合成文字。
    private static Annotation[] CreateAnnotations() =>
    [
        new EllipseAnnotation { StartPoint = new(164, 100), EndPoint = new(398, 260), StrokeColor = "#FFEF4444" },
        new EllipseAnnotation { StartPoint = new(271, 358), EndPoint = new(554, 424), StrokeColor = "#FFEF4444" },
        new ArrowAnnotation
        {
            Style = ArrowStyle.Modern, StartPoint = new(569, 308), EndPoint = new(723, 436), StrokeColor = "#FFEF4444"
        },
        new ArrowAnnotation
        {
            Style = ArrowStyle.Modern, StartPoint = new(419, 304), EndPoint = new(457, 407), StrokeColor = "#FFEF4444"
        },
        Balloon(new(471.05157f, 120.41206f), new(674.0515f, 211.00171f), new(466.05157f, 64.429825f),
            "测试甲", rotation: 3.7213147f),
        // 第一个放大镜带初始旋转，最后一个在保存测试中旋转并缩至 1 px。
        new MagnifyAnnotation
        {
            StartPoint = new(210, 467), EndPoint = new(410, 597), SourcePoint = new(81, 615), RotationAngle = 15
        },
        Balloon(new(550, 240), new(716, 276), new(590, 316)),
        Balloon(new(715, 105), new(842, 206), new(778.5f, 236), "乙项"),
        Balloon(new(758, 240), new(778, 251), new(768, 281)),
        Balloon(new(659, 286), new(747, 384), new(703, 414)),
        new NumberAnnotation { StartPoint = new(638, 500), Number = 2, TailEnabled = false },
        new NumberAnnotation { StartPoint = new(803, 551), Number = 5, TailEnabled = false },
        new FreehandAnnotation
        {
            StrokeColor = "#FFEF4444",
            Points =
            [
                new(421.5f, 252), new(421.5f, 254), new(421.5f, 256.5f), new(423, 260.5f),
                new(424.5f, 264), new(427, 269.5f), new(429, 276), new(431.5f, 283),
                new(435, 291.5f), new(440, 299.5f), new(446, 309.5f), new(452.5f, 319.5f),
                new(461, 329), new(468.5f, 336.5f), new(475, 344), new(481.5f, 349),
                new(486.5f, 352.5f), new(490, 355.5f), new(493.5f, 357.5f), new(497, 359),
                new(498.5f, 359.5f), new(500, 359.5f), new(501.5f, 359), new(504, 357.5f),
                new(506, 355), new(508.5f, 348), new(511, 341.5f), new(511.5f, 334.5f),
                new(513.5f, 325.5f), new(514, 315.5f), new(514, 306.5f), new(514, 298.5f),
                new(514, 290.5f), new(514, 284.5f), new(514, 283), new(514, 278),
                new(512.5f, 275), new(511.5f, 271.5f), new(506.5f, 267), new(504, 265),
                new(499.5f, 262), new(495, 260.5f), new(490, 259), new(484, 258),
                new(478.5f, 258), new(473.5f, 258), new(470.5f, 258.5f), new(467, 259.5f),
                new(464.5f, 261.5f), new(462.5f, 263.5f), new(461.5f, 266), new(461.5f, 269),
                new(461.5f, 272), new(461.5f, 274.5f), new(463, 277.5f), new(465.5f, 280.5f),
                new(468.5f, 285), new(472.5f, 288.5f), new(477, 293.5f), new(481.5f, 297),
                new(486, 301), new(489.5f, 304), new(494.5f, 307), new(498.5f, 309),
                new(503, 311), new(507.5f, 312.5f), new(511, 314), new(515, 314),
                new(517, 314), new(518.5f, 314), new(519, 314)
            ]
        },
        new RectangleAnnotation { StartPoint = new(113, 311), EndPoint = new(282, 378), StrokeColor = "#FFEF4444" },
        new TextAnnotation
        {
            StartPoint = new(558, 553),
            EndPoint = new(651, 614),
            Text = "1 11 ",
            TextColor = "#FFD13438",
            FontFamily = "黑体",
            FontSize = 30,
            IsBold = false,
            BackgroundColor = "#00FFFFFF",
            BackgroundPadding = 9,
            StrokeColor = "#FFEF4444"
        },
        Balloon(new(381, 64), new(542, 155), new(485, 226)),
        new MagnifyAnnotation { StartPoint = new(476, 364.5f), EndPoint = new(642, 487), SourcePoint = new(737.5f, 584) }
    ];

    private static SpeechBalloonAnnotation Balloon(SKPoint start, SKPoint end, SKPoint tail,
        string text = "", float rotation = 0) => new()
        {
            StartPoint = start,
            EndPoint = end,
            TailPoint = tail,
            TailPointInitialized = true,
            Text = text,
            RotationAngle = rotation,
            CornerRadius = 4
        };
}
