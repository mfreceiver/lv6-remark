using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using Lv6.Remark.Presentation.Controls;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Presentation.Views;
using Xunit;

namespace Lv6.Remark.Tests.Browser;

/// <summary>D131。用实际浏览窗中的视口与文字坐标核对水平滚动，宽、窄两种布局用同一个控件。</summary>
public sealed class DirectoryTreeHorizontalTests
{
    private static readonly string LongName = new('W', 45);

    [AvaloniaTheory]
    [InlineData(1280)]
    [InlineData(820)]
    public async Task HorizontalBarTracksOverflowAndNamesKeepTheirNaturalWidth(int width)
    {
        using var scene = new Scene(width);
        var current = await scene.LocateAsync(scene.Make("a", "b", "c", "d", "e", "f", LongName));
        var text = scene.Name(current);
        Assert.Equal(208, scene.Window.FindControl<Border>("DirectoryPane")!.Bounds.Width);
        Assert.Equal(ScrollBarVisibility.Auto, scene.Scroll.HorizontalScrollBarVisibility);
        Assert.True(scene.Bar.IsVisible);
        Assert.Equal(TextTrimming.None, text.TextTrimming);
        Assert.Equal(LongName, text.Text);
        Assert.Equal(current.DirectoryPath, ToolTip.GetTip(NavigationTests.HeaderVisual(scene.Row(current))));
        Assert.True(text.TextLayout.Width > scene.Width);
        Assert.True(text.Bounds.Width >= text.TextLayout.Width);
        await scene.ScrollToAsync(scene.Scroll.Extent.Width);
        Assert.InRange(scene.Right(text), 0, scene.Width);

        current = Assert.IsType<DirectoryTreeItem>(scene.Tree.Items[0]);
        current.IsExpanded = false;
        await scene.SettleAsync();
        Assert.False(scene.Bar.IsVisible);
        Assert.Equal(0, scene.X);
    }

    [AvaloniaTheory]
    [InlineData(1280, 3)]
    [InlineData(1280, 13)]
    [InlineData(1280, 45)]
    [InlineData(820, 3)]
    [InlineData(820, 13)]
    [InlineData(820, 45)]
    public async Task SelectionAndBringIntoViewUseTheNearestValidOffset(int width, int letters)
    {
        using var scene = new Scene(width);
        var target = await scene.LocateDeepAsync(new string('W', letters));
        var row = scene.Row(target);
        var text = scene.Name(target);
        double start = row.GetVisualDescendants().OfType<Panel>().Single(p => p.Name == "PART_Header").Margin.Left;
        double left = text.TranslatePoint(default, row)!.Value.X;
        double right = left + text.DesiredSize.Width;
        Assert.Equal(letters == 3, right - start <= scene.Width);
        Assert.Equal(letters != 45, right - left <= scene.Width);
        double min = letters == 45 ? left : right - scene.Width;
        double max = letters == 3 ? start : left;
        Assert.True(min > 0 && min <= max);
        Assert.Equal(min, scene.X, 3);

        scene.Tree.SelectedItem = target.Parent;
        await scene.SettleAsync();
        await scene.ScrollToAsync(scene.Scroll.Extent.Width);
        Assert.True(scene.X > max);
        scene.Tree.SelectedItem = target;
        await scene.SettleAsync();
        Assert.Equal(max, scene.X, 3);

        await scene.ScrollToAsync((min + max) / 2);
        double before = scene.X;
        row.BringIntoView();
        row.BringIntoView();
        await scene.SettleAsync();
        Assert.Equal(before, scene.X, 3);
        await scene.ScrollToAsync(0);
        row.BringIntoView();
        await scene.SettleAsync();
        Assert.Equal(min, scene.X, 3);
        Assert.InRange(scene.Left(text), 0, scene.Width);
        if (letters != 45)
            Assert.InRange(scene.Right(text), 0, scene.Width);
    }

    [AvaloniaTheory]
    [InlineData(1280)]
    [InlineData(820)]
    public async Task BranchChangesAdjustAnUnrealizedSelectionButOrdinaryScrollingDoesNot(int width)
    {
        using var scene = new Scene(width);
        for (int i = 0; i < 110; i++)
            scene.Make($"s{i:D3}");
        scene.Make("s090", "sub");
        var current = await scene.LocateDeepAsync(LongName);
        double expected = scene.Name(current).TranslatePoint(default, scene.Row(current))!.Value.X;
        var other = scene.Tree.Items.OfType<DirectoryTreeItem>().Single(n => n.Name == "s090");
        await other.LoadChildrenAsync();
        await scene.ScrollToAsync(20);
        scene.Window.MouseWheel(scene.Tree.TranslatePoint(new Point(80, 80), scene.Window)!.Value, new Vector(0, -1));
        await scene.SettleAsync();
        Assert.True(scene.Scroll.Offset.Y > 0);
        Assert.Equal(20, scene.X);
        await scene.ScrollToAsync(20, scene.Scroll.Extent.Height);
        Assert.Null(scene.Tree.ContainerOf(current));
        Assert.Equal(20, scene.X);
        double y = scene.Scroll.Offset.Y;
        other.IsExpanded = true;
        await scene.SettleAsync();
        Assert.Equal(expected, scene.X, 3);
        Assert.True(scene.Scroll.Offset.Y >= y - 30);
        await scene.ScrollToAsync(30);
        other.IsExpanded = false;
        await scene.SettleAsync();
        Assert.Equal(expected, scene.X, 3);

        await scene.ScrollToAsync(40);
        current.Parent!.IsExpanded = false;
        await scene.SettleAsync();
        Assert.Same(current, scene.Tree.SelectedItem);
        Assert.Equal(40, scene.X);
        current.Parent.IsExpanded = true;
        await scene.SettleAsync();
        Assert.Equal(expected, scene.X, 3);
        scene.Tree.SelectedItem = null;
        await scene.ScrollToAsync(10);
        other.IsExpanded = true;
        await scene.SettleAsync();
        Assert.Equal(10, scene.X);
    }

    [AvaloniaFact]
    public async Task InvokingAndRefreshingLocateTheNameWhileOtherRowsKeepTheManualOffset()
    {
        using var scene = new Scene(1280);
        string path = scene.Make("b" + LongName);
        var first = await scene.LocateAsync(scene.Make("a"));
        var target = scene.Tree.Items.OfType<DirectoryTreeItem>().Single(n => n.DirectoryPath == path);
        var click = scene.Name(target).TranslatePoint(new Point(8, 6), scene.Window)!.Value;
        scene.Window.MouseMove(click);
        await WaitForListingAsync(() =>
        {
            scene.Window.MouseDown(click, MouseButton.Left);
            scene.Window.MouseUp(click, MouseButton.Left);
        });
        await scene.SettleAsync();
        Assert.Same(target, scene.Tree.SelectedItem);
        Assert.Equal(0, scene.Left(scene.Name(target)), 3);
        await scene.ScrollToAsync(140);
        scene.Row(first).BringIntoView();
        await scene.SettleAsync();
        Assert.Equal(140, scene.X);
        // 重新排列同目录的文件也会换会话代次，但当前目录没变，不该横滚。
        long generation = scene.Window.Generation;
        await WaitForListingAsync(() =>
            scene.Window.FindControl<MenuItem>("GridSortDescending")!.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent)));
        Assert.True(scene.Window.Generation > generation);
        await scene.SettleAsync();
        Assert.Same(target, scene.Tree.SelectedItem);
        Assert.Equal(140, scene.X);
        await scene.ScrollToAsync(0);
        Assert.True(await scene.Window.RefreshAsync());
        await scene.SettleAsync();
        var restored = Assert.IsType<DirectoryTreeItem>(scene.Tree.SelectedItem);
        Assert.NotSame(target, restored);
        Assert.Equal(path, restored.DirectoryPath);
        Assert.Equal(0, scene.Left(scene.Name(restored)), 3);

        // 目录枚举在线程池完成。等 SyncSession 接收新代次后再核对布局，调度轮数不能代表枚举进度。
        async Task WaitForListingAsync(Action trigger)
        {
            long previous = scene.Window.Generation;
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnSessionChanged()
            {
                if (scene.Window.Generation > previous)
                    ready.TrySetResult();
            }

            scene.Session.Changed += OnSessionChanged;
            try
            {
                trigger();
                await ready.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            }
            finally
            {
                scene.Session.Changed -= OnSessionChanged;
            }
        }
    }

    [AvaloniaFact]
    public async Task ResizingScalingAndCrossingTheBreakpointBothWaysReapplyVisibility()
    {
        using var scene = new Scene(1280);
        var target = await scene.LocateDeepAsync(LongName);
        await scene.ScrollToAsync(0);
        BrowserSettingsTests.DragDirectory(scene.Window, 250);
        await CheckLeft();
        await scene.ScrollToAsync(0);
        scene.Window.Width = 1100;
        await CheckLeft();
        await scene.ScrollToAsync(0);
        scene.Window.Height -= 50;
        await CheckLeft();
        await scene.ScrollToAsync(0);
        scene.Window.SetRenderScaling(1.25);
        await CheckLeft();
        await scene.ScrollToAsync(0);
        scene.Window.Width = 900;
        await scene.SettleAsync();
        Assert.False(scene.Tree.IsEffectivelyVisible);
        scene.Toggle();
        await CheckLeft();
        await scene.ScrollToAsync(0);
        scene.Toggle();
        await scene.SettleAsync();
        scene.Toggle();
        await CheckLeft();
        await scene.ScrollToAsync(0);
        scene.Window.Width = 960;
        await CheckLeft();

        async Task CheckLeft()
        {
            await scene.SettleAsync();
            Assert.True(scene.Tree.IsEffectivelyVisible);
            Assert.InRange(Math.Abs(scene.Left(scene.Name(target))), 0, 0.5);
        }
    }

    [AvaloniaTheory]
    [InlineData(1280)]
    [InlineData(820)]
    public async Task ShortSelectedAndHoveredRowsFillTheViewportAtTheFarRight(int width)
    {
        using var scene = new Scene(width);
        scene.Make("b");
        scene.Make("c" + LongName);
        var selected = await scene.LocateAsync(scene.Make("a"));
        var hover = scene.Tree.Items.OfType<DirectoryTreeItem>().Single(n => n.Name == "b");
        await scene.ScrollToAsync(scene.Scroll.Extent.Width);
        double offset = scene.X;
        Assert.True(offset > scene.Width);
        var hoverRoot = Surface(hover);
        var selectedRoot = Surface(selected);
        var position = hoverRoot.TranslatePoint(new Point(hoverRoot.Bounds.Width - 12, 12), scene.Window)!.Value;
        scene.Window.MouseMove(position);
        await scene.SettleAsync();
        Assert.True(scene.Row(selected).IsSelected);
        Assert.True(hoverRoot.IsPointerOver);
        Assert.Equal(offset, scene.X);
        foreach (var root in new[] { selectedRoot, hoverRoot })
        {
            Assert.True(Assert.IsType<ISolidColorBrush>(root.Background, false).Color.A > 0);
            Assert.True(scene.Left(root) <= 0);
            Assert.True(scene.Left(root) + root.Bounds.Width >= scene.Width - root.Margin.Right);
        }

        Border Surface(DirectoryTreeItem node) =>
            scene.Row(node).GetVisualDescendants().OfType<Border>().Single(b => b.Name == "PART_LayoutRoot");
    }

    [AvaloniaTheory]
    [InlineData(1280, 1)]
    [InlineData(820, 1)]
    [InlineData(1280, 1.25)]
    [InlineData(820, 1.5)]
    public async Task WidestUnrealizedRowDeterminesExtentThroughoutVerticalScrolling(int width, double scale)
    {
        using var scene = new Scene(width);
        scene.Window.SetRenderScaling(scale);
        for (int i = 0; i < 140; i++)
            scene.Make($"b{i:D3}");
        string widest = scene.Make("z" + LongName + LongName);
        await scene.LocateAsync(scene.Make("a"));
        var item = scene.Tree.Items.OfType<DirectoryTreeItem>().Single(node => node.DirectoryPath == widest);
        Assert.Null(scene.Tree.ContainerOf(item));
        double extent = scene.Scroll.Extent.Width;
        Assert.True(extent > scene.Width * 3);
        foreach (var fraction in new[] { 0.3, 0.7, 1.0, 0.5, 0, 1.0 })
        {
            await scene.ScrollToAsync(extent, scene.Scroll.Extent.Height * fraction);
            Assert.Equal(extent, scene.Scroll.Extent.Width, 3);
            Assert.Equal(extent - scene.Width, scene.X, 3);
            Assert.InRange(scene.Tree.GetRealizedContainers().Count(), 1, 40);
            if (fraction == 1)
                Assert.InRange(scene.Right(scene.Name(item)), scene.Width - 24, scene.Width);
        }
    }

    private sealed class Scene : IDisposable
    {
        private readonly BrowserTestFiles _files = new();
        internal ImageSessionService Session { get; } = new();
        internal BrowserWindow Window { get; }
        internal DirectoryTree Tree { get; }
        internal ScrollViewer Scroll => Tree.GetVisualDescendants().OfType<ScrollViewer>().First();
        internal ScrollBar Bar => Scroll.GetVisualDescendants().OfType<ScrollBar>()
            .Single(b => b.Orientation == Orientation.Horizontal);
        internal double X => Scroll.Offset.X;
        internal double Width => Scroll.Viewport.Width;

        internal Scene(int width)
        {
            Window = new BrowserWindow(Session, null, _files.DriveProvider) { Width = width, Height = 650 };
            Tree = Window.FindControl<DirectoryTree>("Folders")!;
            Window.Show();
            Window.UpdateLayout();
            if (width < 960)
                Toggle();
        }

        internal string Make(params string[] parts) =>
            Directory.CreateDirectory(Path.Combine([_files.Directory, .. parts])).FullName;

        internal Task<DirectoryTreeItem> LocateDeepAsync(string name)
        {
            Make("z" + LongName + LongName);
            return LocateAsync(Make("a", "b", "c", "d", "e", "f", "g", "h", "i", name));
        }

        internal async Task<DirectoryTreeItem> LocateAsync(string path)
        {
            await Tree.ShowLocationAsync(path);
            await SettleAsync();
            return Assert.IsType<DirectoryTreeItem>(Tree.SelectedItem);
        }

        internal void Toggle() =>
            Window.FindControl<Button>("DirectoryToggle")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

        internal Task SettleAsync() => NavigationTests.SettleAsync(Window);
        internal Task ScrollToAsync(double x, double? y = null)
        {
            Scroll.Offset = new Vector(x, y ?? Scroll.Offset.Y);
            return SettleAsync();
        }

        internal TreeViewItem Row(DirectoryTreeItem node) => Assert.IsType<TreeViewItem>(Tree.ContainerOf(node));
        internal TextBlock Name(DirectoryTreeItem node) =>
            Assert.IsType<TextBlock>(Assert.IsType<Grid>(NavigationTests.HeaderVisual(Row(node))).Children[1]);
        internal double Left(Visual visual) =>
            visual.TranslatePoint(default, Scroll.GetVisualDescendants().OfType<ScrollContentPresenter>().First())!.Value.X;
        internal double Right(TextBlock text) => Left(text) + text.TextLayout.Width;

        public void Dispose()
        {
            Window.Close();
            _files.Dispose();
        }
    }
}
