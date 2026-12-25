using System.Globalization;
using System.Reflection;
using System.Text;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Lv6.Remark.App;
using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.Controls;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Presentation.ViewModels;
using Lv6.Remark.Presentation.Views;
using Lv6.Remark.Tests.Editor;
using SkiaSharp;
using Xunit;

namespace Lv6.Remark.Tests.Browser;

public sealed partial class BrowserTransferInputTests
{
    public enum MatrixStartState
    {
        EmptyDetails,
        ValidA,
        WithdrawnVisiblePaste,
        WithdrawnEditorReturn
    }

    public enum MatrixPausePoint
    {
        Idle,
        PreEnum,
        PostEnum,
        FollowUpPostEnum
    }

    public enum MatrixStimulus
    {
        NavMissingC,
        NavValidC,
        NavValidA,
        ManualF5,
        SortHeaderSize,
        SortDisplayOptions,
        ItemEnter,
        ItemDelete,
        ItemArrowMove,
        HostReloadA,
        HostReloadOther,
        LayoutRebuildThumbSize,
        SuspendResume,
        HideShow,
        LateRecoveryUnlessNavigated,
        NonIoException,
        CloseWindow
    }

    public enum MatrixReleaseOrder
    {
        StimulusThenRelease,
        ReleaseThenStimulus
    }

    /// <summary>
    /// R14 不变量监视器（INV-1..INV-7）：挂载在浏览窗与会话事件上，在每次状态变更、每次输入刺激后、
    /// 每次回调放行后及空闲收敛后自动校验提交排序、撤行隔离、选中归属、因果新鲜度、唯一所有权、等待者与树收敛。
    /// </summary>
    private sealed class BrowserInvariantMonitor : IDisposable
    {
        private static readonly CompositeFormat FolderUnreadableFormat = CompositeFormat.Parse(Strings.Browser_FolderUnreadable);
        private readonly BrowserWindow _window;
        private readonly ImageSessionService _session;
        private readonly ListBox _rows;
        private readonly DirectoryTree _tree;
        private readonly Image _previewImage;
        private readonly TextBlock _selectionStatus;
        private readonly TextBlock _statusText;
        private readonly Dictionary<long, ReadInfo> _readInfos = [];
        private readonly List<(long Epoch, string Directory, IReadOnlyList<string> ExpectedFiles)> _freshDemands = [];
        private readonly List<(Task<bool> Task, CancellationToken Ct)> _refreshWaiters = [];
        private readonly List<Task<bool>> _operationTasks = [];
        private readonly List<Task> _transferWaitTasks = [];
        private readonly List<string> _violations = [];
        private readonly HashSet<string> _allowNonConvergedSortDirs = new(ImageSessionService.PathComparer);

        private sealed record ReadInfo(long Id, string Directory, FolderReadKind Kind, string StartDir, long StartNavGen);

        private long _lastGeneration;
        private long _lastNavGeneration;
        private string? _latestReadDir;
        private long? _activeSwitchingReadId;
        private DirectoryTreeItem? _treeRootDuringSwitchingRead;
        private int _nonOwnerExitCount;
        private bool _disposed;

        public BrowserInvariantMonitor(R12Fixture f)
            : this(f.Window, f.Session, f.Rows, f.Tree,
                f.Window.FindControl<Image>("PreviewImage")!,
                f.Window.FindControl<TextBlock>("SelectionStatus")!,
                f.StatusText)
        {
        }

        public BrowserInvariantMonitor(BrowserWindow window, ImageSessionService session)
            : this(window, session,
                window.FindControl<ListBox>("ThumbnailRows")!,
                window.FindControl<DirectoryTree>("Folders")!,
                window.FindControl<Image>("PreviewImage")!,
                window.FindControl<TextBlock>("SelectionStatus")!,
                window.FindControl<TextBlock>("StatusText")!)
        {
        }

        private BrowserInvariantMonitor(
            BrowserWindow window,
            ImageSessionService session,
            ListBox rows,
            DirectoryTree tree,
            Image previewImage,
            TextBlock selectionStatus,
            TextBlock statusText)
        {
            _window = window;
            _session = session;
            _rows = rows;
            _tree = tree;
            _previewImage = previewImage;
            _selectionStatus = selectionStatus;
            _statusText = statusText;

            _lastGeneration = _session.Folder.Generation;
            _lastNavGeneration = _window.NavigationGeneration;

            _session.Changed += OnSessionChanged;
            _window.TileSelectionChanged += OnTileSelectionChanged;
            _window.FolderReadStartedForTest += OnReadStarted;
            _window.FolderReadStartedKindForTest += OnReadStartedKind;
            _window.FolderReadExitedForTest += OnReadExited;
            _window.DeleteDispatchedForTest += OnDeleteDispatched;
            _window.FullscreenDispatchedForTest += OnFullscreenDispatched;
        }

        public int NonOwnerExitCount => _nonOwnerExitCount;

        public void WatchRefreshWaiter(Task<bool> waiter, CancellationToken ct = default)
        {
            _refreshWaiters.Add((waiter, ct));
            _operationTasks.Add(waiter);
        }

        public void WatchOperation(Task<bool> operation) => _operationTasks.Add(operation);

        public void WatchTransferWait(Task transferTask) => _transferWaitTasks.Add(transferTask);

        public void AllowFailedSuppressionOn(string directory) => _allowNonConvergedSortDirs.Add(directory);

        public void RecordActualFreshDemand(string directory, params string[] expectedFiles)
        {
            long req = _window.GetRequiredEpochForTest(directory);
            Assert.True(req > 0, $"协调器未对 {directory} 登记任何新鲜度需求时钟。");
            _freshDemands.Add((req, directory, expectedFiles));
        }

        public void RecordFreshDemand(long epoch, string directory, params string[] expectedFiles) =>
            _freshDemands.Add((epoch, directory, expectedFiles));

        public void RecordDispatchCheck(string path, string operation)
        {
            if (!_window.CanDisplayCommittedListingForTest)
            {
                _violations.Add($"{operation}: 当前不可展示列表，禁止派发 {path}");
                return;
            }
            if (_session.Folder.Generation != _window.PublishedListingForTest.Generation)
            {
                _violations.Add($"{operation}: 发布代次({_window.PublishedListingForTest.Generation})与会话({_session.Folder.Generation})不一致");
                return;
            }
            if (!_session.Folder.SortedPaths.Contains(path, ImageSessionService.PathComparer))
            {
                _violations.Add($"{operation}: 派发路径 {path} 不属于当前已提交文件列表");
            }
        }

        public void AssertNoViolations() =>
            Assert.Empty(_violations);

        public void CheckInstant(string phase)
        {
            AssertNoViolations();

            // INV-5: 代次与导航代次单调不减；非拥有者回调不得提交新目录代数。
            Assert.True(_session.Folder.Generation >= _lastGeneration,
                $"{phase}: 会话代数回退 {_lastGeneration} -> {_session.Folder.Generation}");
            if (_session.Folder.Generation > _lastGeneration && _session.Folder.Directory.Length > 0)
            {
                Assert.True(_window.HasActiveFolderRead && _latestReadDir is not null &&
                            R13SameDir(_latestReadDir, _session.Folder.Directory),
                    $"{phase}: 非当前读取拥有者不得提交目录 {_session.Folder.Directory}（当前拥有者={_latestReadDir ?? "<null>"}）");
            }
            Assert.True(_window.NavigationGeneration >= _lastNavGeneration,
                $"{phase}: 导航代数回退 {_lastNavGeneration} -> {_window.NavigationGeneration}");
            _lastGeneration = _session.Folder.Generation;
            _lastNavGeneration = _window.NavigationGeneration;

            // INV-2: 撤行 / 阻塞读 / 挂起 / 关闭时可视面（含 StatusText 与全屏窗）及传输命令严格隔离。
            bool mustIsolate = _window.HasStalePendingListingForTest ||
                               _window.IsBlockingReadPendingForTest ||
                               _window.IsSuspendedForTest ||
                               _window.IsClosedForTest;
            if (mustIsolate)
            {
                Assert.True(_rows.ItemsSource is null, $"{phase}: 隔离态下 ItemsSource 必须为 null");
                Assert.Equal(PublishedListing.Empty, _window.PublishedListingForTest);
                Assert.False(_window.CanTransfer, $"{phase}: 隔离态下 CanTransfer 必须为 false");
                Assert.Null(_previewImage.Source);
                Assert.True(_window.DisplayedSelectionForTest is null, $"{phase}: 隔离态下不得残留已显示的选中项");
                Assert.Null(_selectionStatus.Text);
                Assert.Null(_window.FullscreenWindow);
                if (_window.HasStalePendingListingForTest || _window.IsBlockingReadPendingForTest)
                {
                    Assert.Null(ToolTip.GetTip(_statusText));
                    Assert.True(string.IsNullOrEmpty(AutomationProperties.GetHelpText(_statusText)),
                        $"{phase}: 隔离态下 StatusText 帮助文本必须清空");
                    if (_window.IsBlockingReadPendingForTest)
                    {
                        // D143：阻塞读期间只放行四类状态栏文本——空文本、当前活动批次的传输提示、
                        // 当前登记的操作错误（错误文案可合法引用形如“12张”的目录名），以及公布时已在途的
                        // 这次阻塞读取尚未提交的一次性状态提示（导出成功；导出先触发同目录刷新再公布文案）。
                        // 放行项按窗口登记的归属状态与公布时的文案逐项核对，不回读控件当前文本；
                        // 旧目录计数、带“无法读取”的计数态与混入提示的计数都不在这四类之内。
                        string text = _statusText.Text ?? string.Empty;
                        string? transferStatus = _window.RetainedTransferStatusForTest;
                        string? operationError = _window.RetainedOperationErrorStatusForTest;
                        string? inFlightNotice = _window.InFlightStatusNoticeForTest;
                        Assert.True(text.Length == 0 ||
                                    (transferStatus is not null && text == transferStatus) ||
                                    (operationError is not null && text == operationError) ||
                                    (inFlightNotice is not null && text == inFlightNotice),
                            $"{phase}: 阻塞隔离态下 StatusText.Text 只能为空、当前活动批次的传输提示、当前登记的操作错误" +
                            $"或公布时已在途的这次读取尚未提交的一次性状态提示（实际={text}）");
                    }
                    else
                    {
                        Assert.DoesNotMatch(@"\d+\s*张", _statusText.Text ?? string.Empty);
                    }
                }
            }

            // INV-3: 若存在已发布选中路径，必源自可展示快照、同代且存在于有效列表。
            if (_window.PublishedListingForTest.SelectedPath is { } selectedPath)
            {
                Assert.True(_window.CanDisplayCommittedListingForTest, $"{phase}: 非可展示状态出现 SelectedPath={selectedPath}");
                Assert.Equal(_session.Folder.Generation, _window.PublishedListingForTest.Generation);
                Assert.Contains(selectedPath, _session.Folder.SortedPaths, ImageSessionService.PathComparer);
            }

            // INV-6 (可靠性): 仍有在途读取时，未取消的刷新等待者不得在读取仍在途期间提前完成（无论 true 或 false）。
            if (_window.HasActiveFolderRead && !_window.IsClosedForTest && !R13Ct.IsCancellationRequested)
            {
                for (int i = _refreshWaiters.Count - 1; i >= 0; i--)
                {
                    (Task<bool> waiter, CancellationToken ct) = _refreshWaiters[i];
                    if (waiter.IsCompleted && !ct.IsCancellationRequested)
                    {
                        string outcome = waiter.Status == TaskStatus.RanToCompletion
                            ? waiter.Result.ToString()
                            : waiter.Status.ToString();
                        Assert.Fail($"{phase}: 在途读取未退出时等待者提前完成（结果={outcome}，违反 INV-6）。");
                    }
                }
            }
            else if (!_window.HasActiveFolderRead && !_window.HasAnyPendingTreeReloadForTest)
            {
                _refreshWaiters.RemoveAll(w => w.Task.IsCompleted);
            }

            // INV-4 的收敛断言仅在显式收敛检查点（AssertConverged / AssertFreshDemandsConverged）执行，
            // 不在挂起撤槽或中途即时采样时误判未恢复的新鲜度需求。

            // INV-7: 换目录读取在途时不得提前重置或清空可见目录树根。
            if (_window.HasActiveFolderRead &&
                _activeSwitchingReadId is { } swId &&
                _readInfos.ContainsKey(swId) &&
                _treeRootDuringSwitchingRead is not null &&
                !_window.IsClosedForTest &&
                _window.IsVisible)
            {
                Assert.Same(_treeRootDuringSwitchingRead, _tree.Items.OfType<DirectoryTreeItem>().FirstOrDefault());
            }
        }

        public void AssertFreshDemandsConverged(string phase)
        {
            CheckInstant(phase);
            Assert.False(_window.HasActiveFolderRead, $"{phase}: 收敛后仍有活跃读取");
            Assert.False(_window.HasAnyPendingTreeReloadForTest, $"{phase}: 收敛后仍有待办树刷新");
            Assert.Equal(0, _window.PendingWaiterCountForTest);

            if (_window.IsClosedForTest)
            {
                return;
            }

            string currentDir = _session.Folder.Directory;
            if (currentDir.Length == 0)
            {
                return;
            }

            bool suppressedHere = _window.HasFailedSuppressionForTest &&
                                  _allowNonConvergedSortDirs.Contains(currentDir);
            foreach ((long epoch, string dir, IReadOnlyList<string> expectedFiles) in _freshDemands)
            {
                if (!R13SameDir(dir, currentDir) || suppressedHere)
                {
                    continue;
                }

                Assert.True(_session.Folder.SampleEpoch >= epoch,
                    $"{phase}: SampleEpoch={_session.Folder.SampleEpoch} < ReqEpoch={epoch}");
                foreach (string file in expectedFiles)
                {
                    Assert.Contains(file, _session.Folder.SortedPaths, ImageSessionService.PathComparer);
                }
            }
        }

        public readonly record struct NonOwnerBarrierSnapshot(
            FolderSnapshot SessionSnapshot,
            long NavigationGeneration,
            PublishedListing PublishedListing,
            string? StatusText,
            object? RowsItemsSource);

        public NonOwnerBarrierSnapshot CaptureNonOwnerBarrier() => new(
            _session.Snapshot,
            _window.NavigationGeneration,
            _window.PublishedListingForTest,
            _statusText.Text,
            _rows.ItemsSource);

        public void AssertNonOwnerBarrierUnchanged(NonOwnerBarrierSnapshot before, string phase)
        {
            CheckInstant(phase);
            Assert.True(ImageSessionService.SameSnapshot(before.SessionSnapshot, _session.Snapshot),
                $"{phase}: 非拥有者回投阶段篡改了会话快照（{before.SessionSnapshot.Directory}#{before.SessionSnapshot.Generation} -> {_session.Snapshot.Directory}#{_session.Snapshot.Generation}）");
            Assert.Equal(before.NavigationGeneration, _window.NavigationGeneration);
            Assert.Equal(before.PublishedListing, _window.PublishedListingForTest);
            Assert.Equal(before.StatusText, _statusText.Text);
            Assert.Same(before.RowsItemsSource, _rows.ItemsSource);
        }

        public bool IsSuppressedHere(string directory) =>
            _window.HasFailedSuppressionForTest && _allowNonConvergedSortDirs.Contains(directory);

        public void AssertConverged(string phase)
        {
            CheckInstant($"{phase}/settled-pre");

            // INV-6 (活性): 协调器已收敛至空闲，内部等待者与监视等待者全部完成。
            Assert.False(_window.HasActiveFolderRead, $"{phase}: 收敛后仍有活跃读取");
            Assert.False(_window.HasAnyPendingTreeReloadForTest, $"{phase}: 收敛后仍有待办树刷新");
            Assert.Equal(0, _window.PendingWaiterCountForTest);
            foreach (Task<bool> waiter in _operationTasks)
            {
                Assert.True(waiter.IsCompleted, $"{phase}: 协调器空闲后仍有未完成等待者");
            }
            foreach (Task transferTask in _transferWaitTasks)
            {
                Assert.True(transferTask.IsCompleted, $"{phase}: 协调器空闲后仍有未结算的传输等待任务");
            }

            if (_window.IsClosedForTest || _window.IsSuspendedForTest)
            {
                return;
            }

            Assert.Null(_window.FullscreenWindow);

            if (!_window.IsVisible)
            {
                return;
            }

            string currentDir = _session.Folder.Directory;
            if (currentDir.Length > 0)
            {
                var desiredOrder = new BrowserSortOrder(
                    _window.DisplayOptions.SortKey,
                    _window.DisplayOptions.SortDescending,
                    _window.DisplayOptions.GroupByFormat);

                bool suppressedHere = IsSuppressedHere(currentDir);
                if (!suppressedHere)
                {
                    // INV-1: 空闲且无失败抑制时，已提交排序与 UI 行顺序必等于期望排序。
                    Assert.Equal(desiredOrder, _session.Folder.SortOrder);
                    if (_rows.Bounds.Width > 0)
                    {
                        string[] expectedPaths = BrowserSortOrder
                            .Sort(_session.Folder.Files, desiredOrder)
                            .Select(f => f.Path)
                            .ToArray();
                        string[] uiPaths = _rows.Items.OfType<BrowserRow>().SelectMany(r => r.Paths).ToArray();
                        Assert.Equal(expectedPaths, uiPaths);
                    }
                }

                // INV-4: 针对最终保留目录的已登记新鲜度要求必被满足。
                foreach ((long epoch, string dir, IReadOnlyList<string> expectedFiles) in _freshDemands)
                {
                    if (!R13SameDir(dir, currentDir) || suppressedHere)
                    {
                        continue;
                    }

                    Assert.True(_session.Folder.SampleEpoch >= epoch,
                        $"{phase}: SampleEpoch={_session.Folder.SampleEpoch} < ReqEpoch={epoch}");
                    foreach (string file in expectedFiles)
                    {
                        Assert.Contains(file, _session.Folder.SortedPaths, ImageSessionService.PathComparer);
                    }
                }

                // INV-7: 目录树选中项与当前已提交目录一致。
                if (!suppressedHere && !_window.HasPendingDirectoryChange)
                {
                    var selectedTree = Assert.IsType<DirectoryTreeItem>(_tree.SelectedItem);
                    Assert.True(R13SameDir(selectedTree.DirectoryPath, currentDir),
                        $"{phase}: 目录树={selectedTree.DirectoryPath} != 会话={currentDir}");
                }
            }
            else if (!_window.HasPendingDirectoryChange)
            {
                Assert.Null(_rows.ItemsSource);
                Assert.Null(_tree.SelectedItem);
            }
        }

        private void OnSessionChanged() => CheckInstant("SessionChanged");

        private void OnTileSelectionChanged() => CheckInstant("TileSelectionChanged");

        private void OnReadStarted(long id, string directory)
        {
            _latestReadDir = directory;
        }

        private void OnReadStartedKind(long id, string directory, FolderReadKind kind)
        {
            string startDir = _session.Folder.Directory;
            _readInfos[id] = new ReadInfo(id, directory, kind, startDir, _window.NavigationGeneration);
            bool switches = kind == FolderReadKind.Navigate || !R13SameDir(directory, startDir);
            if (switches)
            {
                _activeSwitchingReadId = id;
                _treeRootDuringSwitchingRead = _tree.Items.OfType<DirectoryTreeItem>().FirstOrDefault();
            }
            CheckInstant($"ReadStarted({id}:{kind}:{Path.GetFileName(directory)})");
        }

        private void OnReadExited(long id, string directory, bool wasOwner)
        {
            bool found = _readInfos.Remove(id, out ReadInfo? info);
            Assert.True(found, $"退出事件未找到对应的启动读取记录 {id} ({directory})。");

            if (_activeSwitchingReadId == id)
            {
                _activeSwitchingReadId = null;
                _treeRootDuringSwitchingRead = null;
            }

            if (!wasOwner)
            {
                _nonOwnerExitCount++;
                // 被取代/撤销回调退出时，不得通过 ReportBrowserError 为自身目录写入不可读报错。
                Assert.NotEqual(string.Format(CultureInfo.CurrentCulture, FolderUnreadableFormat, directory), _statusText.Text);
            }
            else if (info is { Kind: FolderReadKind.Revalidate or FolderReadKind.HiddenWriteRefresh or FolderReadKind.Reload } &&
                     _session.Folder.Directory.Length > 0 &&
                     R13SameDir(info.StartDir, _session.Folder.Directory))
            {
                // 同目录维护读取提交或保留当前目录时不得递增 NavigationGeneration。
                Assert.Equal(info.StartNavGen, _window.NavigationGeneration);
            }

            CheckInstant($"ReadExited({id}:{Path.GetFileName(directory)},owner={wasOwner})");
        }

        private void OnDeleteDispatched(string path) => RecordDispatchCheck(path, "DeleteEntryAsync");

        private void OnFullscreenDispatched(string path) => RecordDispatchCheck(path, "OnOpenFullscreen");

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            _session.Changed -= OnSessionChanged;
            _window.TileSelectionChanged -= OnTileSelectionChanged;
            _window.FolderReadStartedForTest -= OnReadStarted;
            _window.FolderReadStartedKindForTest -= OnReadStartedKind;
            _window.FolderReadExitedForTest -= OnReadExited;
            _window.DeleteDispatchedForTest -= OnDeleteDispatched;
            _window.FullscreenDispatchedForTest -= OnFullscreenDispatched;
        }
    }

    /// <summary>
    /// 转发式同步上下文控件：安装到 UI 线程后，真实捕获后台 <see cref="Task.Run"/> 枚举完成并向 UI
    /// 投递的首个 <see cref="SynchronizationContext.Post"/> 续体（不挂产品测试枚举钩子），待注入并发刺激后再放行。
    /// </summary>
    private sealed class ForwardingSyncContextInterceptor : SynchronizationContext, IDisposable
    {
        private readonly SynchronizationContext _inner;
        private readonly TaskCompletionSource _intercepted = R13Gate();
        private readonly int _ownerThread = Environment.CurrentManagedThreadId;
        // 布防状态与被扣的投递由同一把锁保护：回调与它的参数作为一对整体存取。放行要么取走完整的一对，
        // 要么什么都取不到（布防同时解除，之后到达的投递照常转发），不存在「取到回调、参数还是空」的时刻。
        private readonly object _gate = new();
        private bool _armed;
        private (SendOrPostCallback Callback, object? State)? _held;

        /// <summary>拦截信号：扣下一次后台投递之后完成。</summary>
        public Task Intercepted => _intercepted.Task;

        public Action? AfterCaptureForTest { get; set; }

        public ForwardingSyncContextInterceptor()
        {
            _inner = Current ?? throw new InvalidOperationException("缺少当前 UI SynchronizationContext。");
            SetSynchronizationContext(this);
        }

        public void ArmNextBackgroundPost()
        {
            lock (_gate)
            {
                _armed = true;
            }
        }

        /// <summary>
        /// 等待被拦截的后台投递。等待期间把当前上下文换回 <see cref="_inner"/>：本等待的续体若绑定拦截器自己，
        /// 布防后迟迟没有后台投递时，超时续体会从定时器线程经 <see cref="Post"/> 投回拦截器、被当成拦截目标扣住，
        /// 而放行它的 <see cref="Release"/> 要等本等待返回才执行，调用方自锁。
        /// </summary>
        public async Task WaitInterceptedAsync(TimeSpan? timeout = null)
        {
            SetSynchronizationContext(_inner);
            try
            {
                await _intercepted.Task.WaitAsync(timeout ?? TimeSpan.FromSeconds(10), R13Ct);
            }
            finally
            {
                if (Environment.CurrentManagedThreadId == _ownerThread)
                {
                    SetSynchronizationContext(this);
                }
            }
        }

        /// <summary>放行被扣的投递并解除布防：等待超时后迟到的后台投递照常转发，不再被扣住。</summary>
        public void Release()
        {
            (SendOrPostCallback Callback, object? State)? held;
            lock (_gate)
            {
                _armed = false;
                held = _held;
                _held = null;
            }

            if (held is { } pair)
            {
                _inner.Post(pair.Callback, pair.State);
            }
        }

        public override void Post(SendOrPostCallback d, object? state)
        {
            bool captured;
            lock (_gate)
            {
                // 只扣后台线程的投递；界面线程自己经 Post 的投递照常转发。
                captured = _armed && !Dispatcher.UIThread.CheckAccess();
                if (captured)
                {
                    _armed = false;
                    _held = (d, state);
                }
            }

            if (!captured)
            {
                _inner.Post(d, state);
                return;
            }

            AfterCaptureForTest?.Invoke();
            _intercepted.TrySetResult();
        }

        public override void Send(SendOrPostCallback d, object? state) => _inner.Send(d, state);

        public void Dispose()
        {
            Release();
            if (ReferenceEquals(Current, this))
            {
                SetSynchronizationContext(_inner);
            }
        }
    }

    [AvaloniaFact]
    public async Task R14Sync_InterceptorReleaseAtCaptureKeepsState()
    {
        using var recording = new RecordingSynchronizationContext(SynchronizationContext.Current!);
        using var sync = new ForwardingSyncContextInterceptor();
        SynchronizationContext.SetSynchronizationContext(recording);
        using var paused = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        bool resumedInTime = false;
        sync.AfterCaptureForTest = () => { paused.Set(); resumedInTime = resume.Wait(TimeSpan.FromSeconds(10)); };
        var sentinel = new object();
        var done = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        sync.ArmNextBackgroundPost();
        Task posting = Task.Run(() => sync.Post(state => done.TrySetResult(state), sentinel));
        try
        {
            Assert.True(await Task.Run(() => paused.Wait(TimeSpan.FromSeconds(10))));
            sync.Release();
        }
        finally
        {
            resume.Set();
            await R13Within(posting, "受控投递返回");
        }
        Assert.True(resumedInTime, "受控停顿闸门超时，未能验证投递与放行的交错。");
        Assert.Same(sentinel, await R13Within(done.Task, "受控投递执行"));
    }

    [AvaloniaFact]
    public async Task R14Sync_InterceptorDisposeForwardsHeldPost()
    {
        var inner = SynchronizationContext.Current!;
        using var recording = new RecordingSynchronizationContext(inner);
        using var sync = new ForwardingSyncContextInterceptor();
        sync.ArmNextBackgroundPost();
        var sentinel = new object();
        var done = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        int uiThread = Environment.CurrentManagedThreadId;
        int ranOn = 0;
        Task posting = Task.Run(() => sync.Post(state => { ranOn = Environment.CurrentManagedThreadId; done.TrySetResult(state); }, sentinel));
        await sync.WaitInterceptedAsync();
        Assert.Same(sync, SynchronizationContext.Current);
        Assert.False(recording.Forwarded(sentinel));
        sync.Dispose();
        Assert.Same(recording, SynchronizationContext.Current);
        recording.Dispose();
        Assert.Same(inner, SynchronizationContext.Current);
        Assert.True(recording.Forwarded(sentinel));
        await R13Within(posting, "销毁后的投递返回");
        Assert.Same(sentinel, await R13Within(done.Task, "销毁后的投递执行"));
        Assert.Equal(uiThread, ranOn);
    }

    /// <summary>
    /// 拦截器超时路径回归：布防后始终没有后台投递时，等待必须以 <see cref="TimeoutException"/> 结束，
    /// 调用方才能走到自己的 finally。修复前超时续体会被拦截器自己扣住，用例永不结束，
    /// 同一串行集合里的后续用例全部停摆。
    /// </summary>
    [AvaloniaFact]
    public async Task R14Sync_InterceptorWaitTimesOutWhenNothingIsPosted()
    {
        var inner = SynchronizationContext.Current!;
        using var sync = new ForwardingSyncContextInterceptor();
        sync.ArmNextBackgroundPost();

        await Assert.ThrowsAsync<TimeoutException>(() => sync.WaitInterceptedAsync(TimeSpan.FromMilliseconds(200)));

        Assert.Same(sync, SynchronizationContext.Current);
        sync.Dispose();
        Assert.Same(inner, SynchronizationContext.Current);
    }

    /// <summary>
    /// 记录经它转发的每个投递的参数。装在拦截器内层，用来断言某个投递「确实还没有被转发」：
    /// 拦截器向内层的转发是同步调用，后台的 <see cref="SynchronizationContext.Post"/> 返回时转发已经记下。
    /// </summary>
    private sealed class RecordingSynchronizationContext : SynchronizationContext, IDisposable
    {
        private readonly SynchronizationContext _inner;
        private readonly System.Collections.Concurrent.ConcurrentQueue<object?> _forwardedStates = new();

        public RecordingSynchronizationContext(SynchronizationContext inner)
        {
            _inner = inner;
            SetSynchronizationContext(this);
        }

        public bool Forwarded(object? state) => _forwardedStates.Any(item => ReferenceEquals(item, state));

        public override void Post(SendOrPostCallback d, object? state)
        {
            _forwardedStates.Enqueue(state);
            _inner.Post(d, state);
        }

        public override void Send(SendOrPostCallback d, object? state) => _inner.Send(d, state);

        public void Dispose()
        {
            if (ReferenceEquals(Current, this))
            {
                SetSynchronizationContext(_inner);
            }
        }
    }

    /// <summary>
    /// 拦截器成功路径回归：布防后的首个后台投递被扣住，直到 <see cref="ForwardingSyncContextInterceptor.Release"/>
    /// 才带着原来的参数回到真实 UI 上下文执行，而且只执行一次；等待本身不被扣住。
    /// 「已发出拦截信号」不等于「没有转发」：后台 Post 返回后，内层上下文里必须还看不到这个投递。
    /// </summary>
    [AvaloniaFact]
    public async Task R14Sync_InterceptorHoldsBackgroundPostUntilReleased()
    {
        int uiThread = Environment.CurrentManagedThreadId;
        var sentinel = new object();
        using var recording = new RecordingSynchronizationContext(SynchronizationContext.Current!);
        using var sync = new ForwardingSyncContextInterceptor();
        sync.ArmNextBackgroundPost();

        SynchronizationContext interceptor = sync;
        int runs = 0;
        object? seenState = null;
        int? ranOn = null;
        var done = R13Gate();
        Task posting = Task.Run(() => interceptor.Post(state =>
        {
            seenState = state;
            runs++;
            ranOn = Environment.CurrentManagedThreadId;
            done.TrySetResult();
        }, sentinel));

        await sync.WaitInterceptedAsync(TimeSpan.FromSeconds(10));
        // 等待返回时拦截器已经装回：放行之前，别的后台投递仍会被扣。
        Assert.Same(sync, SynchronizationContext.Current);
        // 之后的等待续体改经记录上下文回 UI 线程，不再经过拦截器；到达拦截器的只有上面显式发出的那一个投递。
        SynchronizationContext.SetSynchronizationContext(recording);
        await R13Within(posting, "后台投递返回");
        Assert.False(recording.Forwarded(sentinel));
        Assert.Equal(0, runs);

        sync.Release();
        await R13Within(done.Task, "被扣的后台投递放行");
        Assert.Equal(uiThread, ranOn);
        Assert.Equal(1, runs);
        Assert.True(ReferenceEquals(seenState, sentinel));
    }

    /// <summary>
    /// 拦截器先放行（或销毁）、后台投递后到：投递不再被扣住，不必再放行一次就带着原来的参数执行一次。
    /// </summary>
    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task R14Sync_InterceptorForwardsPostArrivingAfterReleaseUnchanged(bool viaDispose)
    {
        int uiThread = Environment.CurrentManagedThreadId;
        var sentinel = new object();
        using var recording = new RecordingSynchronizationContext(SynchronizationContext.Current!);
        var sync = new ForwardingSyncContextInterceptor();
        SynchronizationContext.SetSynchronizationContext(recording);
        sync.ArmNextBackgroundPost();

        int runs = 0;
        object? seenState = null;
        int? ranOn = null;
        var done = R13Gate();
        using var go = new ManualResetEventSlim();
        Task posting = Task.Run(() =>
        {
            if (!go.Wait(TimeSpan.FromSeconds(10)))
            {
                return;
            }

            sync.Post(state =>
            {
                seenState = state;
                runs++;
                ranOn = Environment.CurrentManagedThreadId;
                done.TrySetResult();
            }, sentinel);
        });

        if (viaDispose)
        {
            sync.Dispose();
        }
        else
        {
            sync.Release();
        }

        go.Set();
        await R13Within(posting, "迟到的后台投递返回");
        await R13Within(done.Task, "迟到的后台投递直接转发");
        Assert.False(sync.Intercepted.IsCompleted);
        Assert.Equal(1, runs);
        Assert.True(ReferenceEquals(seenState, sentinel));
        Assert.Equal(uiThread, ranOn);
        sync.Dispose();
    }

    /// <summary>
    /// 放行与后台投递同时发生：每个投递都只执行一次，参数与发出时是同一个对象。一半轮次在安排后台投递后
    /// 立刻放行，另一半等待约 1 毫秒再放行；实际先后取决于调度。回调与参数分开存放时，放行可能取到回调却
    /// 读到空参数；先后顺序固定的两种情形另见上面两条用例。
    /// </summary>
    [AvaloniaFact]
    public async Task R14Sync_InterceptorReleaseRacingWithCaptureKeepsPostState()
    {
        using var recording = new RecordingSynchronizationContext(SynchronizationContext.Current!);
        using var sync = new ForwardingSyncContextInterceptor();
        SynchronizationContext.SetSynchronizationContext(recording);

        for (int round = 0; round < 300; round++)
        {
            var sentinel = new object();
            int runs = 0;
            object? seenState = null;
            var ran = R13Gate();
            sync.ArmNextBackgroundPost();
            Task posting = Task.Run(() => sync.Post(state =>
            {
                seenState = state;
                runs++;
                ran.TrySetResult();
            }, sentinel));
            if (round % 2 == 1)
            {
                await Task.Delay(1);
            }

            sync.Release();

            await R13Within(posting, $"第 {round} 轮后台投递返回");
            await R13Within(ran.Task, $"第 {round} 轮放行");
            Assert.Equal(1, runs);
            Assert.True(ReferenceEquals(seenState, sentinel));
        }
    }

    // ───────────────────────── §6.3 编号验收矩阵 N01–N13 ─────────────────────────

    /// <summary>
    /// N01（INV-2/3）：Withdrawn(A) ＋ B(PostEnum) ＋ Enter / 双击 / 方向键。
    /// EditRequested 0 次，已发布投影为空，方向键不动内部光标，B 正常返回 true 并提交。
    /// </summary>
    [AvaloniaFact]
    public async Task N01_WithdrawnListing_BlockedInputActionsDoNotEditOrMove()
    {
        using var f = new R12Fixture();
        await f.InitializeAsync();
        using var monitor = new BrowserInvariantMonitor(f);
        var a = new R13ReadHold(f.TargetDir, 1);
        var b = new R13ReadHold(f.OtherDir, 1);
        R13InstallHold(f, a, b);

        var sent = new List<string>();
        f.Window.EditRequested = (path, _) =>
        {
            sent.Add(path);
            monitor.RecordDispatchCheck(path, nameof(N01_WithdrawnListing_BlockedInputActionsDoNotEditOrMove));
            return Task.CompletedTask;
        };

        Task paste = await R13EnterWithdrawnAsync(f, R12Entry.Visible, a);
        monitor.WatchTransferWait(paste);
        Task<bool> nav = f.Window.OpenFolderAsync(f.OtherDir, R13Ct);
        monitor.WatchOperation(nav);
        try
        {
            await b.Enter();
            monitor.CheckInstant("N01-during-B");
            Assert.Equal(PublishedListing.Empty, f.Window.PublishedListingForTest);

            int indexBefore = f.Window.ViewModelForTest.SelectedIndex;
            f.Rows.Focus();
            NavigationTests.RaiseKey(f.Rows, Key.Down, KeyModifiers.None);
            NavigationTests.RaiseKey(f.Rows, Key.Up, KeyModifiers.None);
            NavigationTests.RaiseKey(f.Rows, Key.Enter, KeyModifiers.None);
            NavigationTests.RaiseKey(f.Rows, Key.Delete, KeyModifiers.None);
            var mousePointer = new Avalonia.Input.Pointer(1, PointerType.Mouse, true);
            var doubleClickProps = new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed);
            f.Rows.RaiseEvent(new PointerPressedEventArgs(f.Rows, mousePointer, f.Window, new Avalonia.Point(10, 10), 2, doubleClickProps, KeyModifiers.None));
            var sideProps = new PointerPointProperties(RawInputModifiers.XButton1MouseButton, PointerUpdateKind.XButton1Pressed);
            f.Window.RaiseEvent(new PointerPressedEventArgs(f.Window, mousePointer, f.Window, new Avalonia.Point(10, 10), 1, sideProps, KeyModifiers.None));
            Assert.False(f.Window.ViewModelForTest.EditCommand.CanExecute(null));
            await f.Window.ViewModelForTest.EditCommand.ExecuteAsync(null);
            Dispatcher.UIThread.RunJobs();

            monitor.CheckInstant("N01-after-inputs");
            Assert.Empty(sent);
            Assert.Null(f.Window.FullscreenWindow);
            Assert.Equal(indexBefore, f.Window.ViewModelForTest.SelectedIndex);
        }
        finally
        {
            a.Release.TrySetResult();
            b.Release.TrySetResult();
            Assert.True(await R13Within(nav, "N01 B 提交"));
            await R13FinishPasteAsync(f, paste, a, b);
        }

        monitor.AssertConverged("N01");
        Assert.Empty(sent);
        Assert.Equal(f.OtherDir, f.Session.Folder.Directory);
    }

    /// <summary>
    /// N02（INV-2/3）：Valid(A) ＋ B-(PostEnum) ＋ Enter / Delete（无 D 普通阻塞读）。
    /// 在途期不触发编辑或删除也不取消 B；B 失败回退 A 后恢复可正常 Enter/Delete。
    /// </summary>
    [AvaloniaFact]
    public async Task N02_NormalBlockingRead_EnterAndDeleteSuppressedUntilRollback()
    {
        using var f = new R12Fixture();
        await f.InitializeAsync();
        using var monitor = new BrowserInvariantMonitor(f);
        var bMissing = new R13ReadHold(f.MissingDir, 1);
        R13InstallHold(f, bMissing);

        var sent = new List<string>();
        f.Window.EditRequested = (path, _) =>
        {
            sent.Add(path);
            monitor.RecordDispatchCheck(path, nameof(N02_NormalBlockingRead_EnterAndDeleteSuppressedUntilRollback));
            return Task.CompletedTask;
        };

        Task<bool> nav = f.Window.OpenFolderAsync(f.MissingDir, R13Ct);
        monitor.WatchOperation(nav);
        try
        {
            await bMissing.Enter();
            monitor.CheckInstant("N02-blocked");

            f.Rows.Focus();
            NavigationTests.RaiseKey(f.Rows, Key.Enter, KeyModifiers.None);
            NavigationTests.RaiseKey(f.Rows, Key.Delete, KeyModifiers.None);
            await f.Window.ViewModelForTest.EditCommand.ExecuteAsync(null);
            await f.Window.DeleteEntryAsync(f.OldFile);
            typeof(BrowserWindow).GetMethod("OnOpenFullscreen", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(f.Window, [null, new Avalonia.Interactivity.RoutedEventArgs()]);
            Dispatcher.UIThread.RunJobs();
            monitor.CheckInstant("N02-after-blocked-keys");

            Assert.Empty(sent);
            monitor.AssertNoViolations();
            Assert.True(File.Exists(f.OldFile));
            Assert.Null(f.Window.FullscreenWindow);
            Assert.True(f.Window.HasActiveFolderRead);
        }
        finally
        {
            bMissing.Release.TrySetResult();
            Assert.False(await R13Within(nav, "N02 B- 权威失败"));
            await f.WaitSettledAsync();
        }

        monitor.AssertConverged("N02-after-rollback");
        Assert.Empty(sent);
        Assert.Equal(f.TargetDir, f.Session.Folder.Directory);

        // 回退恢复 A 后，Enter 可正常派发有效选中项。
        NavigationTests.RaiseKey(f.Rows, Key.Enter, KeyModifiers.None);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal([f.OldFile], sent);
    }

    /// <summary>
    /// N03（INV-1）：Empty(Details) ＋ B(PostEnum) ＋ 点击 Size 列头。
    /// B 提交后自动补读一次，S.SortOrder == Size，首项为最小文件。
    /// </summary>
    [AvaloniaFact]
    public async Task N03_EmptyDetails_SizeHeaderClickReordersFirstNavigation()
    {
        using var f = new R12Fixture();
        await f.InitializeAsync();
        using var monitor = new BrowserInvariantMonitor(f);
        Assert.True(f.Session.ClearFolder());
        R13AddSortableFiles(f);
        f.Window.DisplayOptions = f.Window.DisplayOptions with { View = BrowserViewMode.Details };
        R13Layout(f.Window);

        var hold = new R13ReadHold(f.OtherDir, 1);
        R13InstallHold(f, hold);
        Task<bool> nav = f.Window.OpenFolderAsync(f.OtherDir, R13Ct);
        monitor.WatchOperation(nav);
        try
        {
            await hold.Enter();
            monitor.CheckInstant("N03-empty-during-B");
            R13Sort(f, "headerOther");
            monitor.CheckInstant("N03-after-header-click");
        }
        finally
        {
            hold.Release.TrySetResult();
            Assert.True(await R13Within(nav, "N03 首次导航提交"));
            await f.WaitSettledAsync();
        }

        monitor.AssertConverged("N03");
        Assert.Equal(BrowserSortKey.Size, f.Session.Folder.SortOrder.Key);
        Assert.Equal(Path.Combine(f.OtherDir, "keep.png"), f.UiRowPaths().First());
    }

    /// <summary>
    /// N04（INV-1）：Valid(A) ＋ B(PostEnum) ＋ 运行期 DisplayOptions 改排序。
    /// B 提交后自动按新 DisplayOptions 排序收敛。
    /// </summary>
    [AvaloniaFact]
    public async Task N04_ValidListing_DisplayOptionsSortDuringBlockingRead_ReordersAfterCommit()
    {
        using var f = new R12Fixture();
        await f.InitializeAsync();
        using var monitor = new BrowserInvariantMonitor(f);
        R13AddSortableFiles(f);

        var hold = new R13ReadHold(f.OtherDir, 1);
        R13InstallHold(f, hold);
        Task<bool> nav = f.Window.OpenFolderAsync(f.OtherDir, R13Ct);
        monitor.WatchOperation(nav);
        try
        {
            await hold.Enter();
            monitor.CheckInstant("N04-during-B");
            f.Window.DisplayOptions = f.Window.DisplayOptions with
            {
                SortKey = BrowserSortKey.Size,
                SortDescending = true
            };
            Dispatcher.UIThread.RunJobs();
            monitor.CheckInstant("N04-after-DisplayOptions");
        }
        finally
        {
            hold.Release.TrySetResult();
            Assert.True(await R13Within(nav, "N04 B 提交"));
            await f.WaitSettledAsync();
        }

        monitor.AssertConverged("N04");
        Assert.Equal(BrowserSortKey.Size, f.Session.Folder.SortOrder.Key);
        Assert.True(f.Session.Folder.SortOrder.Descending);
        Assert.Equal(Path.Combine(f.OtherDir, "aa-large.png"), f.UiRowPaths().First());
    }

    /// <summary>
    /// N05（INV-1）：Valid(A) → B 提交旧序 → FollowUpInFlight(PostEnum) ＋ 显式打开缺失 C。
    /// C 失败保留 B 后再次自动发起排序补读，最终 B 按新排序提交。
    /// </summary>
    [AvaloniaFact]
    public async Task N05_SortFollowUpSupersededByFailedNav_StillReordersB()
    {
        using var f = new R12Fixture();
        await f.InitializeAsync();
        using var monitor = new BrowserInvariantMonitor(f);
        R13AddSortableFiles(f);

        var b = new R13ReadHold(f.OtherDir, 1);
        var followUp = new R13ReadHold(f.OtherDir, 1);
        R13InstallHold(f, b, followUp);

        Task<bool> navB = f.Window.OpenFolderAsync(f.OtherDir, R13Ct);
        monitor.WatchOperation(navB);
        try
        {
            await b.Enter();
            R13Sort(f, "directionMenu");
            b.Release.TrySetResult();
            Assert.True(await R13Within(navB, "N05 B 旧序提交"));

            await followUp.Enter();
            long staleId = f.ReadIdAt(f.StartedReads.Count - 1);

            Task<bool> navMissing = f.Window.OpenFolderAsync(f.MissingDir, R13Ct);
            monitor.WatchOperation(navMissing);
            Assert.False(await R13Within(navMissing, "N05 C- 失败保留 B"));

            followUp.Release.TrySetResult();
            Assert.False(await f.WaitReadExitedAsync(staleId));
            await f.WaitSettledAsync();
        }
        finally
        {
            b.Release.TrySetResult();
            followUp.Release.TrySetResult();
        }

        monitor.AssertConverged("N05");
        Assert.Equal(f.OtherDir, f.Session.Folder.Directory);
        Assert.Equal(R13ExpectedOrder(f), f.UiRowPaths());
    }

    /// <summary>
    /// N06（INV-1/5）：Valid(A) → B 提交旧序 → FollowUpInFlight(PostEnum) ＋ 显式打开可读 C。
    /// C 直接以新排序提交，不回放 B，读取次数恰为 B + FollowUp(撤销) + C。
    /// </summary>
    [AvaloniaFact]
    public async Task N06_SortFollowUpSupersededByValidNav_CommitsCDirectly()
    {
        using var f = new R12Fixture();
        await f.InitializeAsync();
        using var monitor = new BrowserInvariantMonitor(f);
        R13AddSortableFiles(f);
        string dirC = Path.Combine(f.Paste.Files.Directory, "valid-c");
        Directory.CreateDirectory(dirC);
        R13WriteSortableFiles(dirC);

        var b = new R13ReadHold(f.OtherDir, 1);
        var followUp = new R13ReadHold(f.OtherDir, 1);
        R13InstallHold(f, b, followUp);

        int baseReads = f.StartedReads.Count;
        Task<bool> navB = f.Window.OpenFolderAsync(f.OtherDir, R13Ct);
        monitor.WatchOperation(navB);
        try
        {
            await b.Enter();
            R13Sort(f, "directionMenu");
            b.Release.TrySetResult();
            Assert.True(await R13Within(navB, "N06 B 提交"));

            await followUp.Enter();
            long followUpReadId = f.ReadIdAt(f.StartedReads.Count - 1);

            Task<bool> navC = f.Window.OpenFolderAsync(dirC, R13Ct);
            monitor.WatchOperation(navC);
            Assert.True(await R13Within(navC, "N06 有效 C 提交"));

            followUp.Release.TrySetResult();
            Assert.False(await f.WaitReadExitedAsync(followUpReadId));
            await f.WaitSettledAsync();
        }
        finally
        {
            b.Release.TrySetResult();
            followUp.Release.TrySetResult();
        }

        monitor.AssertConverged("N06");
        Assert.Equal(dirC, f.Session.Folder.Directory);
        Assert.Equal(3, f.StartedReads.Count - baseReads);
        Assert.Equal([f.OtherDir, f.OtherDir, dirC], f.StartedReads.Skip(baseReads).Select(r => r.Directory).ToArray());
    }

    /// <summary>
    /// N07（INV-4）：编辑器激活 A ＋ B(PostEnum) ＋ 写 B/saved.ftif 并 MarkCommitted。
    /// B 提交后 SampleEpoch &lt; reqEpoch，必补读一次 B 且 saved.ftif 进入列表并选中。
    /// </summary>
    [AvaloniaFact]
    public async Task N07_SaveIntoInFlightTargetDirectory_TriggersFreshSampleAndSelects()
    {
        await using var host = new R13HostFixture();
        DesktopWindows desktop = await host.CreateDesktopAsync(host.DirA);
        BrowserWindow window = desktop.Browser;
        ImageSessionService session = R13Session(desktop);
        using var monitor = new BrowserInvariantMonitor(window, session);
        Task run = desktop.RunAsync(host.FileA1);
        var b = new R13ReadHold(host.DirB, 1);
        try
        {
            await R13Within(desktop.EnqueueAsync(NavigationReason.Pipe, null), "N07 编辑器启动");
            EditorSession active = session.Active!;
            R13InstallHoldFor(session, b);

            Task<bool> navigation = window.OpenFolderAsync(host.DirB, R13Ct);
            monitor.WatchOperation(navigation);
            await b.Enter();

            string saved = Path.Combine(host.DirB, "saved-n07.ftif");
            File.WriteAllBytes(saved, ProjectRecoveryTests.CreateProject(R13Ct));
            var registered = R13Gate();
            void OnRegistered(string _) => registered.TrySetResult();
            window.ReloadDemandRegisteredForTest += OnRegistered;
            try
            {
                session.MarkCommitted(active.Id, active.Revision, saved, SessionFileStamp.Read(saved));
                await R13Within(registered.Task, "N07 登记因果新鲜度");
                monitor.RecordActualFreshDemand(host.DirB, saved);
            }
            finally
            {
                window.ReloadDemandRegisteredForTest -= OnRegistered;
            }

            b.Release.TrySetResult();
            Assert.True(await R13Within(navigation, "N07 B 提交"));
            await R13Within(desktop.EnqueueAsync(NavigationReason.Pipe, null), "N07 保存补读收敛");

            monitor.AssertFreshDemandsConverged("N07-settled");
            Assert.Equal(host.DirB, session.Folder.Directory);
            Assert.Contains(saved, session.Folder.SortedPaths);
            Assert.Equal(saved, session.Selection.Path);
        }
        finally
        {
            b.Release.TrySetResult();
            session.AfterEnumerationForTest = null;
            await R13ShutdownAsync(desktop, window, run);
        }
    }

    /// <summary>
    /// N08（INV-7）：编辑器激活 A ＋ B(PostEnum) ＋ 写 A/saved.ftif 并 MarkCommitted。
    /// B 提交后旧目录 A 新鲜度需求自动剪枝，仅读 B 1 次，不回选 A。
    /// </summary>
    [AvaloniaFact]
    public async Task N08_SaveIntoOldDirectoryDuringNavB_PrunesStaleDemandAndKeepsB()
    {
        await using var host = new R13HostFixture();
        DesktopWindows desktop = await host.CreateDesktopAsync(host.DirA);
        BrowserWindow window = desktop.Browser;
        ImageSessionService session = R13Session(desktop);
        using var monitor = new BrowserInvariantMonitor(window, session);
        window.FolderReadStartedForTest += host.OnReadStarted;
        Task run = desktop.RunAsync(host.FileA1);
        var b = new R13ReadHold(host.DirB, 1);
        try
        {
            await R13Within(desktop.EnqueueAsync(NavigationReason.Pipe, null), "N08 编辑器启动");
            EditorSession active = session.Active!;
            R13InstallHoldFor(session, b);

            Task<bool> navigation = window.OpenFolderAsync(host.DirB, R13Ct);
            monitor.WatchOperation(navigation);
            await b.Enter();
            long navGenDuringB = window.NavigationGeneration;

            string saved = Path.Combine(host.DirA, "saved-a-n08.ftif");
            File.WriteAllBytes(saved, ProjectRecoveryTests.CreateProject(R13Ct));
            var registered = R13Gate();
            void OnRegistered(string _) => registered.TrySetResult();
            window.ReloadDemandRegisteredForTest += OnRegistered;
            try
            {
                session.MarkCommitted(active.Id, active.Revision, saved, SessionFileStamp.Read(saved));
                await R13Within(registered.Task, "N08 登记旧目录刷新需求");
            }
            finally
            {
                window.ReloadDemandRegisteredForTest -= OnRegistered;
            }

            b.Release.TrySetResult();
            Assert.True(await R13Within(navigation, "N08 B 提交"));
            await R13Within(desktop.EnqueueAsync(NavigationReason.Pipe, null), "N08 收尾");

            Assert.Equal(host.DirB, session.Folder.Directory);
            Assert.Equal(1, host.ReadDirectories.Count(d => R13SameDir(d, host.DirB)));
            Assert.Equal(navGenDuringB + 1, window.NavigationGeneration);
        }
        finally
        {
            b.Release.TrySetResult();
            session.AfterEnumerationForTest = null;
            await R13ShutdownAsync(desktop, window, run);
        }
    }

    /// <summary>
    /// N09（INV-6）：Valid(A) 删盘 ＋ Open(A, PostEnum 必败) ＋ F5 ＋ ResumeBrowsing()。
    /// 在途期 F5 任务绝不提前完成；A 权威清空后 F5 返回 false，树回根。
    /// </summary>
    [AvaloniaFact]
    public async Task N09_ResumeDuringInFlightSameDirRead_DefersF5UntilAuthoritativeFailure()
    {
        using var f = new R12Fixture();
        await f.InitializeAsync();
        using var monitor = new BrowserInvariantMonitor(f);
        f.DeleteTarget();
        var hold = new R13ReadHold(f.TargetDir, 1);
        R13InstallHold(f, hold);

        Task<bool> read = f.Window.OpenFolderAsync(f.TargetDir, R13Ct);
        monitor.WatchOperation(read);
        try
        {
            await hold.Enter();
            Task<bool> f5 = f.Window.RefreshAsync();
            monitor.WatchRefreshWaiter(f5);
            monitor.CheckInstant("N09-after-F5");
            Assert.False(f5.IsCompleted);

            f.Window.ResumeBrowsing();
            Dispatcher.UIThread.RunJobs();
            monitor.CheckInstant("N09-after-Resume");
            Assert.False(f5.IsCompleted);

            hold.Release.TrySetResult();
            Assert.False(await R13Within(read, "N09 A 失败清空"));
            Assert.False(await R13Within(f5, "N09 F5 返回 false"));
        }
        finally
        {
            hold.Release.TrySetResult();
        }

        monitor.AssertConverged("N09");
        Assert.Equal(string.Empty, f.Session.Folder.Directory);
        Assert.Null(f.Tree.SelectedItem);
    }

    /// <summary>
    /// N10（INV-6）：Valid(A) ＋ Open(C-, PostEnum) ＋ Reload(A) 让位 ＋ 补读抛 InvalidOperationException。
    /// 错误通过 UiAction 报告一次，槽位清空，Reload(A) 立即以 false 结束且无死循环。
    /// </summary>
    [AvaloniaFact]
    public async Task N10_UnexpectedNonIoFollowUpException_ClearsSlotAndSettlesWaiterImmediately()
    {
        using var f = new R12Fixture();
        await f.InitializeAsync();
        using var monitor = new BrowserInvariantMonitor(f);
        monitor.AllowFailedSuppressionOn(f.TargetDir);
        using var cts = new CancellationTokenSource();

        var hold = new R13ReadHold(f.MissingDir, 1);
        R13InstallHold(f, hold);
        int throwCount = 0;
        f.Session.BeforeRefreshForTest = (path, _) =>
        {
            if (R13SameDir(path, f.TargetDir))
            {
                throwCount++;
                throw new InvalidOperationException("n10 simulated failure");
            }
            return Task.CompletedTask;
        };

        Task<bool> nav = f.Window.OpenFolderAsync(f.MissingDir, R13Ct);
        monitor.WatchOperation(nav);
        Task<bool>? reload = null;
        try
        {
            await hold.Enter();
            reload = f.Window.ReloadFolderAsync(f.TargetDir, cts.Token);
            monitor.WatchRefreshWaiter(reload, cts.Token);
            Assert.False(reload.IsCompleted);

            hold.Release.TrySetResult();
            Assert.False(await R13Within(nav, "N10 C- 失败"));
            Assert.True(await f.WaitReadExitedAsync(f.StartedReads.Last().Id));

            // 铁律 N10：无需额外等待，补读意外异常当即通过 UiAction 收尾并直接以 false 结算。
            Assert.False(f.Window.HasActiveFolderRead);
            Assert.True(f.Window.HasFailedSuppressionForTest);
            Assert.True(reload.IsCompleted);
            Assert.False(reload.Result);
            Assert.Equal(1, throwCount);
        }
        finally
        {
            hold.Release.TrySetResult();
            await cts.CancelAsync();
        }

        monitor.AssertConverged("N10");
    }

    /// <summary>
    /// N11（INV-7）：Empty ＋ B(PostEnum) ＋ F5。
    /// B 在途时树根不被重置；B 提交后目录树指向 B，F5 返回 true。
    /// </summary>
    [AvaloniaFact]
    public async Task N11_EmptyDirF5DuringInFlightNav_TreeNotResetAndWaiterResolvesAfterNav()
    {
        using var f = new R12Fixture();
        await f.InitializeAsync();
        using var monitor = new BrowserInvariantMonitor(f);
        Assert.True(f.Session.ClearFolder());
        var root = f.Tree.Items.OfType<DirectoryTreeItem>().First();

        var hold = new R13ReadHold(f.OtherDir, 1);
        R13InstallHold(f, hold);
        Task<bool> nav = f.Window.OpenFolderAsync(f.OtherDir, R13Ct);
        monitor.WatchOperation(nav);
        Task<bool>? f5 = null;
        try
        {
            await hold.Enter();
            f5 = f.Window.RefreshAsync();
            monitor.WatchRefreshWaiter(f5);
            monitor.CheckInstant("N11-F5-during-B");

            Assert.Same(root, f.Tree.Items.OfType<DirectoryTreeItem>().First());
            Assert.False(f5.IsCompleted);
        }
        finally
        {
            hold.Release.TrySetResult();
            Assert.True(await R13Within(nav, "N11 B 提交"));
        }

        Assert.True(await R13Within(f5!, "N11 F5 随树刷新完成"));
        monitor.AssertConverged("N11");
    }

    /// <summary>
    /// N12（P3-4）：Valid(A) ＋ 仅 Hide()（未 Suspend）＋ 导出完成回调。
    /// 不触发任何同目录重读。
    /// </summary>
    [AvaloniaFact]
    public async Task N12_HideOnlyWithoutSuspend_ExportCallbackSkipsReload()
    {
        using var f = new R12Fixture();
        await f.InitializeAsync();
        using var monitor = new BrowserInvariantMonitor(f);
        f.Window.Hide();

        int readsBefore = f.StartedReads.Count;
        typeof(BrowserWindow).GetMethod("RefreshListedFolderAfterExport", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(f.Window, [f.TargetDir]);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(readsBefore, f.StartedReads.Count);

        f.Window.Show();
        f.Window.ResumeBrowsing();
        await f.WaitSettledAsync();
        monitor.AssertConverged("N12");
    }

    [Fact]
    public void N13_StructuralGuards_SingleWritePointsAndZeroSessionBypass() => AssertN13ProductionAssemblies();

    // ───────────────────────── §6.2 状态转移枚举矩阵（表驱动） ─────────────────────────

    public static TheoryData<MatrixStartState, MatrixPausePoint, MatrixStimulus, MatrixReleaseOrder> StateTransitionCases() =>
        new()
        {
            // ── ValidA × Idle ──
            { MatrixStartState.ValidA, MatrixPausePoint.Idle, MatrixStimulus.NavMissingC, MatrixReleaseOrder.StimulusThenRelease },
            { MatrixStartState.ValidA, MatrixPausePoint.Idle, MatrixStimulus.NavValidC, MatrixReleaseOrder.StimulusThenRelease },
            { MatrixStartState.ValidA, MatrixPausePoint.Idle, MatrixStimulus.ManualF5, MatrixReleaseOrder.StimulusThenRelease },
            { MatrixStartState.ValidA, MatrixPausePoint.Idle, MatrixStimulus.SortHeaderSize, MatrixReleaseOrder.StimulusThenRelease },
            { MatrixStartState.ValidA, MatrixPausePoint.Idle, MatrixStimulus.SortDisplayOptions, MatrixReleaseOrder.StimulusThenRelease },
            { MatrixStartState.ValidA, MatrixPausePoint.Idle, MatrixStimulus.ItemEnter, MatrixReleaseOrder.StimulusThenRelease },
            { MatrixStartState.ValidA, MatrixPausePoint.Idle, MatrixStimulus.ItemDelete, MatrixReleaseOrder.StimulusThenRelease },
            { MatrixStartState.ValidA, MatrixPausePoint.Idle, MatrixStimulus.LayoutRebuildThumbSize, MatrixReleaseOrder.StimulusThenRelease },
            { MatrixStartState.ValidA, MatrixPausePoint.Idle, MatrixStimulus.HideShow, MatrixReleaseOrder.StimulusThenRelease },
            { MatrixStartState.ValidA, MatrixPausePoint.Idle, MatrixStimulus.LateRecoveryUnlessNavigated, MatrixReleaseOrder.StimulusThenRelease },
            { MatrixStartState.ValidA, MatrixPausePoint.Idle, MatrixStimulus.CloseWindow, MatrixReleaseOrder.StimulusThenRelease },

            // ── ValidA × PreEnum ──
            { MatrixStartState.ValidA, MatrixPausePoint.PreEnum, MatrixStimulus.NavMissingC, MatrixReleaseOrder.StimulusThenRelease },
            { MatrixStartState.ValidA, MatrixPausePoint.PreEnum, MatrixStimulus.NavValidC, MatrixReleaseOrder.StimulusThenRelease },
            { MatrixStartState.ValidA, MatrixPausePoint.PreEnum, MatrixStimulus.ManualF5, MatrixReleaseOrder.StimulusThenRelease },
            { MatrixStartState.ValidA, MatrixPausePoint.PreEnum, MatrixStimulus.SortDisplayOptions, MatrixReleaseOrder.StimulusThenRelease },
            { MatrixStartState.ValidA, MatrixPausePoint.PreEnum, MatrixStimulus.ItemEnter, MatrixReleaseOrder.StimulusThenRelease },
            { MatrixStartState.ValidA, MatrixPausePoint.PreEnum, MatrixStimulus.SuspendResume, MatrixReleaseOrder.StimulusThenRelease },
            { MatrixStartState.ValidA, MatrixPausePoint.PreEnum, MatrixStimulus.NonIoException, MatrixReleaseOrder.StimulusThenRelease },

            // ── ValidA × PostEnum（双放行序 + 9 等价类覆盖）──
            { MatrixStartState.ValidA, MatrixPausePoint.PostEnum, MatrixStimulus.NavMissingC, MatrixReleaseOrder.StimulusThenRelease },
            { MatrixStartState.ValidA, MatrixPausePoint.PostEnum, MatrixStimulus.NavValidC, MatrixReleaseOrder.StimulusThenRelease },
            { MatrixStartState.ValidA, MatrixPausePoint.PostEnum, MatrixStimulus.ManualF5, MatrixReleaseOrder.StimulusThenRelease },
            { MatrixStartState.ValidA, MatrixPausePoint.PostEnum, MatrixStimulus.SortHeaderSize, MatrixReleaseOrder.StimulusThenRelease },
            { MatrixStartState.ValidA, MatrixPausePoint.PostEnum, MatrixStimulus.SortDisplayOptions, MatrixReleaseOrder.StimulusThenRelease },
            { MatrixStartState.ValidA, MatrixPausePoint.PostEnum, MatrixStimulus.ItemEnter, MatrixReleaseOrder.StimulusThenRelease },
            { MatrixStartState.ValidA, MatrixPausePoint.PostEnum, MatrixStimulus.ItemDelete, MatrixReleaseOrder.StimulusThenRelease },
            { MatrixStartState.ValidA, MatrixPausePoint.PostEnum, MatrixStimulus.ItemArrowMove, MatrixReleaseOrder.StimulusThenRelease },
            { MatrixStartState.ValidA, MatrixPausePoint.PostEnum, MatrixStimulus.HostReloadA, MatrixReleaseOrder.StimulusThenRelease },
            { MatrixStartState.ValidA, MatrixPausePoint.PostEnum, MatrixStimulus.HostReloadOther, MatrixReleaseOrder.StimulusThenRelease },
            { MatrixStartState.ValidA, MatrixPausePoint.PostEnum, MatrixStimulus.LayoutRebuildThumbSize, MatrixReleaseOrder.StimulusThenRelease },
            { MatrixStartState.ValidA, MatrixPausePoint.PostEnum, MatrixStimulus.SuspendResume, MatrixReleaseOrder.StimulusThenRelease },
            { MatrixStartState.ValidA, MatrixPausePoint.PostEnum, MatrixStimulus.HideShow, MatrixReleaseOrder.StimulusThenRelease },
            { MatrixStartState.ValidA, MatrixPausePoint.PostEnum, MatrixStimulus.LateRecoveryUnlessNavigated, MatrixReleaseOrder.StimulusThenRelease },
            { MatrixStartState.ValidA, MatrixPausePoint.PostEnum, MatrixStimulus.CloseWindow, MatrixReleaseOrder.StimulusThenRelease },
            { MatrixStartState.ValidA, MatrixPausePoint.PostEnum, MatrixStimulus.SortHeaderSize, MatrixReleaseOrder.ReleaseThenStimulus },
            { MatrixStartState.ValidA, MatrixPausePoint.PostEnum, MatrixStimulus.ManualF5, MatrixReleaseOrder.ReleaseThenStimulus },

            // ── ValidA × FollowUpPostEnum ──
            { MatrixStartState.ValidA, MatrixPausePoint.FollowUpPostEnum, MatrixStimulus.NavMissingC, MatrixReleaseOrder.StimulusThenRelease },
            { MatrixStartState.ValidA, MatrixPausePoint.FollowUpPostEnum, MatrixStimulus.NavValidC, MatrixReleaseOrder.StimulusThenRelease },
            { MatrixStartState.ValidA, MatrixPausePoint.FollowUpPostEnum, MatrixStimulus.ManualF5, MatrixReleaseOrder.StimulusThenRelease },
            { MatrixStartState.ValidA, MatrixPausePoint.FollowUpPostEnum, MatrixStimulus.ItemEnter, MatrixReleaseOrder.StimulusThenRelease },
            { MatrixStartState.ValidA, MatrixPausePoint.FollowUpPostEnum, MatrixStimulus.SuspendResume, MatrixReleaseOrder.StimulusThenRelease },

            // ── EmptyDetails × PostEnum ──
            { MatrixStartState.EmptyDetails, MatrixPausePoint.PostEnum, MatrixStimulus.SortHeaderSize, MatrixReleaseOrder.StimulusThenRelease },
            { MatrixStartState.EmptyDetails, MatrixPausePoint.PostEnum, MatrixStimulus.ManualF5, MatrixReleaseOrder.StimulusThenRelease },
            { MatrixStartState.EmptyDetails, MatrixPausePoint.PostEnum, MatrixStimulus.ItemEnter, MatrixReleaseOrder.StimulusThenRelease },
            { MatrixStartState.EmptyDetails, MatrixPausePoint.PostEnum, MatrixStimulus.LayoutRebuildThumbSize, MatrixReleaseOrder.StimulusThenRelease },

            // ── WithdrawnVisiblePaste / WithdrawnEditorReturn × PostEnum ──
            { MatrixStartState.WithdrawnVisiblePaste, MatrixPausePoint.PostEnum, MatrixStimulus.NavValidC, MatrixReleaseOrder.StimulusThenRelease },
            { MatrixStartState.WithdrawnVisiblePaste, MatrixPausePoint.PostEnum, MatrixStimulus.ItemEnter, MatrixReleaseOrder.StimulusThenRelease },
            { MatrixStartState.WithdrawnVisiblePaste, MatrixPausePoint.PostEnum, MatrixStimulus.ItemArrowMove, MatrixReleaseOrder.StimulusThenRelease },
            { MatrixStartState.WithdrawnVisiblePaste, MatrixPausePoint.PostEnum, MatrixStimulus.SortDisplayOptions, MatrixReleaseOrder.StimulusThenRelease },
            { MatrixStartState.WithdrawnEditorReturn, MatrixPausePoint.PostEnum, MatrixStimulus.NavValidA, MatrixReleaseOrder.StimulusThenRelease },
            { MatrixStartState.WithdrawnEditorReturn, MatrixPausePoint.PostEnum, MatrixStimulus.SuspendResume, MatrixReleaseOrder.StimulusThenRelease }
        };

    private sealed class DelayedMatrixDrives(IDriveProvider drives, TaskCompletionSource release) : IDriveProvider
    {
        public IReadOnlyList<BrowserDrive> GetDrives()
        {
            R12Fixture.WaitBlockingGate(release);
            return drives.GetDrives();
        }
    }

    [AvaloniaFact]
    public async Task MatrixWaitsForIndependentTreeLocationAfterFolderReadSettles()
    {
        using var f = new R12Fixture();
        await f.InitializeAsync();
        using var monitor = new BrowserInvariantMonitor(f);
        var release = f.CreateGate();
        f.Tree.SetDriveProvider(new DelayedMatrixDrives(f.Paste.Files.DriveProvider, release));
        Task location = f.Tree.ShowLocationAsync(f.TargetDir, reload: true);
        try
        {
            await f.WaitSettledAsync();
            Assert.False(location.IsCompleted);
            Assert.Null(f.Tree.SelectedItem);
            Task check = AssertMatrixConvergedAsync(f, monitor, "DelayedTree");
            Assert.False(check.IsCompleted);
            release.TrySetResult();
            await check;
        }
        finally
        {
            release.TrySetResult();
            await location;
        }
    }

    private static async Task AssertMatrixConvergedAsync(R12Fixture f, BrowserInvariantMonitor monitor, string phase)
    {
        // 列表提交后另行启动的冷树定位不占读取槽位。只在选中项尚为空时等它落定，
        // 已选到错误目录仍由 INV-7 立即报错。
        string directory = f.Session.Folder.Directory;
        if (directory.Length > 0 && f.Tree.SelectedItem is null && f.Window.IsVisible &&
            !f.Window.IsSuspendedForTest && !monitor.IsSuppressedHere(directory) &&
            !f.Window.HasPendingDirectoryChange)
        {
            await f.WaitTreeLocatedAsync(directory);
        }
        monitor.AssertConverged(phase);
    }

    [AvaloniaTheory]
    [MemberData(nameof(StateTransitionCases))]
    public async Task R14Matrix_StateTransitionInvariants(
        MatrixStartState startState,
        MatrixPausePoint pausePoint,
        MatrixStimulus stimulus,
        MatrixReleaseOrder releaseOrder)
    {
        using var f = new R12Fixture();
        await f.InitializeAsync();
        using var monitor = new BrowserInvariantMonitor(f);
        R13AddSortableFiles(f);

        string dirC = Path.Combine(f.Paste.Files.Directory, "matrix-c");
        Directory.CreateDirectory(dirC);
        R13WriteSortableFiles(dirC);

        f.Window.DisplayOptions = f.Window.DisplayOptions with { View = BrowserViewMode.Details };
        R13Layout(f.Window);

        var sentEdits = new List<string>();
        f.Window.EditRequested = (path, _) =>
        {
            sentEdits.Add(path);
            monitor.RecordDispatchCheck(path, $"Matrix({startState},{pausePoint},{stimulus})");
            return Task.CompletedTask;
        };

        var primaryGate = R13Gate();
        var primaryEntered = R13Gate();
        var followUpGate = R13Gate();
        var followUpEntered = R13Gate();
        int preOrPostOrdinal = 0;

        Task? withdrawnPaste = null;
        if (startState == MatrixStartState.EmptyDetails)
        {
            Assert.True(f.Session.ClearFolder());
        }
        else if (startState is MatrixStartState.WithdrawnVisiblePaste or MatrixStartState.WithdrawnEditorReturn)
        {
            var holdA = new R13ReadHold(f.TargetDir, 1);
            R13InstallHold(f, holdA);
            R12Entry entry = startState == MatrixStartState.WithdrawnVisiblePaste
                ? R12Entry.Visible
                : R12Entry.EditorReturn;
            withdrawnPaste = await R13EnterWithdrawnAsync(f, entry, holdA);
            monitor.WatchTransferWait(withdrawnPaste);
            holdA.Release.TrySetResult();
            await R13Within(withdrawnPaste, "矩阵退出撤行等待");
            await f.WaitSettledAsync();
            f.Session.AfterEnumerationForTest = null;
        }

        Task<bool>? primaryNav = null;
        Task? stimulusTask = null;
        try
        {
            if (pausePoint == MatrixPausePoint.PreEnum)
            {
                f.Session.BeforeRefreshForTest = async (path, _) =>
                {
                    if (R13SameDir(path, f.OtherDir) && Interlocked.Increment(ref preOrPostOrdinal) == 1)
                    {
                        primaryEntered.TrySetResult();
                        await R12Fixture.WaitAsyncGate(primaryGate, R13Ct);
                    }
                };
                primaryNav = f.Window.OpenFolderAsync(f.OtherDir, R13Ct);
                monitor.WatchOperation(primaryNav);
                await R13Within(primaryEntered.Task, "矩阵 PreEnum 进入");
            }
            else if (pausePoint == MatrixPausePoint.PostEnum)
            {
                f.Session.AfterEnumerationForTest = async (path, _) =>
                {
                    if (R13SameDir(path, f.OtherDir) && Interlocked.Increment(ref preOrPostOrdinal) == 1)
                    {
                        primaryEntered.TrySetResult();
                        await R12Fixture.WaitAsyncGate(primaryGate, R13Ct);
                    }
                };
                primaryNav = f.Window.OpenFolderAsync(f.OtherDir, R13Ct);
                monitor.WatchOperation(primaryNav);
                await R13Within(primaryEntered.Task, "矩阵 PostEnum 进入");
            }
            else if (pausePoint == MatrixPausePoint.FollowUpPostEnum)
            {
                f.Session.AfterEnumerationForTest = async (path, _) =>
                {
                    if (R13SameDir(path, f.OtherDir))
                    {
                        int n = Interlocked.Increment(ref preOrPostOrdinal);
                        if (n == 1)
                        {
                            primaryEntered.TrySetResult();
                            await R12Fixture.WaitAsyncGate(primaryGate, R13Ct);
                        }
                        else if (n == 2)
                        {
                            followUpEntered.TrySetResult();
                            await R12Fixture.WaitAsyncGate(followUpGate, R13Ct);
                        }
                    }
                };
                primaryNav = f.Window.OpenFolderAsync(f.OtherDir, R13Ct);
                monitor.WatchOperation(primaryNav);
                await R13Within(primaryEntered.Task, "矩阵 FollowUp 主读进入");
                R13Sort(f, "directionMenu");
                primaryGate.TrySetResult();
                await R13Within(primaryNav, "矩阵主读提交");
                await R13Within(followUpEntered.Task, "矩阵 FollowUp 进入");
            }

            if (releaseOrder == MatrixReleaseOrder.ReleaseThenStimulus)
            {
                primaryGate.TrySetResult();
                followUpGate.TrySetResult();
                if (primaryNav is not null)
                {
                    await R13Within(primaryNav, "先放行主读");
                }
            }

            stimulusTask = ApplyMatrixStimulus(f, monitor, dirC, stimulus);
            monitor.CheckInstant("Matrix-after-stimulus");

            if (releaseOrder == MatrixReleaseOrder.StimulusThenRelease)
            {
                primaryGate.TrySetResult();
                followUpGate.TrySetResult();
            }

            if (primaryNav is not null && !primaryNav.IsCompleted)
            {
                await R13Within(primaryNav, "等待矩阵主读完成");
            }
            if (stimulusTask is not null && !stimulusTask.IsCompleted)
            {
                await R13Within(stimulusTask, "等待矩阵刺激完成");
            }
            await f.WaitSettledAsync();
        }
        finally
        {
            primaryGate.TrySetResult();
            followUpGate.TrySetResult();
            f.Session.BeforeRefreshForTest = null;
            f.Session.AfterEnumerationForTest = null;
        }

        if (stimulus == MatrixStimulus.NonIoException)
        {
            monitor.AllowFailedSuppressionOn(f.OtherDir);
        }

        await AssertMatrixConvergedAsync(f, monitor, $"Matrix({startState},{pausePoint},{stimulus},{releaseOrder})");
        if (pausePoint != MatrixPausePoint.Idle || startState != MatrixStartState.ValidA)
        {
            Assert.Empty(sentEdits);
        }
    }

    private static Task<bool>? ApplyMatrixStimulus(
        R12Fixture f,
        BrowserInvariantMonitor monitor,
        string dirC,
        MatrixStimulus stimulus)
    {
        switch (stimulus)
        {
            case MatrixStimulus.NavMissingC:
                {
                    Task<bool> t = f.Window.OpenFolderAsync(f.MissingDir, R13Ct);
                    monitor.WatchOperation(t);
                    return t;
                }
            case MatrixStimulus.NavValidC:
                {
                    Task<bool> t = f.Window.OpenFolderAsync(dirC, R13Ct);
                    monitor.WatchOperation(t);
                    return t;
                }
            case MatrixStimulus.NavValidA:
                {
                    if (!Directory.Exists(f.TargetDir))
                    {
                        f.ReplaceTargetWithFreshDir("matrix-recreated.png");
                    }
                    Task<bool> t = f.Window.OpenFolderAsync(f.TargetDir, R13Ct);
                    monitor.WatchOperation(t);
                    return t;
                }
            case MatrixStimulus.ManualF5:
                {
                    Task<bool> t = f.Window.RefreshAsync();
                    monitor.WatchRefreshWaiter(t);
                    return t;
                }
            case MatrixStimulus.SortHeaderSize:
                R13Sort(f, "headerOther");
                return null;
            case MatrixStimulus.SortDisplayOptions:
                f.Window.DisplayOptions = f.Window.DisplayOptions with
                {
                    SortKey = BrowserSortKey.Size,
                    SortDescending = true
                };
                Dispatcher.UIThread.RunJobs();
                return null;
            case MatrixStimulus.ItemEnter:
                f.Rows.Focus();
                NavigationTests.RaiseKey(f.Rows, Key.Enter, KeyModifiers.None);
                Dispatcher.UIThread.RunJobs();
                return null;
            case MatrixStimulus.ItemDelete:
                f.Rows.Focus();
                NavigationTests.RaiseKey(f.Rows, Key.Delete, KeyModifiers.None);
                Dispatcher.UIThread.RunJobs();
                return null;
            case MatrixStimulus.ItemArrowMove:
                f.Rows.Focus();
                NavigationTests.RaiseKey(f.Rows, Key.Down, KeyModifiers.None);
                Dispatcher.UIThread.RunJobs();
                return null;
            case MatrixStimulus.HostReloadA:
                {
                    Task<bool> t = f.Window.ReloadFolderAsync(f.TargetDir, R13Ct);
                    monitor.WatchRefreshWaiter(t);
                    return t;
                }
            case MatrixStimulus.HostReloadOther:
                {
                    Task<bool> t = f.Window.ReloadFolderAsync(f.OtherDir, R13Ct);
                    monitor.WatchRefreshWaiter(t);
                    return t;
                }
            case MatrixStimulus.LayoutRebuildThumbSize:
                f.Window.DisplayOptions = f.Window.DisplayOptions with { View = BrowserViewMode.Thumbnails, ThumbnailSize = 3 };
                Dispatcher.UIThread.RunJobs();
                return null;
            case MatrixStimulus.SuspendResume:
                f.Window.SuspendBrowsing();
                Dispatcher.UIThread.RunJobs();
                monitor.CheckInstant("Matrix-while-suspended");
                f.Window.ResumeBrowsing();
                Dispatcher.UIThread.RunJobs();
                return null;
            case MatrixStimulus.HideShow:
                f.Window.Hide();
                Dispatcher.UIThread.RunJobs();
                f.Window.Show();
                f.Window.ResumeBrowsing();
                Dispatcher.UIThread.RunJobs();
                return null;
            case MatrixStimulus.LateRecoveryUnlessNavigated:
                {
                    long staleNav = Math.Max(0, f.Window.NavigationRequests - 1);
                    Task<bool> t = f.Window.OpenFolderUnlessNavigatedAsync(f.TargetDir, staleNav, R13Ct);
                    monitor.WatchOperation(t);
                    return t;
                }
            case MatrixStimulus.NonIoException:
                f.Window.DisplayOptions = f.Window.DisplayOptions with { SortKey = BrowserSortKey.Format };
                f.Session.BeforeRefreshForTest = (p, _) =>
                    R13SameDir(p, f.OtherDir)
                        ? throw new InvalidOperationException("matrix non-io")
                        : Task.CompletedTask;
                Dispatcher.UIThread.RunJobs();
                return null;
            case MatrixStimulus.CloseWindow:
                f.Window.Close();
                Dispatcher.UIThread.RunJobs();
                return null;
            default:
                throw new ArgumentOutOfRangeException(nameof(stimulus), stimulus, null);
        }
    }

    // ───────────────────────── §6.2 转发式 SynchronizationContext 确定性对照 ─────────────────────────

    public static TheoryData<MatrixStimulus> SyncContextStimulusCases() =>
        [
            MatrixStimulus.ItemEnter,
            MatrixStimulus.ItemDelete,
            MatrixStimulus.SortHeaderSize,
            MatrixStimulus.LayoutRebuildThumbSize,
            MatrixStimulus.ManualF5,
            MatrixStimulus.HostReloadOther,
            MatrixStimulus.NavValidC,
            MatrixStimulus.LateRecoveryUnlessNavigated,
            MatrixStimulus.SuspendResume,
            MatrixStimulus.NonIoException
        ];

    /// <summary>
    /// 使用转发式 SynchronizationContext 拦截真实线程池枚举完成后的首个 UI 续体 Post，
    /// 不依赖 BeforeRefreshForTest / AfterEnumerationForTest 人为测试钩子；覆盖保存外全部十大刺激等价类（含删除、布局与异常）。
    /// </summary>
    [AvaloniaTheory]
    [MemberData(nameof(SyncContextStimulusCases))]
    public async Task R14Sync_ForwardingContextDeterministicControls(MatrixStimulus stimulus)
    {
        using var f = new R12Fixture();
        await f.InitializeAsync();
        using var monitor = new BrowserInvariantMonitor(f);
        R13AddSortableFiles(f);
        string dirC = Path.Combine(f.Paste.Files.Directory, "sync-c");
        Directory.CreateDirectory(dirC);
        R13WriteSortableFiles(dirC);

        f.Window.DisplayOptions = f.Window.DisplayOptions with { View = BrowserViewMode.Details };
        R13Layout(f.Window);

        var sentEdits = new List<string>();
        f.Window.EditRequested = (path, _) =>
        {
            sentEdits.Add(path);
            monitor.RecordDispatchCheck(path, $"SyncControl({stimulus})");
            return Task.CompletedTask;
        };

        using var sync = new ForwardingSyncContextInterceptor();
        sync.ArmNextBackgroundPost();
        Task<bool> navB = f.Window.OpenFolderAsync(f.OtherDir, R13Ct);
        monitor.WatchOperation(navB);

        Task? stimulusTask = null;
        try
        {
            await sync.WaitInterceptedAsync();
            monitor.CheckInstant($"Sync-held({stimulus})");

            // B 枚举已在真实线程池完成，但 UI 提交尚未执行：必须处于阻断态，不可编辑或删除旧列表。
            Assert.Equal(PublishedListing.Empty, f.Window.PublishedListingForTest);

            stimulusTask = ApplyMatrixStimulus(f, monitor, dirC, stimulus);
            if (stimulus is MatrixStimulus.HostReloadOther or MatrixStimulus.ManualF5 &&
                f.Window.GetRequiredEpochForTest(f.OtherDir) > 0)
            {
                monitor.RecordActualFreshDemand(f.OtherDir);
            }
            monitor.CheckInstant($"Sync-after-stimulus({stimulus})");
        }
        finally
        {
            sync.Release();
        }

        await R13Within(navB, "SyncControl B 结束");
        if (stimulusTask is not null && !stimulusTask.IsCompleted)
        {
            await R13Within(stimulusTask, "SyncControl 刺激任务结束");
        }
        await f.WaitSettledAsync();

        if (stimulus == MatrixStimulus.NonIoException)
        {
            monitor.AllowFailedSuppressionOn(f.OtherDir);
        }

        Assert.True(File.Exists(f.OldFile));
        monitor.AssertConverged($"SyncControl({stimulus})");
        Assert.Empty(sentEdits);
    }

    /// <summary>
    /// 转发式 SynchronizationContext 保存对照：真实拦截 B 枚举完成 Post（不挂枚举钩子）并在提交前落盘保存新图，
    /// 验证因果新鲜度自动补读并将新图选中。
    /// </summary>
    [AvaloniaFact]
    public async Task R14Sync_HostSaveDuringHeldBackgroundPost()
    {
        await using var host = new R13HostFixture();
        DesktopWindows desktop = await host.CreateDesktopAsync(host.DirA);
        BrowserWindow window = desktop.Browser;
        ImageSessionService session = R13Session(desktop);
        using var monitor = new BrowserInvariantMonitor(window, session);
        Task run = desktop.RunAsync(host.FileA1);

        try
        {
            await R13Within(desktop.EnqueueAsync(NavigationReason.Pipe, null), "SyncSave 编辑器启动");
            EditorSession active = session.Active!;

            using var sync = new ForwardingSyncContextInterceptor();
            sync.ArmNextBackgroundPost();
            Task<bool> navigation = window.OpenFolderAsync(host.DirB, R13Ct);
            monitor.WatchOperation(navigation);
            string saved = Path.Combine(host.DirB, "saved-sync.ftif");
            try
            {
                await sync.WaitInterceptedAsync();
                monitor.CheckInstant("SyncSave-held-B");

                File.WriteAllBytes(saved, ProjectRecoveryTests.CreateProject(R13Ct));
                var registered = R13Gate();
                void OnRegistered(string _) => registered.TrySetResult();
                window.ReloadDemandRegisteredForTest += OnRegistered;
                try
                {
                    session.MarkCommitted(active.Id, active.Revision, saved, SessionFileStamp.Read(saved));
                    await R13Within(registered.Task, "SyncSave 登记新鲜度");
                    monitor.RecordActualFreshDemand(host.DirB, saved);
                }
                finally
                {
                    window.ReloadDemandRegisteredForTest -= OnRegistered;
                }
            }
            finally
            {
                sync.Release();
            }

            Assert.True(await R13Within(navigation, "SyncSave B 提交"));
            await R13Within(desktop.EnqueueAsync(NavigationReason.Pipe, null), "SyncSave 保存补读完成");

            monitor.CheckInstant("SyncSave-settled");
            Assert.Equal(host.DirB, session.Folder.Directory);
            Assert.Contains(saved, session.Folder.SortedPaths);
            Assert.Equal(saved, session.Selection.Path);
        }
        finally
        {
            await R13ShutdownAsync(desktop, window, run);
        }
    }

    /// <summary>
    /// R15 回归（P2-1）：当目录树刷新任务抛出异常时，协调器必须清理树刷新需求、不死循环重试，
    /// 并立即结算待收敛的传输任务与手动刷新等待者。
    /// </summary>
    [AvaloniaFact]
    public async Task R14_Review_TreeReloadExceptionSettlesWaiters()
    {
        using var f = new R12Fixture();
        await f.InitializeAsync();
        using var monitor = new BrowserInvariantMonitor(f);

        int treeCalls = 0;
        f.Window.AfterTreeReloadForTest = () =>
        {
            treeCalls++;
            throw new InvalidOperationException("simulated tree reload failure");
        };

        Task paste = await f.TriggerDirectoryChangedAsync(R12Entry.Visible, recreateForFirstA: false, null);
        monitor.WatchTransferWait(paste);
        await R13Within(paste, "树任务抛错后粘贴等待必须收敛完成");
        Assert.False(f.Window.HasPendingDirectoryChange);
        Assert.False(f.Window.HasAnyPendingTreeReloadForTest);
        Assert.Equal(1, treeCalls);

        // 场景二：目录变化待办合并 F5，待验结束后树刷新抛错时，F5 等待者与传输均须以确定结局（false / 完成）结算。
        f.ReplaceTargetWithFreshDir("after-tree-fail.png");
        f.Window.AfterTreeReloadForTest = null;
        Assert.True(await f.Window.OpenFolderAsync(f.TargetDir, R13Ct));
        int f5CallsBefore = treeCalls;
        var revalHold = new R13ReadHold(f.TargetDir, 1);
        R13InstallHold(f, revalHold);
        f.Window.AfterTreeReloadForTest = () =>
        {
            treeCalls++;
            throw new InvalidOperationException("f5 simulated tree failure");
        };
        Task pasteWithF5 = await f.TriggerDirectoryChangedAsync(R12Entry.Visible, recreateForFirstA: true);
        Task<bool> f5 = f.Window.RefreshAsync();
        monitor.WatchTransferWait(pasteWithF5);
        monitor.WatchRefreshWaiter(f5);
        await revalHold.Enter();
        revalHold.Release.TrySetResult();

        Assert.False(await R13Within(f5, "F5 在树任务抛错后以 false 结算"));
        await R13Within(pasteWithF5, "伴随 F5 的传输等待收敛完成");
        await f.WaitSettledAsync();
        Assert.True(treeCalls >= f5CallsBefore + 1);
        Assert.False(f.Window.HasPendingDirectoryChange);
        Assert.False(f.Window.HasAnyPendingTreeReloadForTest);
        monitor.AssertConverged("R14_Review_TreeReloadExceptionSettlesWaiters");
    }
}
