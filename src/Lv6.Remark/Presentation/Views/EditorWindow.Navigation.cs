using System.Text;
using System.Globalization;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Lv6.Remark.Core.Persistence;
using Lv6.Remark.Hosting;
using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Presentation.ViewModels;

namespace Lv6.Remark.Presentation.Views;

public partial class EditorWindow
{
    private static readonly CompositeFormat WorkflowQueueProgressFormat = CompositeFormat.Parse(Strings.Workflow_QueueProgressFormat);
    private static readonly CompositeFormat WorkflowQueueProgressAnnouncementFormat = CompositeFormat.Parse(Strings.Workflow_QueueProgressAnnouncementFormat);

    private Func<NavigationReason, string?, Task>? _navigationRequested;
    private Func<string, Task>? _importMtifRequested;
    private bool _closePending;
    private bool _canNavigatePrevious;
    private bool _canNavigateNext;
    private EditorSession? _activeDocument;
    private string? _documentNotice;

    /// <summary>退出筛选结果队列：只恢复当前文档所属目录的普通导航，不经过文档切换闸门，文档、脏状态与撤销栈都不动（D154）。</summary>
    internal event EventHandler? FilterQueueExitRequested;

    /// <summary>Configures the handler used when a single local <c>.mtif</c> file is dropped onto the editor window.</summary>
    internal void ConfigureMtifDrop(Func<string, Task> importMtif)
    {
        ArgumentNullException.ThrowIfNull(importMtif);
        _importMtifRequested = importMtif;
    }

    /// <summary>设置应用的文档导航和窗体动作入口。</summary>
    public void ConfigureNavigation(Func<NavigationReason, string?, Task> request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_navigationRequested is null)
        {
            _viewModel.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(MainViewModel.IsDirty))
                {
                    UpdateNavigationTitle();
                }
            };
            AddHandler(KeyDownEvent, OnNavigationKey, RoutingStrategies.Tunnel);
            AddHandler(PointerPressedEvent, OnNavigationPointer, RoutingStrategies.Tunnel);
            DragDrop.SetAllowDrop(this, true);
            EditorViewControl.ConfigureWindowFileRouting(path => _navigationRequested!(NavigationReason.OpenFile, path));
            AddHandler(DragDrop.DragOverEvent, OnEditorDragOver);
            AddHandler(DragDrop.DropEvent, OnEditorDrop);
        }

        _navigationRequested = request;
        NavigationBar.IsVisible = true;
        NavigationStatusBar.IsVisible = true;
    }

    /// <summary>更新上一张和下一张图片的可导航状态；筛选结果队列激活时上一张/下一张沿队列推进（D154）。</summary>
    public void SetNavigationAvailability(bool previous, bool next)
    {
        _canNavigatePrevious = previous;
        _canNavigateNext = next;
        QueuePreviousButton.IsEnabled = previous;
        QueueNextButton.IsEnabled = next;
    }

    /// <summary>
    /// 显示或隐藏筛选结果队列的进度与出口（D154）。队列激活时编辑状态栏显示队列上一张、下一张、
    /// 「筛选结果 n / N」与退出队列，读屏可获知位置与范围；队列按钮与 Ctrl+←/→、鼠标侧键共用
    /// <see cref="RequestDirectionAsync"/>，可导航状态仍由 <see cref="SetNavigationAvailability"/> 决定。
    /// </summary>
    public void SetFilterQueue((int Position, int Count)? progress)
    {
        QueueStatusBar.IsVisible = progress is not null;
        if (progress is not { } current)
        {
            return;
        }

        QueueProgress.Text = string.Format(CultureInfo.CurrentCulture, WorkflowQueueProgressFormat,
            current.Position, current.Count);
        AutomationProperties.SetName(QueueProgress, string.Format(CultureInfo.CurrentCulture,
            WorkflowQueueProgressAnnouncementFormat, current.Position, current.Count));
    }

    internal bool IsFilterQueueVisible => QueueStatusBar.IsVisible;

    internal string FilterQueueProgressText => QueueProgress.Text ?? string.Empty;

    internal string FilterQueueProgressName => AutomationProperties.GetName(QueueProgress) ?? string.Empty;

    internal bool IsQueueExitEnabled => QueueExitButton.IsEnabled;

    internal bool IsQueuePreviousEnabled => QueuePreviousButton.IsEnabled;

    internal bool IsQueueNextEnabled => QueueNextButton.IsEnabled;

    /// <summary>按当前编辑会话刷新文件名、脏状态和只读状态。</summary>
    public void SetActiveDocument(EditorSession? session)
    {
        _activeDocument = session;
        _viewModel.SetDocumentState(session);
        UpdateNavigationTitle();
    }

    private void UpdateNavigationTitle()
    {
        if (_activeDocument is not { } document)
        {
            _viewModel.WindowTitle = ProductInfo.NameWithVersion;
            return;
        }

        string name = Path.GetFileName(document.Path);
        if (document.FlatReadOnly)
        {
            name += Strings.EditorWindow_ReadOnlySuffix;
        }
        else if (document.IsDirty || _viewModel.IsDirty)
        {
            name = $"* {name}";
        }
        _viewModel.WindowTitle = ProductInfo.WindowTitle(name);
    }

    /// <summary>在编辑状态栏报告切换失败或当前文件状态。</summary>
    public void ReportNavigationStatus(string? message) => NavigationStatus.Text =
        _documentNotice is null ? message : message is null ? _documentNotice : $"{_documentNotice} · {message}";

    internal void SetDocumentNotice(string? notice)
    {
        _documentNotice = notice;
        ReportNavigationStatus(null);
    }

    /// <summary>经过文档切换闸门后允许窗口最终关闭。</summary>
    public void CloseAfterApproval()
    {
        _allowClose = true;
        Close();
    }

    /// <summary>返回浏览时清掉原文档并保留可复用的编辑窗口。</summary>
    public void ResetDocument()
    {
        SetDocumentNotice(null);
        EditorViewControl.ResetNavigationDocument(_viewModel);
    }

    /// <summary>编辑画布取得键盘焦点。</summary>
    public void FocusCanvas() => EditorViewControl.Focus();

    internal MainViewModel Model => _viewModel;
    internal EditorView Workspace => EditorViewControl;

    internal event EventHandler BatchConversionRequested
    {
        add => Workspace.BatchConversionRequested += value;
        remove => Workspace.BatchConversionRequested -= value;
    }

    private async Task RequestClosingAsync()
    {
        if (_closePending || _navigationRequested is null)
        {
            return;
        }

        _closePending = true;
        try
        {
            await _navigationRequested(NavigationReason.CloseEditor, null);
        }
        finally
        {
            _closePending = false;
        }
    }

    private Task RequestDirectionAsync(NavigationReason direction) =>
        _navigationRequested is { } navigate && (direction == NavigationReason.Previous
            ? _canNavigatePrevious : _canNavigateNext)
            ? navigate(direction, null) : Task.CompletedTask;

    private Task RunUiActionAsync(Func<Task> action) =>
        UiAction.RunAsync(action, nameof(EditorWindow), ReportNavigationStatus);

    // 队列上一张／下一张与键盘、鼠标侧键走同一条导航请求；可导航状态由宿主按队列位置刷新，首尾不发请求（D154）。
    private void OnQueuePrevious(object? sender, RoutedEventArgs e) =>
        _ = RunUiActionAsync(() => RequestDirectionAsync(NavigationReason.Previous));

    private void OnQueueNext(object? sender, RoutedEventArgs e) =>
        _ = RunUiActionAsync(() => RequestDirectionAsync(NavigationReason.Next));

    // 退出队列不经过文档切换闸门：宿主只恢复当前文件所属目录的普通导航，文档、脏状态与撤销栈都不动（D154）。
    private void OnQueueExit(object? sender, RoutedEventArgs e) => _ = RunUiActionAsync(() =>
    {
        FilterQueueExitRequested?.Invoke(this, EventArgs.Empty);
        return Task.CompletedTask;
    });

    private void OnReturnToBrowser(object? sender, RoutedEventArgs e) => _ = RunUiActionAsync(async () =>
    {
        if (_navigationRequested is { } navigate)
        {
            await navigate(NavigationReason.ReturnToBrowser, null);
        }
    });

    private void OnNavigationKey(object? sender, KeyEventArgs e) => _ = RunUiActionAsync(async () =>
    {
        var focused = FocusManager?.GetFocusedElement();
        if (!EditorViewControl.CanRouteWindowInput(focused) || _navigationRequested is not { } navigate)
        {
            return;
        }

        if (EditorView.ReadNavigationKey(e.Key, e.KeyModifiers) is { } direction &&
            EditorViewControl.HasCanvasFocus(focused))
        {
            e.Handled = true;
            await RequestDirectionAsync(direction);
        }
        else if (e.KeyModifiers == KeyModifiers.None && e.Key == Key.F5)
        {
            e.Handled = true;
            await navigate(NavigationReason.RefreshFolder, null);
        }
        else if (e.KeyModifiers == KeyModifiers.Control && e.Key is Key.D0 or Key.NumPad0 or Key.D1 or Key.NumPad1)
        {
            e.Handled = true;
            var zoom = e.Key is Key.D0 or Key.NumPad0 ? _viewModel.ZoomToFitCommand : _viewModel.ResetZoomCommand;
            if (zoom.CanExecute(null))
            {
                zoom.Execute(null);
            }
        }
    });

    private void OnNavigationPointer(object? sender, PointerPressedEventArgs e) => _ = RunUiActionAsync(async () =>
    {
        if (_viewModel.IsModalOpen)
        {
            return;
        }

        var kind = e.GetCurrentPoint(this).Properties.PointerUpdateKind;
        if (kind is PointerUpdateKind.XButton1Pressed or PointerUpdateKind.XButton2Pressed)
        {
            e.Handled = true;
            await RequestDirectionAsync(kind == PointerUpdateKind.XButton1Pressed
                ? NavigationReason.Previous : NavigationReason.Next);
        }
    });

    private enum EditorDropKind
    {
        MtifImport,
        MtifRejected,
        OpenFolder,
        StandardDrop
    }

    private static bool IsMtifFileItem(IStorageItem item) =>
        item is not IStorageFolder && MtifFormat.IsMtifPath(item.Name);

    /// <summary>
    /// Classifies drag-drop items identically for DragOver and Drop.
    /// Folders are distinguished before checking extensions so directories named "archive.mtif"
    /// continue to route to OpenFolder.
    /// </summary>
    private static (EditorDropKind Kind, string? Path, string? RejectionMessage) ClassifyDropItems(IStorageItem[]? items)
    {
        if (items is not { Length: > 0 })
            return (EditorDropKind.StandardDrop, null, null);

        if (items.Any(IsMtifFileItem))
        {
            if (items.Length > 1)
            {
                bool allMtifFiles = items.All(IsMtifFileItem);
                return (EditorDropKind.MtifRejected, null,
                    allMtifFiles ? Strings.Mtif_SingleFileOnly : Strings.Mtif_MixedDropRejected);
            }

            if (items[0].TryGetLocalPath() is not { Length: > 0 } path || !MtifFormat.IsMtifPath(path))
                return (EditorDropKind.MtifRejected, null, Strings.Mtif_LocalFileOnly);

            return (EditorDropKind.MtifImport, path, null);
        }

        if (items.Length == 1 && items[0].TryGetLocalPath() is { } singlePath)
        {
            return items[0] is IStorageFolder
                ? (EditorDropKind.OpenFolder, singlePath, null)
                : (EditorDropKind.StandardDrop, singlePath, null);
        }

        return (EditorDropKind.StandardDrop, null, null);
    }

    private void OnEditorDragOver(object? sender, DragEventArgs e)
    {
        if (_viewModel.IsModalOpen || !e.DataTransfer.Formats.Contains(DataFormat.File))
        {
            e.DragEffects = DragDropEffects.None;
            e.Handled = true;
            return;
        }

        var items = e.DataTransfer.TryGetFiles();
        var classification = ClassifyDropItems(items);
        e.DragEffects = classification.Kind switch
        {
            EditorDropKind.MtifRejected => DragDropEffects.None,
            EditorDropKind.MtifImport => _viewModel.HasPreviewImage && !_viewModel.IsDocumentReadOnly
                ? DragDropEffects.Copy
                : DragDropEffects.None,
            _ => DragDropEffects.Copy
        };
        e.Handled = true;
    }

    private void OnEditorDrop(object? sender, DragEventArgs e)
    {
        if (!e.DataTransfer.Formats.Contains(DataFormat.File))
        {
            return;
        }

        e.Handled = true;
        // Extract drop items synchronously before any async continuation.
        var items = e.DataTransfer.TryGetFiles();
        if (_viewModel.IsModalOpen)
        {
            return;
        }

        var classification = ClassifyDropItems(items);
        switch (classification.Kind)
        {
            case EditorDropKind.MtifRejected:
                ReportMtifDropRejection(classification.RejectionMessage!);
                return;
            case EditorDropKind.MtifImport:
                HandleMtifImportDrop(classification.Path!);
                return;
            default:
                _ = RunUiActionAsync(async () =>
                {
                    if (_navigationRequested is not { } navigate)
                    {
                        return;
                    }

                    NavigationReason reason = classification.Kind == EditorDropKind.OpenFolder
                        ? NavigationReason.OpenFolder
                        : NavigationReason.Drop;
                    await navigate(reason, classification.Path);
                });
                return;
        }
    }

    private void HandleMtifImportDrop(string path)
    {
        if (!_viewModel.HasPreviewImage)
        {
            ReportMtifDropRejection(Strings.Mtif_OpenImageFirst);
            return;
        }

        if (_viewModel.IsDocumentReadOnly)
        {
            ReportMtifDropRejection(Strings.Mtif_ReadOnly);
            return;
        }

        if (_importMtifRequested is not { } importMtif)
        {
            ReportMtifDropRejection(Strings.Mtif_OpenImageFirst);
            return;
        }

        _ = RunUiActionAsync(() => importMtif(path));
    }

    private void ReportMtifDropRejection(string message)
    {
        ReportNavigationStatus(message);
        _viewModel.ShowNotification(message);
    }
}
