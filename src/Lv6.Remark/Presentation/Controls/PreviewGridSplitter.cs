using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.VisualTree;

namespace Lv6.Remark.Presentation.Controls;

internal readonly record struct PreviewPointerSample(double Y, double Scale);

/// <summary>提供预览分隔条拖动所需的纵向坐标采样与跨比例锚点交接接口，便于替换和测试注入。</summary>
internal interface IPreviewPointerCoordinateAdapter
{
    bool TryGetSample(Visual reference, PointerEventArgs e, out PreviewPointerSample sample);
    bool TryReanchor(Visual reference, IPointer pointer, double previousY, double previousScale, double targetScale, out double anchorY);
}

internal sealed class TopLevelPreviewPointerCoordinateAdapter : IPreviewPointerCoordinateAdapter
{
    internal static TopLevelPreviewPointerCoordinateAdapter Instance { get; } = new();

    private TopLevelPreviewPointerCoordinateAdapter()
    {
    }

    public bool TryGetSample(Visual reference, PointerEventArgs e, out PreviewPointerSample sample)
    {
        if (TopLevel.GetTopLevel(reference) is not { PlatformImpl: not null } topLevel)
        {
            sample = default;
            return false;
        }

        double clientY = e.GetPosition(topLevel).Y;
        double scale = topLevel.RenderScaling;
        double originY = GetClientScreenOriginY(topLevel);
        if (!double.IsFinite(clientY) || !double.IsFinite(scale) || scale <= 0 || !double.IsFinite(originY))
        {
            sample = default;
            return false;
        }

        // 将窗口客户区 DIP 与窗口客户区屏幕物理原点合成为当前比例下的物理等价屏坐标（DIP），
        // 既避免同比例下窗口外部平移被计作手拖，又为跨 DPI 交接保留精确物理参考点。
        double screenDipY = originY == 0 ? clientY : (originY + clientY * scale) / scale;
        if (!double.IsFinite(screenDipY))
        {
            sample = default;
            return false;
        }

        sample = new PreviewPointerSample(screenDipY, scale);
        return true;
    }

    public bool TryReanchor(Visual reference, IPointer pointer, double previousY, double previousScale, double targetScale, out double anchorY)
    {
        if (TopLevel.GetTopLevel(reference) is not { PlatformImpl: not null }
            || !double.IsFinite(previousY)
            || !double.IsFinite(previousScale) || previousScale <= 0
            || !double.IsFinite(targetScale) || targetScale <= 0)
        {
            anchorY = double.NaN;
            return false;
        }

        double mapped = previousScale == targetScale
            ? previousY
            : (previousY * previousScale) / targetScale;
        if (!double.IsFinite(mapped))
        {
            anchorY = double.NaN;
            return false;
        }

        anchorY = mapped;
        return true;
    }

    private static double GetClientScreenOriginY(TopLevel topLevel)
    {
        PixelPoint clientOrigin = topLevel.IsAttachedToVisualTree()
            ? topLevel.PointToScreen(default)
            : default;
        if (clientOrigin != default)
            return clientOrigin.Y;

        // Win32 等桌面后端已填充 FrameSize 并在 PointToScreen(0,0) 中返回客户区真实屏幕物理原点
        // （含最大化时外框 Position=(-8,-8) 但客户区原点为 (0,0) 的情形）；
        // Avalonia HeadlessWindowImpl 留空 FrameSize 且 PointToScreen 忽略 Position，此时回退到 window.Position.Y。
        if (topLevel is Window { FrameSize: null } window)
            return window.Position.Y;

        return clientOrigin.Y;
    }
}

// 左栏预览行专用分隔条：保留 Thumb 的捕获与路由以及既有 GridSplitter 主题样式，
// 但不调用 GridSplitter 原生拖动和方向键改行实现，只向浏览窗上报带代次的纵向输入与取消/键步事件。
internal sealed class PreviewGridSplitter : GridSplitter
{
    private readonly RawInputPreProcessObserver _rawInputObserver;
    private IDisposable? _rawInputSubscription;
    private IPointer? _owner;
    private int _generation;
    private int _activeGeneration;
    private bool _isFocusEngaged;
    private PreviewPointerSample _pressSample;
    private bool _hasPressSample;
    private PreviewPointerSample _moveSample;
    private bool _hasMoveSample;

    public PreviewGridSplitter()
    {
        _rawInputObserver = new RawInputPreProcessObserver(this);
    }

    internal IPreviewPointerCoordinateAdapter CoordinateAdapter { get; set; } =
        TopLevelPreviewPointerCoordinateAdapter.Instance;

    internal Action<int, int, PreviewPointerSample>? Started { get; set; }
    internal Action<int, PreviewPointerSample>? Moved { get; set; }
    internal Action<int>? Completed { get; set; }
    internal Func<int, bool>? Canceled { get; set; }
    internal Action<int>? Stepped { get; set; }

    protected override Type StyleKeyOverride => typeof(GridSplitter);

    internal bool HasActiveGesture => _activeGeneration != 0;

    internal bool HasOwnerCapture =>
        _owner?.Captured is Visual captured &&
        (ReferenceEquals(captured, this) || this.IsVisualAncestorOf(captured));

    internal bool TryReanchor(double previousY, double previousScale, double targetScale, out double anchorY)
    {
        if (_owner is { } owner &&
            double.IsFinite(targetScale) && targetScale > 0 &&
            CoordinateAdapter.TryReanchor(this, owner, previousY, previousScale, targetScale, out anchorY) &&
            double.IsFinite(anchorY))
        {
            return true;
        }

        anchorY = double.NaN;
        return false;
    }

    internal bool CancelActiveGesture()
    {
        int generation = _activeGeneration;
        if (generation == 0)
            return false;

        SetActiveGeneration(0);
        return Canceled?.Invoke(generation) == true;
    }

    internal void ResetActiveGeneration()
    {
        SetActiveGeneration(0);
        _hasPressSample = false;
        _hasMoveSample = false;
    }

    internal void ResetState()
    {
        _isFocusEngaged = false;
        _owner = null;
        SetActiveGeneration(0);
        _hasPressSample = false;
        _hasMoveSample = false;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        if (_activeGeneration == 0 && !HasOwnerCapture)
            _owner = null;

        if (_owner is not null)
            return;

        var properties = e.GetCurrentPoint(this).Properties;
        bool isPrimary = e.Pointer.Type == PointerType.Mouse
            ? properties.IsLeftButtonPressed && properties.PointerUpdateKind == PointerUpdateKind.LeftButtonPressed
            : (properties.IsLeftButtonPressed || e.Pointer.IsPrimary) &&
              !properties.IsRightButtonPressed && !properties.IsMiddleButtonPressed;
        if (!isPrimary)
            return;

        if (!CoordinateAdapter.TryGetSample(this, e, out var sample))
            return;

        _owner = e.Pointer;
        _pressSample = sample;
        _hasPressSample = true;
        try
        {
            base.OnPointerPressed(e);
        }
        finally
        {
            _hasPressSample = false;
        }

        if (_activeGeneration == 0 && !HasOwnerCapture)
            _owner = null;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        if (_owner is null || !ReferenceEquals(_owner, e.Pointer) || _activeGeneration == 0)
            return;

        if (CoordinateAdapter.TryGetSample(this, e, out var sample))
        {
            _moveSample = sample;
            _hasMoveSample = true;
        }

        try
        {
            base.OnPointerMoved(e);
        }
        finally
        {
            _hasMoveSample = false;
        }
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        if (_owner is null || !ReferenceEquals(_owner, e.Pointer))
            return;

        if (e.Pointer.Type == PointerType.Mouse && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;

        base.OnPointerReleased(e);
        if (!HasOwnerCapture)
        {
            _owner = null;
            SetActiveGeneration(0);
        }
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        if (_owner is null || !ReferenceEquals(_owner, e.Pointer))
            return;

        base.OnPointerCaptureLost(e);
        _owner = null;
        SetActiveGeneration(0);
    }

    protected override void OnDragStarted(VectorEventArgs e)
    {
        if (!_hasPressSample || _owner is null)
            return;

        var sample = _pressSample;
        _hasPressSample = false;
        int generation = ++_generation;
        SetActiveGeneration(generation);
        Started?.Invoke(generation, _owner.Id, sample);
    }

    protected override void OnDragDelta(VectorEventArgs e)
    {
        if (!_hasMoveSample || _activeGeneration == 0)
            return;

        var sample = _moveSample;
        _hasMoveSample = false;
        Moved?.Invoke(_activeGeneration, sample);
    }

    protected override void OnDragCompleted(VectorEventArgs e)
    {
        int generation = _activeGeneration;
        _owner = null;
        SetActiveGeneration(0);
        if (generation != 0)
            Completed?.Invoke(generation);
    }

    protected override void OnLostFocus(FocusChangedEventArgs e)
    {
        _isFocusEngaged = false;
        CancelActiveGesture();
        base.OnLostFocus(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        if (change.Property == IsVisibleProperty && !change.GetNewValue<bool>())
        {
            _isFocusEngaged = false;
            CancelActiveGesture();
            _hasPressSample = false;
            _hasMoveSample = false;
        }

        base.OnPropertyChanged(change);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        CancelActiveGesture();
        ResetState();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            bool canceled = CancelActiveGesture();
            bool disengaged = _isFocusEngaged;
            _isFocusEngaged = false;
            if (canceled || disengaged)
                e.Handled = true;
            return;
        }

        bool isAllowedXY = IsAllowedXYNavigationMode(e.KeyDeviceType);

        if (e.Key == Key.Return)
        {
            if (!HasActiveGesture && isAllowedXY && e.KeyModifiers == KeyModifiers.None)
            {
                _isFocusEngaged = !_isFocusEngaged;
                e.Handled = true;
            }
            return;
        }

        if (e.Key is Key.Left or Key.Right or Key.Up or Key.Down)
        {
            if (e.KeyModifiers != KeyModifiers.None)
                return;

            // 左右方向键与带修饰键的方向键一律透传（不调用原生分隔条调整），只有上下键参与高度步进。
            if (e.Key is Key.Left or Key.Right)
                return;

            bool canMove = _isFocusEngaged || !isAllowedXY;
            if (!canMove)
                return;

            if (!HasActiveGesture)
                Stepped?.Invoke(e.Key == Key.Up ? 1 : -1);
            e.Handled = true;
        }
    }

    private bool IsAllowedXYNavigationMode(KeyDeviceType keyDeviceType)
    {
        XYFocusNavigationModes modes = XYFocus.GetNavigationModes(this);
        return keyDeviceType switch
        {
            KeyDeviceType.Keyboard => modes.HasFlag(XYFocusNavigationModes.Keyboard),
            KeyDeviceType.Gamepad => modes.HasFlag(XYFocusNavigationModes.Gamepad),
            KeyDeviceType.Remote => modes.HasFlag(XYFocusNavigationModes.Remote),
            _ => modes != XYFocusNavigationModes.Disabled
        };
    }

    private void SetActiveGeneration(int generation)
    {
        _activeGeneration = generation;
        if (generation != 0 && _owner?.Type == PointerType.Touch)
        {
            _rawInputSubscription ??= RawTouchCancelBridge.Subscribe(_rawInputObserver);
        }
        else if (_rawInputSubscription is not null)
        {
            _rawInputSubscription.Dispose();
            _rawInputSubscription = null;
        }
    }

    private void OnRawInputPreProcess(RawInputEventArgs e)
    {
        if (_owner is null || !HasActiveGesture || e is not RawPointerEventArgs raw)
            return;

        if (RawTouchCancelBridge.TryGetCanceledTouchPointer(raw) is { } canceledPointer
            && ReferenceEquals(canceledPointer, _owner))
        {
            CancelActiveGesture();
        }
    }

    private sealed class RawInputPreProcessObserver(PreviewGridSplitter owner) : IObserver<RawInputEventArgs>
    {
        public void OnNext(RawInputEventArgs value) => owner.OnRawInputPreProcess(value);
        public void OnError(Exception error) { }
        public void OnCompleted() { }
    }

    // Avalonia 12.1 的 TouchDevice.ProcessRawEvent 在处理 RawPointerEventType.TouchCancel 时直接移除指针并
    // 调用 Capture(null)，将其折叠为普通 PointerCaptureLost。通过 InputManager.PreProcess 在设备消费前
    // 识别明确 TouchCancel 并校验指针引用，既区分明确取消与普通丢捕获，又不影响非拥有触摸指针。
    //
    // 上述成员在 Avalonia 12.1.0 都属于 [PrivateApi]，在仓库当前的引用程序集与零警告构建约束下
    // 编译期不可见，只能用反射委托取值。这处对 Avalonia 私有输入管线的依赖登记在 ARCHITECTURE.md
    // §7 已知局限 B7，由 PreviewHeightInputTests 的原始触摸回归在运行时验证。
    private static class RawTouchCancelBridge
    {
        private static readonly Func<IInputManager?>? GetInputManagerInstance;
        private static readonly Func<IInputManager, IObservable<RawInputEventArgs>>? GetPreProcess;
        private static readonly Func<RawPointerEventArgs, RawPointerEventType>? GetPointerEventType;
        private static readonly Func<RawInputEventArgs, IInputDevice?>? GetInputDevice;
        private static readonly Func<IPointerDevice, RawPointerEventArgs, IPointer?>? TryGetPointer;

        static RawTouchCancelBridge()
        {
            var inputManagerType = FindInputManagerType();
            var instanceGetter = inputManagerType?.GetProperty("Instance", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)?.GetMethod;
            var preProcessGetter = typeof(IInputManager).GetProperty("PreProcess", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetMethod;
            var typeGetter = typeof(RawPointerEventArgs).GetProperty("Type", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetMethod;
            var deviceGetter = typeof(RawInputEventArgs).GetProperty("Device", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetMethod;
            var tryGetPointerMethod = typeof(IPointerDevice).GetMethod("TryGetPointer", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, [typeof(RawPointerEventArgs)]);

            if (instanceGetter is null || preProcessGetter is null || typeGetter is null || deviceGetter is null || tryGetPointerMethod is null)
                return;

            GetInputManagerInstance = instanceGetter.CreateDelegate<Func<IInputManager?>>();
            GetPreProcess = preProcessGetter.CreateDelegate<Func<IInputManager, IObservable<RawInputEventArgs>>>();
            GetPointerEventType = typeGetter.CreateDelegate<Func<RawPointerEventArgs, RawPointerEventType>>();
            GetInputDevice = deviceGetter.CreateDelegate<Func<RawInputEventArgs, IInputDevice?>>();
            TryGetPointer = tryGetPointerMethod.CreateDelegate<Func<IPointerDevice, RawPointerEventArgs, IPointer?>>();
        }

        // 按接口的唯一实现定位 IInputManager 的实现类：找不到或有歧义时返回 null，此时不订阅。
        private static Type? FindInputManagerType()
        {
            // 个别类型加载失败不影响定位其余类型：ReflectionTypeLoadException.Types 保留已加载的部分。
            Type?[] candidates;
            try
            {
                candidates = typeof(IInputManager).Assembly.GetTypes();
            }
            catch (ReflectionTypeLoadException ex)
            {
                candidates = ex.Types;
            }

            Type? implementation = null;
            foreach (var candidate in candidates)
            {
                if (candidate is null
                    || !candidate.IsClass
                    || candidate.IsAbstract
                    || !typeof(IInputManager).IsAssignableFrom(candidate))
                {
                    continue;
                }

                if (implementation is not null)
                    return null;

                implementation = candidate;
            }

            return implementation;
        }

        internal static IDisposable? Subscribe(IObserver<RawInputEventArgs> observer)
        {
            if (GetInputManagerInstance is null || GetPreProcess is null)
                return null;

            return GetInputManagerInstance() is { } manager
                ? GetPreProcess(manager).Subscribe(observer)
                : null;
        }

        internal static IPointer? TryGetCanceledTouchPointer(RawPointerEventArgs raw)
        {
            if (GetPointerEventType is null || GetInputDevice is null || TryGetPointer is null)
                return null;

            if (GetPointerEventType(raw) != RawPointerEventType.TouchCancel)
                return null;

            return GetInputDevice(raw) is IPointerDevice pointerDevice
                ? TryGetPointer(pointerDevice, raw)
                : null;
        }
    }
}
