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

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Lv6.Remark.Presentation.Rendering;
using Lv6.Remark.Presentation.Theming;

namespace Lv6.Remark.Presentation.Controls;

public enum SelectionResizeNodeKind
{
    TopLeft,
    TopCenter,
    TopRight,
    RightCenter,
    BottomRight,
    BottomCenter,
    BottomLeft,
    LeftCenter
}

/// <summary>创建并定位画布选择框的缩放手柄。</summary>
public static class SelectionResizeNode
{
    public static IReadOnlyList<SelectionResizeNodeKind> RectangleNodes { get; } =
    [
        SelectionResizeNodeKind.TopLeft,
        SelectionResizeNodeKind.TopCenter,
        SelectionResizeNodeKind.TopRight,
        SelectionResizeNodeKind.RightCenter,
        SelectionResizeNodeKind.BottomRight,
        SelectionResizeNodeKind.BottomCenter,
        SelectionResizeNodeKind.BottomLeft,
        SelectionResizeNodeKind.LeftCenter
    ];

    public static Border Create(double x, double y, object tag, Cursor cursor, double coordinateOffset = 0)
    {
        var grip = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
            BorderThickness = new Thickness(1.5),
            BoxShadow = ThemeTokens.SelectionHandleShadow
        };
        grip[!Border.WidthProperty] = new DynamicResourceExtension("SelectionHandleSize");
        grip[!Border.HeightProperty] = new DynamicResourceExtension("SelectionHandleSize");
        grip[!Border.BackgroundProperty] = new DynamicResourceExtension("SelectionHandleFillBrush");
        grip[!Border.BorderBrushProperty] = new DynamicResourceExtension("SelectionBorderBrush");
        grip[!Border.CornerRadiusProperty] = new DynamicResourceExtension("RadiusRound");

        Border node = new()
        {
            Width = 15,
            Height = 15,
            Background = Brushes.Transparent,
            Child = grip,
            Tag = tag,
            Cursor = cursor,
            // 保留现有命中范围与半像素位置，避免拖动时手柄抖动。
            UseLayoutRounding = false
        };
        node.SetValue(Panel.ZIndexProperty, 2);
        SetPosition(node, new Point(x, y), coordinateOffset);
        return node;
    }

    public static void SetPosition(Control node, Point position, double coordinateOffset = 0)
    {
        Canvas.SetLeft(node, position.X + coordinateOffset - node.Width / 2);
        Canvas.SetTop(node, position.Y + coordinateOffset - node.Height / 2);
    }

    public static Point GetPosition(Rect rectangle, SelectionResizeNodeKind node)
    {
        return node switch
        {
            SelectionResizeNodeKind.TopLeft => rectangle.TopLeft,
            SelectionResizeNodeKind.TopCenter => new Point(rectangle.Center.X, rectangle.Top),
            SelectionResizeNodeKind.TopRight => rectangle.TopRight,
            SelectionResizeNodeKind.RightCenter => new Point(rectangle.Right, rectangle.Center.Y),
            SelectionResizeNodeKind.BottomRight => rectangle.BottomRight,
            SelectionResizeNodeKind.BottomCenter => new Point(rectangle.Center.X, rectangle.Bottom),
            SelectionResizeNodeKind.BottomLeft => rectangle.BottomLeft,
            SelectionResizeNodeKind.LeftCenter => new Point(rectangle.Left, rectangle.Center.Y),
            _ => throw new ArgumentOutOfRangeException(nameof(node))
        };
    }

    private static readonly Cursor CornerDiagonalCursor =
        CursorAssetLoader.GetCursor(CursorAssetLoader.CustomCursorKind.ResizeNorthwestSoutheast);
    private static readonly Cursor CornerDiagonalCursorAlt =
        CursorAssetLoader.GetCursor(CursorAssetLoader.CustomCursorKind.ResizeNortheastSouthwest);
    private static readonly Cursor EdgeVerticalCursor = new(StandardCursorType.SizeNorthSouth);
    private static readonly Cursor EdgeHorizontalCursor = new(StandardCursorType.SizeWestEast);

    /// <summary>缩放手柄按方位使用系统双向箭头光标（对角、竖直、水平）。</summary>
    public static Cursor GetResizeCursor(object? tag)
    {
        if (!TryGetKind(tag, out SelectionResizeNodeKind node))
        {
            return Cursor.Default;
        }

        return node switch
        {
            SelectionResizeNodeKind.TopLeft or SelectionResizeNodeKind.BottomRight => CornerDiagonalCursor,
            SelectionResizeNodeKind.TopRight or SelectionResizeNodeKind.BottomLeft => CornerDiagonalCursorAlt,
            SelectionResizeNodeKind.TopCenter or SelectionResizeNodeKind.BottomCenter => EdgeVerticalCursor,
            _ => EdgeHorizontalCursor
        };
    }

    public static bool TryGetKind(object? tag, out SelectionResizeNodeKind node)
    {
        if (tag is SelectionResizeNodeKind resizeNode)
        {
            node = resizeNode;
            return true;
        }

        return Enum.TryParse(tag?.ToString(), out node);
    }

    public static bool TryGetDirection(string tag, out int horizontalDirection, out int verticalDirection)
    {
        horizontalDirection = tag.Contains("Left") ? -1 : tag.Contains("Right") ? 1 : 0;
        verticalDirection = tag.Contains("Top") ? -1 : tag.Contains("Bottom") ? 1 : 0;
        return horizontalDirection != 0 || verticalDirection != 0;
    }

    public static Rect Resize(Rect rectangle, SelectionResizeNodeKind node, Vector delta,
        double minimumWidth = 1, double minimumHeight = 1)
    {
        return Resize(rectangle, node.ToString(), delta, minimumWidth, minimumHeight);
    }

    public static Rect Resize(Rect rectangle, string nodeTag, Vector delta,
        double minimumWidth = 1, double minimumHeight = 1)
    {
        if (!TryGetDirection(nodeTag, out int horizontalDirection, out int verticalDirection))
        {
            return rectangle;
        }

        double left = rectangle.Left;
        double top = rectangle.Top;
        double width = rectangle.Width;
        double height = rectangle.Height;

        if (horizontalDirection > 0)
        {
            width = Math.Max(minimumWidth, width + delta.X);
        }
        else if (horizontalDirection < 0)
        {
            double change = Math.Min(width - minimumWidth, delta.X);
            left += change;
            width -= change;
        }

        if (verticalDirection > 0)
        {
            height = Math.Max(minimumHeight, height + delta.Y);
        }
        else if (verticalDirection < 0)
        {
            double change = Math.Min(height - minimumHeight, delta.Y);
            top += change;
            height -= change;
        }

        return new Rect(left, top, width, height);
    }
}
