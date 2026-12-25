using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lv6.Remark.Core.Annotations;
using Lv6.Remark.Core.Editor;
using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.Controllers;
using Lv6.Remark.Presentation.Controls;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Presentation.Theming;
using Lv6.Remark.Presentation.ViewModels;
using Lv6.Remark.Presentation.Views;
using Lv6.Remark.Tiff;
using SkiaSharp;
using Xunit;

namespace Lv6.Remark.Tests.Editor;

public sealed class AnnotationFeedbackTests
{
    private static readonly CompositeFormat HeAnnotationListItemAccessibleFormat = CompositeFormat.Parse(Strings.He_AnnotationList_ItemAccessible);
    private static readonly CompositeFormat HeAnnotationListGripAccessibleFormat = CompositeFormat.Parse(Strings.He_AnnotationList_GripAccessible);
    private static readonly CompositeFormat HeAnnotationListActionAccessibleFormat = CompositeFormat.Parse(Strings.He_AnnotationList_ActionAccessible);

    [AvaloniaFact]
    public void HoverDoesNotChangeRevisionOrDirtyState()
    {
        var (window, view, vm) = CreateEditorHost(200, 160);
        try
        {
            var rect = new RectangleAnnotation
            {
                Id = Guid.NewGuid(),
                StartPoint = new SKPoint(20, 20),
                EndPoint = new SKPoint(80, 60)
            };
            view.EditorCore.AddAnnotation(rect);
            vm.IsDirty = false;
            long revisionBefore = view.EditorCore.Revision;

            var list = view.FindControl<AnnotationListPanel>("AnnotationList")!;
            list.Show(view.EditorCore.Annotations, selected: null, canEdit: true);
            var rows = list.FindControl<StackPanel>("Rows")!;
            var row = Assert.Single(rows.Children.OfType<Border>());

            var pointer = new Avalonia.Input.Pointer(Avalonia.Input.Pointer.GetNextFreeId(), PointerType.Mouse, true);
            row.RaiseEvent(new PointerEventArgs(
                InputElement.PointerEnteredEvent,
                row,
                pointer,
                window,
                new Point(10, 10),
                0,
                new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.Other),
                KeyModifiers.None));

            var overlay = view.FindControl<AnnotationFeedbackOverlay>("FeedbackOverlay")!;
            Assert.False(overlay.IsHitTestVisible);
            Assert.Equal(rect.Id, list.HoveredAnnotationId);
            Assert.Equal(rect.Id, overlay.HoveredAnnotationId);
            Assert.False(overlay.HoveredIsSelected);
            Assert.Equal(revisionBefore, view.EditorCore.Revision);
            Assert.False(vm.IsDirty);
            Assert.Null(view.EditorCore.SelectedAnnotation);

            row.RaiseEvent(new PointerEventArgs(
                InputElement.PointerExitedEvent,
                row,
                pointer,
                window,
                new Point(10, 10),
                0,
                new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.Other),
                KeyModifiers.None));

            Assert.Null(list.HoveredAnnotationId);
            Assert.Null(overlay.HoveredAnnotationId);
            Assert.Equal(revisionBefore, view.EditorCore.Revision);
            Assert.False(vm.IsDirty);
        }
        finally
        {
            view.DisposeWorkspace();
            window.Close();
        }
    }

    [Fact]
    public void HiddenAnnotationDoesNotPreviewAndLockedVisibleAnnotationPreviews()
    {
        var hidden = new RectangleAnnotation
        {
            Id = Guid.NewGuid(),
            StartPoint = new SKPoint(10, 10),
            EndPoint = new SKPoint(40, 40),
            IsVisible = false
        };
        var lockedVisible = new RectangleAnnotation
        {
            Id = Guid.NewGuid(),
            StartPoint = new SKPoint(10, 10),
            EndPoint = new SKPoint(40, 40),
            IsVisible = true,
            IsLocked = true
        };
        var normalVisible = new RectangleAnnotation
        {
            Id = Guid.NewGuid(),
            StartPoint = new SKPoint(10, 10),
            EndPoint = new SKPoint(40, 40),
            IsVisible = true
        };

        Assert.False(AnnotationFeedbackOverlay.IsRenderableHover(hidden, isSelected: false));
        Assert.True(AnnotationFeedbackOverlay.IsRenderableHover(lockedVisible, isSelected: false));
        Assert.False(AnnotationFeedbackOverlay.IsRenderableHover(normalVisible, isSelected: true));
        Assert.True(AnnotationFeedbackOverlay.IsRenderableHover(normalVisible, isSelected: false));
    }

    [AvaloniaFact]
    public async Task ExpiredPulseClearsOverlayWithoutChangingAnnotation()
    {
        using var motion = new Infrastructure.MotionOverride(reduced: false);
        var (window, view, _) = CreateEditorHost(96, 64);
        try
        {
            var rect = new RectangleAnnotation
            {
                Id = Guid.NewGuid(),
                StartPoint = new SKPoint(16, 12),
                EndPoint = new SKPoint(64, 48)
            };
            view.EditorCore.AddAnnotation(rect);
            view.FocusAnnotationFeedback(rect, panIntoView: false);
            var overlay = view.FindControl<AnnotationFeedbackOverlay>("FeedbackOverlay")!;
            Assert.Equal(rect.Id, overlay.PulsedAnnotationId);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (overlay.IsPulseActive)
                await Task.Delay(20, timeout.Token);
            Assert.Null(overlay.PulsedAnnotationId);
            Assert.Same(rect, Assert.Single(view.EditorCore.Annotations));
        }
        finally
        {
            view.DisposeWorkspace();
            window.Close();
        }
    }

    [AvaloniaFact]
    public void OldFitRetryLeavesNewImageManualZoomIntact()
    {
        var vm = new MainViewModel();
        var view = new EditorView { DataContext = vm };
        var window = new Window { Width = 640, Height = 480, Content = view };
        try
        {
            // 首图没有可用视口，布局前排入 Render 重试。第二张图可立即完成适配。
            view.LoadBitmapIntoEditor(vm, new SKBitmap(96, 64), "/tmp/first.png");
            window.Show();
            window.UpdateLayout();
            view.LoadBitmapIntoEditor(vm, new SKBitmap(1280, 960), "/tmp/second.png");
            Assert.True(vm.Zoom < 1);
            vm.Zoom = 1.25;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(1.25, vm.Zoom);
        }
        finally
        {
            view.DisposeWorkspace();
            window.Close();
        }
    }

    [AvaloniaFact]
    public void PulseIsExcludedFromComposite()
    {
        var (window, view, _) = CreateEditorHost(96, 64);
        try
        {
            var rect = new RectangleAnnotation
            {
                Id = Guid.NewGuid(),
                StartPoint = new SKPoint(16, 12),
                EndPoint = new SKPoint(64, 48),
                StrokeColor = "#FF2233",
                StrokeWidth = 3
            };
            view.EditorCore.AddAnnotation(rect);

            PixelBuffer sourcePixels = PixelBridge.FromBitmap(view.EditorCore.SourceImage!);
            var snapshot = view.EditorCore.GetAnnotationsSnapshotForPersistence();

            PixelBuffer baselineComposite = view.CaptureDocumentComposite(sourcePixels, snapshot, CancellationToken.None);

            view.FocusAnnotationFeedback(rect, panIntoView: false);
            var overlay = view.FindControl<AnnotationFeedbackOverlay>("FeedbackOverlay")!;
            Assert.True(overlay.IsPulseActive);
            Assert.Equal(rect.Id, overlay.PulsedAnnotationId);

            PixelBuffer pulsedComposite = view.CaptureDocumentComposite(sourcePixels, snapshot, CancellationToken.None);

            Assert.Equal(baselineComposite.Width, pulsedComposite.Width);
            Assert.Equal(baselineComposite.Height, pulsedComposite.Height);
            Assert.Equal(baselineComposite.Stride, pulsedComposite.Stride);
            for (int y = 0; y < baselineComposite.Height; y++)
                Assert.True(baselineComposite.GetRow(y).SequenceEqual(pulsedComposite.GetRow(y)));
        }
        finally
        {
            view.DisposeWorkspace();
            window.Close();
        }
    }

    [Fact]
    public void PartialVisibilityPansMinimally()
    {
        // Viewport 400x300, extent 1000x800, current offset (100, 100), margin 24.
        // Rect extends beyond right edge (x: 320..420 -> right=420 > innerMax=376 -> deltaX = +44).
        // Rect extends beyond bottom edge (y: 250..310 -> bottom=310 > innerMax=276 -> deltaY = +34).
        Vector nextRightBottom = EditorZoomController.ComputePanOffsetForVisibleRect(
            new Rect(320, 250, 100, 60),
            new Size(400, 300),
            new Vector(100, 100),
            new Size(1000, 800),
            marginDip: 24);
        Assert.Equal(new Vector(144, 134), nextRightBottom);

        // Rect extends beyond left/top edge (x: -10..40 -> deltaX = -34; y: -5..40 -> deltaY = -29).
        Vector nextLeftTop = EditorZoomController.ComputePanOffsetForVisibleRect(
            new Rect(-10, -5, 50, 45),
            new Size(400, 300),
            new Vector(100, 100),
            new Size(1000, 800),
            marginDip: 24);
        Assert.Equal(new Vector(66, 71), nextLeftTop);

        // X is already fully visible within [0, 400] (10..60), only Y is clipped (-5..40).
        Vector nextTopOnly = EditorZoomController.ComputePanOffsetForVisibleRect(
            new Rect(10, -5, 50, 45),
            new Size(400, 300),
            new Vector(100, 100),
            new Size(1000, 800),
            marginDip: 24);
        Assert.Equal(new Vector(100, 71), nextTopOnly);
    }

    [Fact]
    public void FullyVisibleRectInsideMarginDoesNotPan()
    {
        Vector current = new(120, 80);
        Vector next = EditorZoomController.ComputePanOffsetForVisibleRect(
            new Rect(8, 40, 40, 30),
            new Size(300, 200),
            current,
            new Size(1000, 800),
            marginDip: 24);
        Assert.Equal(current, next);
    }

    [Fact]
    public void AlreadyVisibleRectDoesNotPan()
    {
        Vector current = new(120, 80);
        Vector next = EditorZoomController.ComputePanOffsetForVisibleRect(
            new Rect(40, 30, 100, 80),
            new Size(400, 300),
            current,
            new Size(1000, 800),
            marginDip: 24);
        Assert.Equal(current, next);
    }

    [AvaloniaFact]
    public void RevisionChangedFailureOnSliderPropertyEditPreservesUndoSnapshot()
    {
        var (window, view, vm) = CreateEditorHost(200, 160);
        try
        {
            var rect = new RectangleAnnotation
            {
                Id = Guid.NewGuid(),
                StartPoint = new SKPoint(20, 20),
                EndPoint = new SKPoint(80, 60),
                ShadowEnabled = true,
                ShadowBlurRadius = 6
            };
            view.EditorCore.RestoreAnnotations([rect], resetHistory: true);
            Dispatcher.UIThread.RunJobs();

            var list = view.FindControl<AnnotationListPanel>("AnnotationList")!;
            list.Show(view.EditorCore.Annotations, selected: null, canEdit: true);
            var rows = list.FindControl<StackPanel>("Rows")!;
            var row = Assert.Single(rows.Children.OfType<Border>());
            var selectButton = Assert.Single(((Grid)row.Child!).Children.OfType<Avalonia.Controls.Primitives.ToggleButton>());
            selectButton.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();

            void FailingSubscriber(long _) => throw new InvalidOperationException("slider subscriber boom");
            view.EditorCore.RevisionChanged += FailingSubscriber;
            try
            {
                Assert.Throws<InvalidOperationException>(() => vm.ShadowBlurRadius = 18);
            }
            finally
            {
                view.EditorCore.RevisionChanged -= FailingSubscriber;
            }

            var edited = Assert.Single(view.EditorCore.Annotations.OfType<RectangleAnnotation>());
            Assert.Equal(18, edited.ShadowBlurRadius);
            Assert.True(view.EditorCore.CanUndo);

            view.EditorCore.Undo();
            var restored = Assert.Single(view.EditorCore.Annotations.OfType<RectangleAnnotation>());
            Assert.Equal(6, restored.ShadowBlurRadius);
            Assert.Equal(200, view.EditorCore.SourceImage!.Width);
            Assert.Equal(160, view.EditorCore.SourceImage.Height);
        }
        finally
        {
            view.DisposeWorkspace();
            window.Close();
        }
    }

    [Fact]
    public void OversizedRectCentersWithoutExceedingScrollBounds()
    {
        // Rect 600x500 larger than viewport 400x300, center at (500, 450) in viewport coords.
        // Needed delta = (500 - 200, 450 - 150) = (300, 300); offset 100+300=400 clamped to maxX=600, maxY=500.
        Vector next = EditorZoomController.ComputePanOffsetForVisibleRect(
            new Rect(200, 200, 600, 500),
            new Size(400, 300),
            new Vector(100, 100),
            new Size(1000, 800),
            marginDip: 24);
        Assert.Equal(new Vector(400, 400), next);

        // Clamp when target exceeds max extent.
        Vector clamped = EditorZoomController.ComputePanOffsetForVisibleRect(
            new Rect(700, 600, 600, 500),
            new Size(400, 300),
            new Vector(100, 100),
            new Size(1000, 800),
            marginDip: 24);
        Assert.Equal(new Vector(600, 500), clamped);
    }

    [AvaloniaFact]
    public void ReducedMotionUsesStaticPulseWithoutAnimation()
    {
        bool? previous = MotionSettings.ReducedOverride;
        MotionSettings.ReducedOverride = true;
        var (window, view, _) = CreateEditorHost(160, 120);
        try
        {
            var rect = new RectangleAnnotation
            {
                Id = Guid.NewGuid(),
                StartPoint = new SKPoint(10, 10),
                EndPoint = new SKPoint(60, 50)
            };
            view.EditorCore.AddAnnotation(rect);

            view.FocusAnnotationFeedback(rect, panIntoView: false);
            var overlay = view.FindControl<AnnotationFeedbackOverlay>("FeedbackOverlay")!;
            Assert.True(overlay.IsPulseActive);
            Assert.False(overlay.IsPulseAnimating);
        }
        finally
        {
            MotionSettings.ReducedOverride = previous;
            view.DisposeWorkspace();
            window.Close();
        }
    }

    [AvaloniaFact]
    public void RapidConsecutiveSelectionAdvancesFeedbackGeneration()
    {
        var (window, view, _) = CreateEditorHost(200, 160);
        try
        {
            var first = new RectangleAnnotation
            {
                Id = Guid.NewGuid(),
                StartPoint = new SKPoint(10, 10),
                EndPoint = new SKPoint(50, 40)
            };
            var second = new RectangleAnnotation
            {
                Id = Guid.NewGuid(),
                StartPoint = new SKPoint(90, 80),
                EndPoint = new SKPoint(140, 120)
            };
            view.EditorCore.AddAnnotation(first);
            view.EditorCore.AddAnnotation(second);

            view.FocusAnnotationFeedback(first, panIntoView: false);
            long gen1 = view.FeedbackGeneration;
            view.FocusAnnotationFeedback(second, panIntoView: false);
            long gen2 = view.FeedbackGeneration;

            var overlay = view.FindControl<AnnotationFeedbackOverlay>("FeedbackOverlay")!;
            Assert.True(gen2 > gen1);
            Assert.Equal(second.Id, overlay.PulsedAnnotationId);
        }
        finally
        {
            view.DisposeWorkspace();
            window.Close();
        }
    }

    [Fact]
    public void EffectiveImageBoundsAccountsForRotationAndBalloonTail()
    {
        var rotated = new RectangleAnnotation
        {
            Id = Guid.NewGuid(),
            StartPoint = new SKPoint(100, 100),
            EndPoint = new SKPoint(200, 160),
            StrokeWidth = 0,
            RotationAngle = 45
        };
        Rect rotatedBounds = AnnotationFeedbackOverlay.GetEffectiveImageBounds(rotated);
        double expectedSpan = (100 + 60) * Math.Sqrt(0.5);
        Assert.InRange(rotatedBounds.Width, expectedSpan - 0.5, expectedSpan + 0.5);
        Assert.InRange(rotatedBounds.Height, expectedSpan - 0.5, expectedSpan + 0.5);

        var balloon = new SpeechBalloonAnnotation
        {
            Id = Guid.NewGuid(),
            StartPoint = new SKPoint(100, 100),
            EndPoint = new SKPoint(200, 160),
            TailEnabled = true
        };
        balloon.SetTailPoint(new SKPoint(260, 240));
        Rect balloonBounds = AnnotationFeedbackOverlay.GetEffectiveImageBounds(balloon);
        Assert.True(balloonBounds.Right >= 260);
        Assert.True(balloonBounds.Bottom >= 240);
    }

    [AvaloniaFact]
    public void AnnotationListExplainsEmptyAndDistinguishesRepeatedAndHiddenItems()
    {
        var (window, view, _) = CreateEditorHost(200, 160);
        try
        {
            var list = view.FindControl<AnnotationListPanel>("AnnotationList")!;
            list.Show([], null, true);
            Assert.True(list.FindControl<TextBlock>("EmptyHint")!.IsVisible);
            Assert.False(list.FindControl<TextBlock>("OrderHint")!.IsVisible);
            var first = new RectangleAnnotation { StartPoint = new SKPoint(0, 0), EndPoint = new SKPoint(20, 20) };
            var second = new RectangleAnnotation { StartPoint = new SKPoint(30, 30), EndPoint = new SKPoint(50, 50), IsVisible = false };
            list.Show([first, second], null, true);
            Assert.False(list.FindControl<TextBlock>("EmptyHint")!.IsVisible);
            Assert.True(list.FindControl<TextBlock>("OrderHint")!.IsVisible);
            var rows = list.FindControl<StackPanel>("Rows")!.Children.OfType<Border>().ToArray();
            var top = (ToggleButton)((Grid)rows[0].Child!).Children[1];
            var bottom = (ToggleButton)((Grid)rows[1].Child!).Children[1];
            Assert.Contains("第 1 项", ((TextBlock)top.Content!).Text);
            Assert.Contains(Strings.Review_AnnotationHidden, AutomationProperties.GetName(top));
            Assert.Contains("第 2 项", ((TextBlock)bottom.Content!).Text);
            Assert.True(((TextBlock)top.Content!).Opacity < ((TextBlock)bottom.Content!).Opacity);
            Assert.Equal(1, rows[0].Opacity);
        }
        finally
        {
            view.DisposeWorkspace();
            window.Close();
        }
    }

    [AvaloniaFact]
    public void ShortEditorToolRailShowsScrollIndicatorsScrollsToActiveToolAndExposesAcceleratorKeys()
    {
        var (window, view, vm) = CreateEditorHost(200, 160);
        try
        {
            window.Height = 260;
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();

            var toolbar = Assert.Single(view.GetVisualDescendants().OfType<AnnotationToolbar>());
            var scroller = toolbar.FindControl<ScrollViewer>("ToolRailScrollViewer")!;
            var upIndicator = toolbar.GetVisualDescendants().OfType<Button>()
                .Single(button => button.Name == "ToolRailScrollUpIndicator");
            var downIndicator = toolbar.GetVisualDescendants().OfType<Button>()
                .Single(button => button.Name == "ToolRailScrollDownIndicator");

            Assert.True(scroller.Extent.Height > scroller.Viewport.Height);
            Assert.True(upIndicator.IsVisible);
            Assert.True(downIndicator.IsVisible);
            Assert.False(upIndicator.IsEnabled);
            Assert.True(downIndicator.IsEnabled);
            double beforeScroll = scroller.Offset.Y;
            downIndicator.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Assert.True(scroller.Offset.Y > beforeScroll);
            upIndicator.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));

            // 每个工具按钮均向读屏暴露对应快捷键。
            var buttons = toolbar.FindControl<ItemsControl>("ToolRail")!
                .GetVisualDescendants().OfType<ToggleButton>().ToArray();
            Assert.NotEmpty(buttons);
            foreach (var button in buttons)
            {
                var item = Assert.IsType<AnnotationToolItem>(button.DataContext);
                Assert.Equal(item.Hotkey.ToString(), AutomationProperties.GetAcceleratorKey(button));
                Assert.Contains(item.Hotkey.ToString(), item.ToolTipTitle);
            }

            // 通过快捷键/模型切换到最末工具时，工具栏自动滚至可见且上方指示灯出现。
            vm.SelectToolCommand.Execute(EditorTool.Magnify);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();

            var magnify = Assert.Single(buttons, button => button.Tag is EditorTool.Magnify);
            var inScroller = magnify.TranslatePoint(default, scroller);
            Assert.NotNull(inScroller);
            Assert.True(inScroller.Value.Y >= -1 && inScroller.Value.Y + magnify.Bounds.Height <= scroller.Viewport.Height + 1);
            Assert.True(upIndicator.IsVisible);
        }
        finally
        {
            view.DisposeWorkspace();
            window.Close();
        }
    }

    [AvaloniaFact]
    public void ShortEditorToolRailKeyboardHotkeysScrollTopAndBottomAndUpdateIndicators()
    {
        var (window, view, vm) = CreateEditorHost(200, 160);
        try
        {
            window.Height = 260;
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();

            var toolbar = Assert.Single(view.GetVisualDescendants().OfType<AnnotationToolbar>());
            var scroller = toolbar.FindControl<ScrollViewer>("ToolRailScrollViewer")!;
            var buttons = toolbar.FindControl<ItemsControl>("ToolRail")!
                .GetVisualDescendants().OfType<ToggleButton>().ToArray();
            var upIndicator = toolbar.GetVisualDescendants().OfType<Button>()
                .Single(button => button.Name == "ToolRailScrollUpIndicator");
            var downIndicator = toolbar.GetVisualDescendants().OfType<Button>()
                .Single(button => button.Name == "ToolRailScrollDownIndicator");
            var selectButton = Assert.Single(buttons, button => button.Tag is EditorTool.Select);
            var magnifyButton = Assert.Single(buttons, button => button.Tag is EditorTool.Magnify);

            Assert.True(scroller.Extent.Height > scroller.Viewport.Height);
            Assert.True(selectButton.Focus(NavigationMethod.Tab));
            Dispatcher.UIThread.RunJobs();

            // 真实键盘快捷键切换到最末工具（M：放大镜），工具栏滚至底部可见且仅显示上指示。
            window.KeyPress(Key.M, RawInputModifiers.None, PhysicalKey.M, "m");
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(EditorTool.Magnify, vm.ActiveTool);
            var magnifyInScroller = magnifyButton.TranslatePoint(default, scroller);
            Assert.NotNull(magnifyInScroller);
            Assert.True(magnifyInScroller.Value.Y >= -1 &&
                        magnifyInScroller.Value.Y + magnifyButton.Bounds.Height <= scroller.Viewport.Height + 1);
            Assert.True(upIndicator.IsVisible);
            Assert.False(downIndicator.IsEnabled);

            // 真实键盘快捷键切回首个工具（V：选择），工具栏滚回顶部可见且仅显示下指示。
            window.KeyPress(Key.V, RawInputModifiers.None, PhysicalKey.V, "v");
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(EditorTool.Select, vm.ActiveTool);
            var selectInScroller = selectButton.TranslatePoint(default, scroller);
            Assert.NotNull(selectInScroller);
            Assert.True(selectInScroller.Value.Y >= -1 &&
                        selectInScroller.Value.Y + selectButton.Bounds.Height <= scroller.Viewport.Height + 1);
            Assert.False(upIndicator.IsEnabled);
            Assert.True(downIndicator.IsVisible);

            // 键盘 Tab 顺序可穿越工具按钮并把后续被遮挡的按钮带入视口。
            Assert.True(selectButton.Focus(NavigationMethod.Tab));
            for (int i = 1; i < buttons.Length; i++)
            {
                window.KeyPress(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, "\t");
                Dispatcher.UIThread.RunJobs();
            }
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            Assert.True(magnifyButton.IsFocused);
            var lastInScroller = magnifyButton.TranslatePoint(default, scroller);
            Assert.NotNull(lastInScroller);
            Assert.True(lastInScroller.Value.Y >= -1 &&
                        lastInScroller.Value.Y + magnifyButton.Bounds.Height <= scroller.Viewport.Height + 1);
        }
        finally
        {
            view.DisposeWorkspace();
            window.Close();
        }
    }

    [AvaloniaFact]
    public void AnnotationListRowAndActionButtonsExposeOrderAndObjectAccessibleNames()
    {
        var (window, view, _) = CreateEditorHost(200, 160);
        try
        {
            var bottomRect = new RectangleAnnotation
            {
                Id = Guid.NewGuid(),
                StartPoint = new SKPoint(10, 10),
                EndPoint = new SKPoint(60, 40)
            };
            var topText = new TextAnnotation
            {
                Id = Guid.NewGuid(),
                Text = "门诊标题",
                StartPoint = new SKPoint(20, 20),
                EndPoint = new SKPoint(120, 50)
            };
            view.EditorCore.AddAnnotation(bottomRect);
            view.EditorCore.AddAnnotation(topText);

            var list = view.FindControl<AnnotationListPanel>("AnnotationList")!;
            list.Show(view.EditorCore.Annotations, selected: topText.Id, canEdit: true);
            var rows = list.FindControl<StackPanel>("Rows")!.Children.OfType<Border>().ToArray();
            Assert.Equal(2, rows.Length);

            var topGrid = Assert.IsType<Grid>(rows[0].Child);
            var topGrip = Assert.IsType<Border>(topGrid.Children[0]);
            var topSelect = Assert.IsType<ToggleButton>(topGrid.Children[1]);
            var topHide = Assert.IsType<Button>(topGrid.Children[2]);
            var topLock = Assert.IsType<Button>(topGrid.Children[3]);
            var topDelete = Assert.IsType<Button>(topGrid.Children[4]);

            string topLabel = $"{Strings.ToolbarCustomizationItemViewModel_Text} · 门诊标题";
            Assert.Equal(string.Format(CultureInfo.CurrentCulture, HeAnnotationListItemAccessibleFormat, 1, 2, topLabel), AutomationProperties.GetName(topSelect));
            Assert.Equal(string.Format(CultureInfo.CurrentCulture, HeAnnotationListGripAccessibleFormat, 1, topLabel), AutomationProperties.GetName(topGrip));
            Assert.Equal(Strings.AnnotationList_Hide, ToolTip.GetTip(topHide));
            Assert.Equal(string.Format(CultureInfo.CurrentCulture, HeAnnotationListActionAccessibleFormat, Strings.AnnotationList_Hide, 1, topLabel),
                AutomationProperties.GetName(topHide));
            Assert.Equal(Strings.AnnotationList_Lock, ToolTip.GetTip(topLock));
            Assert.Equal(string.Format(CultureInfo.CurrentCulture, HeAnnotationListActionAccessibleFormat, Strings.AnnotationList_Lock, 1, topLabel),
                AutomationProperties.GetName(topLock));
            Assert.Equal(Strings.AnnotationList_Delete, ToolTip.GetTip(topDelete));
            Assert.Equal(string.Format(CultureInfo.CurrentCulture, HeAnnotationListActionAccessibleFormat, Strings.AnnotationList_Delete, 1, topLabel),
                AutomationProperties.GetName(topDelete));

            var bottomGrid = Assert.IsType<Grid>(rows[1].Child);
            var bottomSelect = Assert.IsType<ToggleButton>(bottomGrid.Children[1]);
            Assert.Contains("第 2/2 项", AutomationProperties.GetName(bottomSelect));
            Assert.Contains(Strings.ToolbarCustomizationItemViewModel_Rectangle, AutomationProperties.GetName(bottomSelect));
        }
        finally
        {
            view.DisposeWorkspace();
            window.Close();
        }
    }

    private static (Window Window, EditorView View, MainViewModel ViewModel) CreateEditorHost(int width, int height)
    {
        var vm = new MainViewModel();
        var view = new EditorView { DataContext = vm, UseBuiltInToolbars = true };
        var window = new Window { Width = 640, Height = 480, Content = view };
        window.Show();

        var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Opaque));
        bitmap.Erase(SKColors.White);
        view.LoadBitmapIntoEditor(vm, bitmap, "/tmp/feedback-test.png");
        Dispatcher.UIThread.RunJobs();
        return (window, view, vm);
    }
}
