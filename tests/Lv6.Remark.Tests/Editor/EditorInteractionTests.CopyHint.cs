using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lv6.Remark.Core.Annotations;
using Lv6.Remark.Core.Editor;
using Lv6.Remark.Hosting;
using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.Controls;
using Lv6.Remark.Presentation.Views;
using SkiaSharp;
using Xunit;

namespace Lv6.Remark.Tests.Editor;

/// <summary>底部提示条的 Ctrl+C 说明与按键处理保持同一判断：按当前会复制的内容改写，复制不了时收起。</summary>
public sealed partial class EditorInteractionTests
{
    [AvaloniaFact]
    public void CopyHintTracksWhatCtrlCWouldCopy()
    {
        using var editor = new EditorFixture();
        var hints = editor.View.ShortcutHintsForTest;
        editor.LoadAnnotations(EditorCoreTests.Rectangle(SKColors.Red));

        // 打开了图片、没有选中标注：Ctrl+C 复制成图；其它提示不受影响。
        Assert.Equal(Strings.Shortcut_HintCopyImage, HintLabel(hints, "Ctrl+C"));
        Assert.Equal(Strings.Shortcut_HintSave, HintLabel(hints, "Ctrl+S"));

        editor.Vm.ActiveTool = EditorTool.Select;
        editor.Click(24, 25);
        Assert.True(editor.Vm.HasSelectedAnnotation);
        Assert.Equal(Strings.Shortcut_HintCopyAnnotation, HintLabel(hints, "Ctrl+C"));

        editor.Window.KeyPress(Key.Delete, RawInputModifiers.None, PhysicalKey.Delete, "");
        Dispatcher.UIThread.RunJobs();
        Assert.False(editor.Vm.HasSelectedAnnotation);
        Assert.Equal(Strings.Shortcut_HintCopyImage, HintLabel(hints, "Ctrl+C"));

        // 只读文档里即使选中了标注，Ctrl+C 也只复制成图。
        editor.Window.KeyPress(Key.Z, RawInputModifiers.Control, PhysicalKey.Z, "z");
        Dispatcher.UIThread.RunJobs();
        Assert.True(editor.Vm.HasSelectedAnnotation);
        editor.Vm.SetDocumentReadOnly(true);
        Assert.Equal(Strings.Shortcut_HintCopyImage, HintLabel(hints, "Ctrl+C"));

        editor.Vm.SetDocumentReadOnly(false);
        Assert.Equal(Strings.Shortcut_HintCopyAnnotation, HintLabel(hints, "Ctrl+C"));
    }

    [AvaloniaFact]
    public void CopyHintStaysHiddenWhileThereIsNothingToCopy()
    {
        var window = new EditorWindow(new ImageEditorOptions());
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var hints = Assert.IsType<EditorView>(window.FindControl<EditorView>("EditorViewControl")).ShortcutHintsForTest;

            // 没有图片时两个复制命令都不可用，提示条不显示会落空的 Ctrl+C。
            Assert.DoesNotContain("Ctrl+C", hints.GetVisibleGestures());
            Assert.Equal(Strings.Shortcut_HintSave, HintLabel(hints, "Ctrl+S"));

            window.LoadImage(EditorCoreTests.CreateSource());
            Dispatcher.UIThread.RunJobs();
            Assert.Contains("Ctrl+C", hints.GetVisibleGestures());
            Assert.Equal(Strings.Shortcut_HintCopyImage, HintLabel(hints, "Ctrl+C"));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void CopyHintHidesWhenTextInputOwnsTheShortcut()
    {
        using var editor = new EditorFixture();
        editor.LoadAnnotations(new NumberAnnotation { Number = 2, StartPoint = new(23, 24) });
        editor.Vm.ActiveTool = EditorTool.Select;
        editor.Click(23, 24);
        var spinner = Assert.Single(editor.View.GetVisualDescendants().OfType<NumberInput>(), input => !input.IsNextNumber);
        var input = Assert.Single(spinner.GetVisualDescendants().OfType<TextBox>());
        Assert.True(input.Focus());
        Dispatcher.UIThread.RunJobs();
        Assert.DoesNotContain("Ctrl+C", editor.View.ShortcutHintsForTest.GetVisibleGestures());
        Assert.True(editor.View.Focus());
        Dispatcher.UIThread.RunJobs();
        Assert.Contains("Ctrl+C", editor.View.ShortcutHintsForTest.GetVisibleGestures());
    }

    private static string HintLabel(ShortcutHintBar bar, string gesture) =>
        bar.GetVisualDescendants().OfType<StackPanel>()
            .Single(panel => panel.Children.OfType<TextBlock>().Any(text => text.Text == gesture))
            .Children.OfType<TextBlock>()
            .Single(text => text.Classes.Contains("shortcut-desc-text")).Text!;
}
