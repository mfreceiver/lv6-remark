using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Lv6.Remark.Core.Annotations;
using Lv6.Remark.Core.Editor;
using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.Theming;

namespace Lv6.Remark.Presentation.Controls;

internal enum AnnotationListAction { Select, ToggleVisibility, ToggleLock, Delete }

/// <summary>按绘制顺序倒序显示当前文档的批注。</summary>
public partial class AnnotationListPanel : UserControl
{
    private static readonly System.Text.CompositeFormat ReviewAnnotationNumberTextFormat = System.Text.CompositeFormat.Parse(Strings.Review_AnnotationNumber);
    private static readonly CompositeFormat AnnotationListRowHintFormat = CompositeFormat.Parse(Strings.AnnotationList_RowHint);
    private static readonly CompositeFormat HeAnnotationListItemAccessibleFormat = CompositeFormat.Parse(Strings.He_AnnotationList_ItemAccessible);
    private static readonly CompositeFormat HeAnnotationListGripAccessibleFormat = CompositeFormat.Parse(Strings.He_AnnotationList_GripAccessible);
    private static readonly CompositeFormat HeAnnotationListActionAccessibleFormat = CompositeFormat.Parse(Strings.He_AnnotationList_ActionAccessible);

    private const double DragThreshold = 4;
    private const double ScrollEdge = 16;
    private const double ScrollStep = 6;
    private static readonly Cursor GripCursor = new(StandardCursorType.SizeNorthSouth);
    private readonly DispatcherTimer _dragScroll = new() { Interval = TimeSpan.FromMilliseconds(16) };
    private IPointer? _dragPointer;
    private Border? _dragRow;
    private Point _dragStart;
    private Point _dragPosition;
    private int _scrollDirection;
    private bool _dragStarted;
    private Guid? _selected;
    private Guid? _hoveredId;

    internal event Action<Guid, AnnotationListAction>? ActionRequested;
    internal event Action<Guid, Guid, bool>? ReorderRequested;
    internal event Action<Guid?>? HoveredAnnotationChanged;
    internal bool HasDragCapture => _dragPointer is not null;
    internal Guid? HoveredAnnotationId => _hoveredId;

    public AnnotationListPanel()
    {
        InitializeComponent();
        AnnotationCountText.Text = string.Format(Strings.AnnotationList_Count, 0);
        _dragScroll.Tick += ScrollDuringDrag;
        RowScrollViewer.ScrollChanged += (_, _) =>
        {
            if (_dragStarted)
                FindDropTarget(_dragPosition);
        };
        AddHandler(KeyDownEvent, OnListKeyDown, RoutingStrategies.Tunnel);
        AddHandler(RequestBringIntoViewEvent, (_, e) => e.Handled |= HasDragCapture, RoutingStrategies.Bubble);
        PropertyChanged += (_, e) =>
        {
            if (e.Property == IsVisibleProperty && !IsVisible)
                ClearHover();
        };
    }

    protected override void OnUnloaded(RoutedEventArgs e)
    {
        ClearHover();
        base.OnUnloaded(e);
    }

    internal void ClearHover() => SetHoveredAnnotation(null);

    private void SetHoveredAnnotation(Guid? id)
    {
        if (_hoveredId == id)
            return;

        _hoveredId = id;
        HoveredAnnotationChanged?.Invoke(id);
    }

    internal void Show(IReadOnlyList<Annotation> annotations, Guid? selected, bool canEdit)
    {
        AnnotationCountText.Text = string.Format(Strings.AnnotationList_Count, annotations.Count);
        EmptyHint.IsVisible = annotations.Count == 0;
        OrderHint.IsVisible = annotations.Count > 1;
        var labelCounts = annotations.GroupBy(GetItemLabel).ToDictionary(group => group.Key, group => group.Count());
        var oldRows = Rows.Children.OfType<Border>().ToDictionary(row => (Guid)row.Tag!);
        var order = new List<Border>(annotations.Count);
        Control? selectedControl = null;
        int total = annotations.Count;
        for (int i = annotations.Count - 1; i >= 0; i--)
        {
            int displayOrder = total - i;
            var annotation = annotations[i];
            var row = oldRows.GetValueOrDefault(annotation.Id) ?? CreateRow(annotation.Id);
            var content = (Grid)row.Child!;
            var grip = (Border)content.Children[0];
            var select = (ToggleButton)content.Children[1];
            var text = (TextBlock)select.Content!;
            string itemLabel = GetItemLabel(annotation);
            if (labelCounts[itemLabel] > 1)
                itemLabel = string.Format(CultureInfo.CurrentCulture, ReviewAnnotationNumberTextFormat, displayOrder, itemLabel);
            if (!annotation.IsVisible)
                itemLabel = $"{itemLabel} · {Strings.Review_AnnotationHidden}";
            text.Opacity = annotation.IsVisible ? 1 : 0.7;
            text.Text = itemLabel;
            ToolTip.SetTip(select, annotation.IsLocked ? itemLabel : string.Format(CultureInfo.CurrentCulture, AnnotationListRowHintFormat, itemLabel, Strings.AnnotationList_Reorder));
            AutomationProperties.SetName(select, string.Format(CultureInfo.CurrentCulture, HeAnnotationListItemAccessibleFormat, displayOrder, total, itemLabel));
            AutomationProperties.SetName(grip, string.Format(CultureInfo.CurrentCulture, HeAnnotationListGripAccessibleFormat, displayOrder, itemLabel));

            bool isSelected = annotation.Id == selected;
            row.Classes.Set("selected", isSelected);
            select.IsChecked = isSelected;
            select.IsEnabled = canEdit;
            grip.IsEnabled = canEdit && !annotation.IsLocked && total > 1;
            if (isSelected)
                selectedControl = select;

            UpdateAction(content, 2, annotation.IsVisible ? "Icon_Eye" : "Icon_EyeOff",
                annotation.IsVisible ? Strings.AnnotationList_Hide : Strings.AnnotationList_Show,
                displayOrder, itemLabel, canEdit);
            UpdateAction(content, 3, annotation.IsLocked ? "Icon_Lock" : "Icon_Unlock",
                annotation.IsLocked ? Strings.AnnotationList_Unlock : Strings.AnnotationList_Lock,
                displayOrder, itemLabel, canEdit);
            UpdateAction(content, 4, "Icon_Delete", Strings.AnnotationList_Delete,
                displayOrder, itemLabel, canEdit && !annotation.IsLocked);
            order.Add(row);
        }

        if (!Rows.Children.SequenceEqual(order))
        {
            CancelDrag();
            ClearHover();
            var remaining = order.ToHashSet();
            for (int i = Rows.Children.Count - 1; i >= 0; i--)
            {
                if (!remaining.Contains(Rows.Children[i]))
                    Rows.Children.RemoveAt(i);
            }

            for (int i = 0; i < order.Count; i++)
            {
                if (i < Rows.Children.Count && Rows.Children[i] == order[i])
                    continue;
                int current = Rows.Children.IndexOf(order[i]);
                if (current >= 0)
                    Rows.Children.Move(current, i);
                else
                    Rows.Children.Insert(i, order[i]);
            }
        }

        if (_hoveredId is { } hovered &&
            annotations.FirstOrDefault(annotation => annotation.Id == hovered) is not { IsVisible: true })
        {
            ClearHover();
        }

        if (_selected != selected && !HasDragCapture)
            selectedControl?.BringIntoView();
        _selected = selected;
    }

    private Border CreateRow(Guid id)
    {
        var grip = new Border
        {
            Classes = { "annotation-grip" },
            Cursor = GripCursor,
            Child = new AppIcon
            {
                Data = EditorIcons.GetGeometry("Icon_Grip"),
                Classes = { "small-icon" },
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        ToolTip.SetTip(grip, Strings.AnnotationList_Reorder);
        var select = new ToggleButton
        {
            Classes = { "option-toggle", "annotation-label" },
            HorizontalContentAlignment = HorizontalAlignment.Left,
            MinWidth = 0,
            Content = new TextBlock { MaxLines = 1, TextTrimming = TextTrimming.CharacterEllipsis }
        };
        select.Click += (_, _) => ActionRequested?.Invoke(id, AnnotationListAction.Select);
        var content = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto,Auto") };
        Grid.SetColumn(select, 1);
        content.Children.Add(grip);
        content.Children.Add(select);
        AnnotationListAction[] actions =
        [
            AnnotationListAction.ToggleVisibility, AnnotationListAction.ToggleLock, AnnotationListAction.Delete
        ];
        foreach (var action in actions)
        {
            var button = new Button
            {
                Classes = { "compact", "ghost", "icon-action" },
                Content = new AppIcon()
            };
            if (action == AnnotationListAction.Delete)
            {
                button.Classes.Add("danger");
                button.Margin = new Thickness(6, 0, 0, 0);
            }
            Grid.SetColumn(button, content.Children.Count);
            content.Children.Add(button);
            button.Click += (_, _) => ActionRequested?.Invoke(id, action);
        }
        var row = new Border { Classes = { "annotation-row" }, Child = content, Tag = id };
        row.PointerEntered += (_, _) =>
        {
            if (!HasDragCapture)
                SetHoveredAnnotation(id);
        };
        row.PointerExited += (_, _) =>
        {
            if (_hoveredId == id)
                SetHoveredAnnotation(null);
        };
        grip.PointerPressed += (_, e) => StartDrag(row, grip, e);
        grip.PointerMoved += OnGripMoved;
        grip.PointerReleased += OnGripReleased;
        grip.PointerCaptureLost += (_, e) =>
        {
            if (e.Pointer == _dragPointer)
                CancelDrag();
        };
        return row;
    }

    private void OnListKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyModifiers != KeyModifiers.Alt || e.Key is not (Key.Up or Key.Down))
            return;
        var row = Rows.Children.OfType<Border>().FirstOrDefault(item => item.IsKeyboardFocusWithin);
        if (row?.Tag is not Guid id)
            return;

        e.Handled = true;
        if (!HasDragCapture && ((Grid)row.Child!).Children[0].IsEnabled)
        {
            int source = Rows.Children.IndexOf(row);
            int target = source + (e.Key == Key.Up ? -1 : 1);
            if (target >= 0 && target < Rows.Children.Count)
                ReorderRequested?.Invoke(id, (Guid)Rows.Children[target].Tag!, target < source);
        }
    }

    private void StartDrag(Border row, Border grip, PointerPressedEventArgs e)
    {
        if (!grip.IsEnabled || HasDragCapture || !e.GetCurrentPoint(grip).Properties.IsLeftButtonPressed)
            return;
        _dragPointer = e.Pointer;
        _dragRow = row;
        _dragStart = e.GetPosition(ListViewport);
        e.Pointer.Capture(grip);
        e.Handled = true;
    }

    private void OnGripMoved(object? sender, PointerEventArgs e)
    {
        if (e.Pointer != _dragPointer)
            return;
        e.Handled = true;
        _dragPosition = e.GetPosition(ListViewport);
        Vector motion = _dragPosition - _dragStart;
        if (!_dragStarted)
        {
            if (motion.Length < DragThreshold)
                return;

            _dragStarted = true;
            ClearHover();
            _dragRow!.Classes.Add("dragging");
            InsertionIndicator.IsVisible = true;
        }

        FindDropTarget(_dragPosition);
        UpdateDragScroll();
    }

    private void OnGripReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (e.Pointer != _dragPointer || e.InitialPressMouseButton != MouseButton.Left)
            return;
        var row = _dragRow!;
        int source = Rows.Children.IndexOf(row);
        int? target = _dragStarted ? FindDropTarget(e.GetPosition(ListViewport)) : null;
        CancelDrag();
        e.Handled = true;
        if (target is { } index)
            ReorderRequested?.Invoke((Guid)row.Tag!, (Guid)Rows.Children[index].Tag!, index < source);
    }

    private int? FindDropTarget(Point position)
    {
        const double horizontalTolerance = 32;
        var viewport = RowScrollViewer.Viewport;
        var dropArea = new Rect(-horizontalTolerance, 0, viewport.Width + 2 * horizontalTolerance, viewport.Height);
        if (!dropArea.Contains(position) ||
            ListViewport.TranslatePoint(position, Rows) is not { } rowPosition)
        {
            InsertionIndicator.Classes.Remove("active");
            return null;
        }

        double y = rowPosition.Y;
        int slot = 0;
        while (slot < Rows.Children.Count && y >= Rows.Children[slot].Bounds.Center.Y)
            slot++;

        int source = Rows.Children.IndexOf(_dragRow!);
        int target = slot > source ? slot - 1 : slot;
        InsertionIndicator.Classes.Set("active", target != source);
        if (target == source)
            return null;

        double line = slot == Rows.Children.Count
            ? Rows.Children[slot - 1].Bounds.Bottom
            : Rows.Children[slot].Bounds.Top;
        if (slot > 0 && slot < Rows.Children.Count)
            line = (line + Rows.Children[slot - 1].Bounds.Bottom) / 2;
        if (Rows.TranslatePoint(new Point(0, line), ListViewport) is { } origin)
        {
            Canvas.SetLeft(InsertionIndicator, origin.X);
            Canvas.SetTop(InsertionIndicator, origin.Y);
            InsertionIndicator.Width = Rows.Bounds.Width;
        }
        return target;
    }

    private void UpdateDragScroll()
    {
        var viewport = RowScrollViewer.Viewport;
        _scrollDirection = 0;
        if (new Rect(viewport).Contains(_dragPosition) && RowScrollViewer.Extent.Height > viewport.Height)
        {
            double edge = Math.Min(ScrollEdge, viewport.Height / 2);
            if (_dragPosition.Y < edge)
                _scrollDirection = -1;
            else if (_dragPosition.Y > viewport.Height - edge)
                _scrollDirection = 1;
        }

        if (_scrollDirection == 0)
            _dragScroll.Stop();
        else
            _dragScroll.Start();
    }

    private void ScrollDuringDrag(object? sender, EventArgs e)
    {
        var offset = RowScrollViewer.Offset;
        double limit = Math.Max(0, RowScrollViewer.Extent.Height - RowScrollViewer.Viewport.Height);
        double next = Math.Clamp(offset.Y + _scrollDirection * ScrollStep, 0, limit);
        if (next == offset.Y)
            _dragScroll.Stop();
        else
            RowScrollViewer.Offset = offset.WithY(next);
    }

    internal void CancelDrag()
    {
        _dragScroll.Stop();
        var pointer = _dragPointer;
        _dragPointer = null;
        _dragRow?.Classes.Remove("dragging");
        _dragRow = null;
        _dragStarted = false;
        InsertionIndicator.Classes.Remove("active");
        InsertionIndicator.IsVisible = false;
        if (pointer?.Captured is Border grip && grip.Classes.Contains("annotation-grip"))
            pointer.Capture(null);
    }

    private static void UpdateAction(Grid row, int index, string icon, string name, int displayOrder, string itemLabel, bool enabled)
    {
        var button = (Button)row.Children[index];
        ((AppIcon)button.Content!).Data = EditorIcons.GetGeometry(icon);
        ToolTip.SetTip(button, name);
        AutomationProperties.SetName(button, string.Format(CultureInfo.CurrentCulture, HeAnnotationListActionAccessibleFormat, name, displayOrder, itemLabel));
        button.IsEnabled = enabled;
    }

    internal static string GetItemLabel(Annotation annotation)
    {
        var tool = GetToolName(annotation.ToolType);
        string summary = annotation switch
        {
            SpeechBalloonAnnotation balloon => balloon.Text,
            TextAnnotation label => label.Text,
            NumberAnnotation number => number.DisplayText,
            _ => FormatSize(annotation)
        };
        return string.IsNullOrWhiteSpace(summary) ? tool : $"{tool} · {summary}";
    }

    private static string FormatSize(Annotation annotation)
    {
        var bounds = annotation.GetBounds();
        return string.Format(Strings.AnnotationList_Size, bounds.Width, bounds.Height);
    }

    private static string GetToolName(EditorTool tool) => tool switch
    {
        EditorTool.Rectangle => Strings.ToolbarCustomizationItemViewModel_Rectangle,
        EditorTool.Ellipse => Strings.ToolbarCustomizationItemViewModel_Ellipse,
        EditorTool.Line => Strings.ToolbarCustomizationItemViewModel_Line,
        EditorTool.Arrow => Strings.ToolbarCustomizationItemViewModel_Arrow,
        EditorTool.Freehand => Strings.ToolbarCustomizationItemViewModel_Freehand,
        EditorTool.Text => Strings.ToolbarCustomizationItemViewModel_Text,
        EditorTool.SpeechBalloon => Strings.ToolbarCustomizationItemViewModel_SpeechBalloon,
        EditorTool.Step => Strings.ToolbarCustomizationItemViewModel_Step,
        EditorTool.Highlight => Strings.ToolbarCustomizationItemViewModel_Highlight,
        EditorTool.Blur => Strings.ToolbarCustomizationItemViewModel_Blur,
        EditorTool.Pixelate => Strings.ToolbarCustomizationItemViewModel_Pixelate,
        EditorTool.Average => Strings.PropertyPanel_Average,
        EditorTool.Magnify => Strings.ToolbarCustomizationItemViewModel_Magnify,
        _ => Strings.ToolbarCustomizationItemViewModel_Select
    };
}
