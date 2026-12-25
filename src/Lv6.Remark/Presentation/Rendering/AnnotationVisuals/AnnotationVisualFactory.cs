#region License Information (GPL v3)

/*
    Lv6.Remark - The UI-agnostic Editor library for ShareX
    Copyright (c) 2007-2026 ShareX Team

    This program is free software; you can redistribute it and/or
    modify it under the terms of the GNU General Public License
    as published by the Free Software Foundation; either version 2
    of the License, or (at your option) any later version.

    This program is distributed in the hope that it will be useful,
    but WITHOUT ANY WARRANTY; without even the implied warranty of
    MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
    GNU General Public License for more details.

    You should have received a copy of the GNU General Public License
    along with this program; if not, write to the Free Software
    Foundation, Inc., 51 Franklin Street, Fifth Floor, Boston, MA  02110-1301, USA.

    Optionally you can also view the license at <http://www.gnu.org/licenses/>.
*/

#endregion License Information (GPL v3)

using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Media;
using Lv6.Remark.Core.Annotations;
using Lv6.Remark.Presentation.Controls;

using static Lv6.Remark.Presentation.Rendering.AnnotationVisualHelpers;

namespace Lv6.Remark.Presentation.Rendering;

/// <summary>
/// Indicates how an annotation visual is used by the host.
/// </summary>
public enum AnnotationVisualMode
{
    Persisted,
    Preview
}

/// <summary>
/// Shared factory/synchronizer for annotation visuals used by editor and region-capture hosts.
/// </summary>
public static class AnnotationVisualFactory
{
    /// <summary>
    /// Creates the visual control for the provided annotation.
    /// </summary>
    public static Control? CreateVisualControl(Annotation annotation, AnnotationVisualMode mode = AnnotationVisualMode.Persisted)
    {
        ArgumentNullException.ThrowIfNull(annotation);

        if (mode == AnnotationVisualMode.Preview)
        {
            return annotation switch
            {
                TextAnnotation text => text.CreatePreviewVisual(),
                SpeechBalloonAnnotation balloon => balloon.CreatePreviewVisual(),
                BlurAnnotation blur => blur.CreatePreviewVisual(),
                MagnifyAnnotation magnify => magnify.CreatePreviewVisual(),
                PixelateAnnotation pixelate => pixelate.CreatePreviewVisual(),
                AverageAnnotation average => CreateAverageVisual(average, true),
                HighlightAnnotation highlight => highlight.CreatePreviewVisual(),
                _ => CreatePersistedVisualControl(annotation)
            };
        }

        return CreatePersistedVisualControl(annotation);
    }

    /// <summary>
    /// Updates an existing visual control to reflect the annotation's current geometry and position.
    /// </summary>
    public static void UpdateVisualControl(
        Control control,
        Annotation annotation,
        AnnotationVisualMode mode = AnnotationVisualMode.Persisted,
        double canvasWidth = 0,
        double canvasHeight = 0)
    {
        ArgumentNullException.ThrowIfNull(control);
        ArgumentNullException.ThrowIfNull(annotation);

        bool ensureMinimumSize = mode == AnnotationVisualMode.Preview;

        switch (annotation)
        {
            case RectangleAnnotation rectangle when control is Rectangle rectangleControl:
                rectangle.UpdateVisual(rectangleControl, ensureMinimumSize);
                break;

            case EllipseAnnotation ellipseAnnotation when control is Ellipse ellipseControl:
                ellipseAnnotation.UpdateVisual(ellipseControl, ensureMinimumSize);
                break;

            case LineAnnotation lineAnnotation when control is Avalonia.Controls.Shapes.Path linePath:
                lineAnnotation.UpdateVisual(linePath);
                break;

            case ArrowAnnotation arrow when control is Avalonia.Controls.Shapes.Path arrowPath:
                arrow.UpdateVisual(arrowPath);
                break;

            case FreehandAnnotation freehand when control is Avalonia.Controls.Shapes.Path freehandPath:
                freehand.UpdateVisual(freehandPath);
                break;

            case NumberAnnotation number when control is StepControl stepControl:
                number.UpdateVisual(stepControl, ensureMinimumSize);
                break;

            case TextAnnotation text when mode == AnnotationVisualMode.Preview && control is Rectangle:
                ApplyBoundsControl(control, text.GetBounds(), ensureMinimumSize: true);
                break;

            case TextAnnotation text when control is OutlinedTextControl textControl:
                text.UpdateVisual(textControl);
                break;

            case SpeechBalloonAnnotation balloon when mode == AnnotationVisualMode.Preview && control is Rectangle balloonPreview:
                balloon.UpdatePreviewVisual(balloonPreview);
                break;

            case SpeechBalloonAnnotation balloon when control is SpeechBalloonControl balloonControl:
                balloon.UpdateVisual(balloonControl, ensureMinimumSize);
                break;

            case MagnifyAnnotation magnify when control is Shape magnifyControl:
                magnify.UpdateRegionVisual(magnifyControl, ensureMinimumSize);
                break;

            case BaseEffectAnnotation effectAnnotation when control is Shape effectControl:
                effectAnnotation.UpdateVisual(effectControl, ensureMinimumSize);
                break;

            default:
                ApplyBoundsControl(control, annotation.GetBounds(), ensureMinimumSize);
                break;
        }
    }

    private static Rectangle CreateAverageVisual(AverageAnnotation annotation, bool preview)
    {
        var visual = new Rectangle();
        visual.Fill = new SolidColorBrush(Color.Parse("#2000FF00"));
        visual.Stroke = preview ? new SolidColorBrush(Color.FromArgb(80, 0, 255, 0)) : Brushes.Transparent;
        visual.StrokeThickness = preview ? 1 : annotation.StrokeWidth;
        visual.Tag = annotation;
        return visual;
    }

    private static Control? CreatePersistedVisualControl(Annotation annotation)
    {
        return annotation switch
        {
            RectangleAnnotation rect => rect.CreateVisual(),
            EllipseAnnotation ellipse => ellipse.CreateVisual(),
            LineAnnotation line => line.CreateVisual(),
            ArrowAnnotation arrow => arrow.CreateVisual(),
            TextAnnotation text => text.CreateVisual(),
            SpeechBalloonAnnotation balloon => balloon.CreateVisual(),
            NumberAnnotation number => number.CreateVisual(),
            BlurAnnotation blur => blur.CreateVisual(),
            MagnifyAnnotation magnify => magnify.CreateVisual(),
            PixelateAnnotation pixelate => pixelate.CreateVisual(),
            AverageAnnotation average => CreateAverageVisual(average, false),
            HighlightAnnotation highlight => highlight.CreateVisual(),
            FreehandAnnotation freehand => freehand.CreateVisual(),
            _ => null
        };
    }
}
