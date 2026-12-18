/**
 * 图片查看器代码后置（Lightbox 叠加层）。
 * 职责：设置数据上下文与焦点、处理键盘快捷键，播放首图入场动画与关闭淡出动画，
 *      承担滚轮缩放 / 翻页（按设置；Ctrl + 滚轮始终缩放）、按住拖动平移、
 *      双击缩放、按缩放首选项应用打开时缩放，以及底部工具栏显隐调度；
 *      工具栏的放映按钮为移交入口，点击后由外壳接管放映（本页不持有放映状态）。
 * 复用约定：视图模型由依赖注入提供，页面不持有图片数据，全部通过绑定获取；
 *          页面由独立查看器窗口（ImageViewerWindow）承载，关闭统一经 Owner.Close() 收口，
 *          Closed 摘除内容后 Unloaded 负责清理；
 *          全屏/窗口两种形态共用本页同一套组件；全屏态无边框用 Esc 关闭，窗口态由系统标题栏按钮接管。
 * 关键约束：动画目标直接取元素对象而非 TargetName（namescope 解析失败即静默无动画），
 *          入场动画每轮前必须复位起始值（FillBehavior 默认 HoldEnd 会保留上一轮终值）；
 *          TransformGroup 声明顺序必须为 Translate→Rotate→Scale，平移位于缩放之前，屏幕位移需除以缩放比；
 *          指针坐标一律以无变换的视口容器 ViewportGrid 为参照、平移范围由解析式算出——变换挂在元素自身时，
 *          相对该元素取坐标或求包围盒都描述不了它自身的变换（钳制会退化为恒定归零）；
 *          缩放统一以视口中心为锚点，公式须计入 RenderTransformOrigin(0.5,0.5) 的视口中心项；
 *          缩放动画按对数弹簧积分，连滚改目标时保留速度，平移每帧按锚点重算并严格钳制边界；
 *          工具栏淡出计时在指针悬停于工具栏上时必须暂停，否则无法点击栏内按钮；
 *          手型光标必须挂在图像宿主的 ProtectedCursor 上，窗口消息方案只作用于非客户区。
 */

using System;
using System.ComponentModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using ZhaiPhotos.Core.Models;
using ZhaiPhotos.Services;
using ZhaiPhotos.ViewModels;
using Windows.Foundation;
using Windows.System;
using DispatcherQueueTimer = Microsoft.UI.Dispatching.DispatcherQueueTimer;

namespace ZhaiPhotos.Views;

/// <summary>图片查看器页。</summary>
public sealed partial class ImageViewerPage : Page
{
    /// <summary>首图入场动画时长。</summary>
    private static readonly Duration EntryDuration = new(TimeSpan.FromMilliseconds(250));

    /// <summary>关闭时内容淡出时长。</summary>
    private static readonly Duration CloseFadeDuration = new(TimeSpan.FromMilliseconds(150));

    /// <summary>工具栏淡入淡出时长。</summary>
    private static readonly Duration ToolbarFadeDuration = new(TimeSpan.FromMilliseconds(150));

    /// <summary>转场动画时长。</summary>
    private static readonly Duration TransitionDuration = new(TimeSpan.FromMilliseconds(280));

    /// <summary>滚轮翻页节流：触摸板平滑滚动会连发大量小 delta，窗口期内忽略，250ms 至多翻一张。</summary>
    private static readonly TimeSpan WheelNavigateThrottle = TimeSpan.FromMilliseconds(250);

    /// <summary>上次滚轮翻页时刻（UTC），与 WheelNavigateThrottle 配合实现节流。</summary>
    private DateTimeOffset _lastWheelNavigateUtc;

    /// <summary>「按实际大小」是否在等视口布局就绪后重试（SizeChanged 只挂一次）。</summary>
    private bool _initialZoomPendingLayout;

    /// <summary>首图入场的起始缩放比。</summary>
    private const double EntryStartScale = 0.9;

    /// <summary>点击与拖动的位移判定阈值（逻辑像素）。</summary>
    private const double DragThreshold = 4;

    /// <summary>工具栏无操作自动淡出的时长（毫秒）。</summary>
    private const int ToolbarAutoHideMilliseconds = 3000;

    private readonly DispatcherQueueTimer _toolbarHideTimer;

    private bool _isToolbarVisible;
    private bool _hasEntryAnimationPlayed;
    private bool _isPointerPressed;
    private bool _isDragging;
    private bool _isClosing;
    private Point _pressPoint;

    /// <summary>拖动基准点（屏幕空间）：增量一律由「基准点 + 总位移」算出，不做逐帧累加。</summary>
    private Point _dragStartPoint;

    /// <summary>拖动基准平移量；与 <see cref="_dragStartPoint"/> 配对，钳制到边界时整体重设。</summary>
    private double _dragStartPanX;
    private double _dragStartPanY;

    /// <summary>关闭淡出动画实例；HoldEnd 会把根层 Opacity 钉在 0，下次打开前必须 Stop。</summary>
    private Storyboard? _closeStoryboard;

    /// <summary>缩放弹簧的目标缩放、起点缩放、锚点与起始平移；弹簧本体按对数缩放积分。</summary>
    private double _zoomAnimFrom;
    private double _zoomAnimTo;
    private Point _zoomAnimAnchor;
    private ViewportPan _zoomAnimStartPan = new(0, 0);
    private ViewportSpringState _zoomSpring = ViewportSpring.Start(0);
    private DateTimeOffset _zoomAnimLastUtc;
    private bool _isZoomAnimating;

    /// <summary>初始化图片查看器页。</summary>
    /// <param name="viewModel">查看器视图模型，由依赖注入提供。</param>
    public ImageViewerPage(ImageViewerViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);

        ViewModel = viewModel;
        DataContext = viewModel;

        InitializeComponent();

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        KeyDown += OnKeyDown;

        // 本页与视图模型同为 DI 单例、生命周期一致，故不在 Unloaded 里退订；
        // 若日后续任一方改为瞬态，必须在此配对退订，否则页面实例会被事件长期持有。
        ViewModel.TransitionRequested += OnTransitionRequested;
        ViewModel.PropertyChanged += OnViewerPropertyChanged;

        _toolbarHideTimer = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread().CreateTimer();
        _toolbarHideTimer.Interval = TimeSpan.FromMilliseconds(ToolbarAutoHideMilliseconds);
        _toolbarHideTimer.IsRepeating = false;
        _toolbarHideTimer.Tick += (_, _) => HideToolbar();
    }

    /// <summary>查看器视图模型。</summary>
    public ImageViewerViewModel ViewModel { get; }

    /// <summary>承载本页的查看器窗口；关闭查看器统一经它收口（Close 触发本页 Unloaded 清理）。</summary>
    public ImageViewerWindow? Owner { get; set; }

    /// <summary>
    /// 按窗口形态切换背景：全屏态隐藏主题背景层以透出亚克力，窗口态显示跟随 RequestedTheme 的纯色背景。
    /// </summary>
    /// <param name="isFullscreen">是否处于全屏形态。</param>
    public void ApplyWindowBackdrop(bool isFullscreen) =>
        WindowBackdrop.Visibility = isFullscreen ? Visibility.Collapsed : Visibility.Visible;

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        // 获得焦点后键盘快捷键（左右翻页、空格播放）才会命中本页面。
        Focus(FocusState.Programmatic);
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        StopZoomAnimation();
        _toolbarHideTimer.Stop();
        _isPointerOverImage = false;
        _isDragging = false;
        UpdateCursor();
    }

    private void OnRotateRightClick(object sender, RoutedEventArgs e) => ViewModel.RotateRight();

    /// <summary>
    /// 关闭查看器：图片从 100% 缩回 90% 并整体渐隐（入场动画的逆过程），
    /// 完成后关闭窗口；关闭动画进行中忽略重复触发。
    /// </summary>
    private void CloseWithFade()
    {
        if (_isClosing)
        {
            return;
        }

        _isClosing = true;
        StopZoomAnimation();
        _toolbarHideTimer.Stop();

        // 不设 From：从当前透明度/缩放开始。HoldEnd 会在播完后把根层 Opacity 钉在 0、
        // 缩放钉在 0.9——页面为跨窗口复用的单例，该 storyboard 实例必须存字段，
        // 供下次 BeginOpen 时 Stop 以清除残留。
        var storyboard = new Storyboard { Duration = CloseFadeDuration };
        storyboard.Children.Add(TransitionAnimationFactory.CreateDoubleAnimation(RootLayer, "Opacity", null, 0, CloseFadeDuration));
        storyboard.Children.Add(TransitionAnimationFactory.CreateDoubleAnimation(EntryScaleTransform, "ScaleX", null, EntryStartScale, CloseFadeDuration));
        storyboard.Children.Add(TransitionAnimationFactory.CreateDoubleAnimation(EntryScaleTransform, "ScaleY", null, EntryStartScale, CloseFadeDuration));

        void OnCompleted(object? sender, object e)
        {
            storyboard.Completed -= OnCompleted;
            Owner?.Close();
        }

        storyboard.Completed += OnCompleted;
        _closeStoryboard = storyboard;
        storyboard.Begin();
    }

    /// <summary>打开查看器：复位入场状态，等待首图就绪播放入场动画；与首图解码并行。</summary>
    public void BeginOpen()
    {
        _hasEntryAnimationPlayed = false;

        // 页面是跨窗口复用的单例：上一次关闭淡出的 HoldEnd（根层 Opacity=0）与关闭中
        // 标志都会残留，不复位则新窗口整层透明（只显示窗口不显示图片）且 Esc 无法关闭。
        // HoldEnd 生效时本地赋值无效，必须先 Stop 旧 storyboard 清除其钉住效果。
        _closeStoryboard?.Stop();
        _closeStoryboard = null;
        StopZoomAnimation();
        _isClosing = false;
        RootLayer.Opacity = 1;

        // 工具栏恢复默认隐藏态；平移与入场变换复位（HoldEnd 会保留上一轮终值）。
        _isToolbarVisible = false;
        ToolbarRoot.Opacity = 0;
        ToolbarRoot.IsHitTestVisible = false;
        _toolbarHideTimer.Stop();
        PanTransform.X = 0;
        PanTransform.Y = 0;
        DisplayImageElement.Opacity = 0;
        EntryScaleTransform.ScaleX = EntryStartScale;
        EntryScaleTransform.ScaleY = EntryStartScale;
        UpdateFailedHint();

        // 背景层随当前窗口形态就位（窗口在 BeginOpen 前已 ApplyWindowMode）。
        ApplyWindowBackdrop(Owner?.IsFullscreen ?? true);

        // 新窗口激活后焦点可能落在别处，重聚本页保证键盘快捷键可用。
        Focus(FocusState.Programmatic);
    }

    /// <summary>首图入场：图像淡入并从 90% 放大到 100%，每次打开只播一次。</summary>
    private void PlayEntryAnimation()
    {
        _hasEntryAnimationPlayed = true;

        var storyboard = new Storyboard { Duration = EntryDuration };
        storyboard.Children.Add(TransitionAnimationFactory.CreateDoubleAnimation(DisplayImageElement, "Opacity", 0, 1, EntryDuration));
        storyboard.Children.Add(TransitionAnimationFactory.CreateDoubleAnimation(EntryScaleTransform, "ScaleX", EntryStartScale, 1.0, EntryDuration));
        storyboard.Children.Add(TransitionAnimationFactory.CreateDoubleAnimation(EntryScaleTransform, "ScaleY", EntryStartScale, 1.0, EntryDuration));
        storyboard.Begin();
    }

    /// <summary>视图模型属性变化：缩放/旋转后钳制平移；首图就绪播入场动画或更新失败提示。</summary>
    private void OnViewerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(ViewModel.Zoom):
                ClampPan();
                UpdateCursor();
                break;

            case nameof(ViewModel.RotationDegrees):
                ClampPan();
                break;

            case nameof(ViewModel.DisplayImage):
                if (!_hasEntryAnimationPlayed)
                {
                    if (ViewModel.DisplayImage is not null)
                    {
                        PlayEntryAnimation();
                    }
                }
                else
                {
                    UpdateFailedHint();
                }

                break;

            case nameof(ViewModel.SourceImage):
                ApplyInitialZoomIfNeeded();
                break;

            case nameof(ViewModel.CurrentItem):
                // 切图会重置缩放几何，未结束的动画帧不得再回写上一张的平移。
                StopZoomAnimation();

                if (ViewModel.ViewerInitialZoom == ViewerInitialZoom.ActualSize)
                {
                    // 切图瞬间用元数据宽高预应用实际大小（全图尚未解码），消除「先适应窗口再放大」的跳变。
                    var approxZoom = GetActualSizeZoomFromMetadata();

                    if (approxZoom is not null)
                    {
                        ViewModel.SetZoom(approxZoom.Value);
                    }
                }

                break;

            case nameof(ViewModel.ViewerInitialZoom):
                StopZoomAnimation();
                ApplyInitialZoomForSettingChange();
                break;
        }
    }

    /// <summary>失败提示仅在首图已就绪过、且当前无任何可显示图像时出现（加载期间静默）。</summary>
    private void UpdateFailedHint() =>
        FailedHint.Visibility = !_hasEntryAnimationPlayed || ViewModel.DisplayImage is not null
            ? Visibility.Collapsed
            : Visibility.Visible;

    /// <summary>显示工具栏并重置自动淡出计时。</summary>
    private void ShowToolbar()
    {
        _isToolbarVisible = true;
        ToolbarRoot.IsHitTestVisible = true;

        var storyboard = new Storyboard { Duration = ToolbarFadeDuration };
        storyboard.Children.Add(TransitionAnimationFactory.CreateDoubleAnimation(ToolbarRoot, "Opacity", null, 1, ToolbarFadeDuration));
        storyboard.Begin();

        RestartToolbarHideTimer();
    }

    /// <summary>隐藏工具栏。</summary>
    private void HideToolbar()
    {
        if (!_isToolbarVisible)
        {
            return;
        }

        _isToolbarVisible = false;
        _toolbarHideTimer.Stop();
        ToolbarRoot.IsHitTestVisible = false;

        var storyboard = new Storyboard { Duration = ToolbarFadeDuration };
        storyboard.Children.Add(TransitionAnimationFactory.CreateDoubleAnimation(ToolbarRoot, "Opacity", null, 0, ToolbarFadeDuration));
        storyboard.Begin();
    }

    private void ToggleToolbar()
    {
        if (_isToolbarVisible)
        {
            HideToolbar();
        }
        else
        {
            ShowToolbar();
        }
    }

    private void RestartToolbarHideTimer()
    {
        _toolbarHideTimer.Stop();
        _toolbarHideTimer.Start();
    }

    private void OnToolbarPointerEntered(object sender, PointerRoutedEventArgs e) => _toolbarHideTimer.Stop();

    private void OnToolbarPointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (_isToolbarVisible)
        {
            RestartToolbarHideTimer();
        }
    }

    private void OnImageHostPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!e.GetCurrentPoint(ImageHost).Properties.IsLeftButtonPressed)
        {
            return;
        }

        // 拖拽与缩放动画共用 PanTransform：按下即冻结动画，避免逐帧回写覆盖拖动位移。
        StopZoomAnimation();

        _isPointerPressed = true;
        _isPointerOverImage = true;
        _isDragging = false;
        UpdateCursor();
        _pressPoint = GetScreenPoint(e);
        _dragStartPoint = _pressPoint;
        _dragStartPanX = PanTransform.X;
        _dragStartPanY = PanTransform.Y;
        ImageHost.CapturePointer(e.Pointer);
    }

    private void OnImageHostPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        _isPointerOverImage = true;
        UpdateCursor();

        if (!_isPointerPressed)
        {
            return;
        }

        var point = GetScreenPoint(e);

        if (!_isDragging)
        {
            if (Distance(point, _pressPoint) < DragThreshold)
            {
                return;
            }

            // 未放大时图像不溢出视口，无平移余地，拖动无意义。
            if (ViewModel.Zoom <= 1.001)
            {
                return;
            }

            // 进入拖动时重置基准：阈值内的微小位移不计入本次拖动。
            _isDragging = true;
            UpdateCursor();
            _dragStartPoint = point;
            _dragStartPanX = PanTransform.X;
            _dragStartPanY = PanTransform.Y;
        }

        // 「基准 + 总位移」而非逐帧累加：累加会把参照系自身的位移重复计入；
        // 到边界后继续累加还会让回拖先抵消掉超出的部分（表现为拖不动）。
        // PanTransform 位于缩放之前，屏幕位移等于 pan×zoom；拖拽按缩放比换算才能与指针 1:1 跟随。
        var dragZoom = ViewModel.Zoom;
        var desiredX = _dragStartPanX + (point.X - _dragStartPoint.X) / dragZoom;
        var desiredY = _dragStartPanY + (point.Y - _dragStartPoint.Y) / dragZoom;

        PanTransform.X = desiredX;
        PanTransform.Y = desiredY;
        ClampPan();

        // 钳制改写了位置说明已到边界：把基准重设为当前状态，回拖立即响应。
        if (Math.Abs(PanTransform.X - desiredX) > 0.001
            || Math.Abs(PanTransform.Y - desiredY) > 0.001)
        {
            _dragStartPoint = point;
            _dragStartPanX = PanTransform.X;
            _dragStartPanY = PanTransform.Y;
        }

        e.Handled = true;
    }

    private void OnImageHostPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_isPointerPressed)
        {
            return;
        }

        _isPointerPressed = false;
        ImageHost.ReleasePointerCapture(e.Pointer);

        if (_isDragging)
        {
            _isDragging = false;
            UpdateCursor();
            return;
        }

        // 位移超阈值视为滑动而非点击，不触发显隐。
        if (Distance(GetScreenPoint(e), _pressPoint) >= DragThreshold)
        {
            return;
        }

        // 点击任意处（图像或空白）统一呼出工具栏；关闭只走 Esc 与右上角关闭按钮，防误触。
        ToggleToolbar();
    }

    private void OnImageHostPointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        _isPointerPressed = false;
        _isDragging = false;
        UpdateCursor();
    }

    /// <summary>滚轮：按设置在缩放与翻页之间切换；Ctrl + 滚轮始终缩放，与设置无关。</summary>
    /// <remarks>滚轮不唤出工具栏：缩放与翻页都是连续操作，工具栏反复弹出会遮挡图像。</remarks>
    private void OnImageHostPointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        var delta = e.GetCurrentPoint(ImageHost).Properties.MouseWheelDelta;

        if (delta != 0)
        {
            if (ViewModel.ViewerWheelMode == ViewerWheelMode.Navigate && !IsCtrlPressed())
            {
                HandleWheelNavigation(delta);
            }
            else
            {
                var factor = delta > 0
                    ? ImageViewerViewModel.ZoomStep
                    : 1 / ImageViewerViewModel.ZoomStep;

                // 连滚时以动画目标为基准累乘，保证连续滚动的每一格都生效。
                var baseZoom = _isZoomAnimating ? _zoomAnimTo : ViewModel.Zoom;
                ZoomAt(baseZoom * factor, GetViewportCenter());
            }
        }

        e.Handled = true;
    }

    /// <summary>Ctrl 是否按下。</summary>
    private static bool IsCtrlPressed() =>
        InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

    /// <summary>滚轮翻页：向下滚下一张、向上滚上一张。</summary>
    /// <remarks>
    /// 节流：触摸板平滑滚动会连发大量小 delta，250ms 内只接受一次，避免一次滚动连翻多张。
    /// </remarks>
    private void HandleWheelNavigation(double delta)
    {
        var now = DateTimeOffset.UtcNow;

        if (now - _lastWheelNavigateUtc < WheelNavigateThrottle)
        {
            return;
        }

        _lastWheelNavigateUtc = now;

        _ = delta < 0
            ? ViewModel.GoNextCommand.ExecuteAsync(null)
            : ViewModel.GoPreviousCommand.ExecuteAsync(null);
    }

    /// <summary>按目标缩放比启动或重定目标缩放弹簧，保持锚点处的图像点不动。</summary>
    /// <param name="targetZoom">目标缩放比。</param>
    /// <param name="anchor">锚点（屏幕空间坐标）；本页统一传视口中心。</param>
    /// <remarks>
    /// 对数缩放弹簧让缩放感知保持乘性一致，细小滚轮增量与大幅双击缩放手感统一；
    /// 连滚只改目标并保留速度，快速连续滚动会顺滑滑行。每次重定目标都把锚点基准重置为当前可见状态，
    /// 避免动画中途改目标时按旧基准回跳。
    /// </remarks>
    private void ZoomAt(double targetZoom, Point anchor)
    {
        var target = ImageViewerViewModel.ClampZoom(targetZoom);

        if (Math.Abs(target - ViewModel.Zoom) < 0.0001 && !_isZoomAnimating)
        {
            return;
        }

        _zoomAnimFrom = ViewModel.Zoom;
        _zoomAnimTo = target;
        _zoomAnimAnchor = anchor;
        _zoomAnimStartPan = new ViewportPan(PanTransform.X, PanTransform.Y);
        _zoomSpring = new ViewportSpringState(Math.Log(ViewModel.Zoom), _zoomSpring.Velocity);

        if (!_isZoomAnimating)
        {
            _zoomAnimLastUtc = DateTimeOffset.UtcNow;
            _isZoomAnimating = true;
            CompositionTarget.Rendering += OnZoomAnimRendering;
        }
    }

    /// <summary>缩放弹簧帧：按对数目标推进弹簧，逐帧重算锚点平移并严格钳制边界。</summary>
    /// <remarks>
    /// 缩放文本、按钮可用态与画面共用 ViewModel.Zoom；平移每帧由动画起点基准和当前缩放重算，
    /// 不做逐帧累加。弹簧到达目标后精确落到目标值再摘除 Rendering 回调，空闲时不占帧。
    /// </remarks>
    private void OnZoomAnimRendering(object? sender, object e)
    {
        var now = DateTimeOffset.UtcNow;
        var deltaSeconds = (now - _zoomAnimLastUtc).TotalSeconds;
        _zoomAnimLastUtc = now;

        var targetLog = Math.Log(_zoomAnimTo);
        var state = ViewportSpring.Step(_zoomSpring, targetLog, deltaSeconds);
        var rawZoom = Math.Exp(state.Position);
        var zoom = ImageViewerViewModel.ClampZoom(rawZoom);

        // 到达缩放上下限时清掉向外速度，避免弹簧在边界外空转。
        if (Math.Abs(zoom - rawZoom) > 0.0000001)
        {
            state = ViewportSpring.Start(Math.Log(zoom));
        }

        _zoomSpring = state;
        ViewModel.SetZoom(zoom);
        ApplyZoomPan(zoom);

        if (ViewportSpring.IsSettled(state, targetLog))
        {
            ViewModel.SetZoom(_zoomAnimTo);
            ApplyZoomPan(_zoomAnimTo);
            StopZoomAnimation();
        }
    }

    /// <summary>按当前动画帧的缩放比重算锚点平移。</summary>
    private void ApplyZoomPan(double zoom)
    {
        var viewport = new Size(ImageHost.ActualWidth, ImageHost.ActualHeight);
        var pan = ImageViewportMath.ComputeZoomedPan(
            _zoomAnimStartPan, _zoomAnimAnchor, _zoomAnimFrom, zoom, viewport);
        PanTransform.X = pan.X;
        PanTransform.Y = pan.Y;
        ClampPan();
    }

    /// <summary>冻结缩放动画并摘除逐帧回调；拖拽、切图与关闭前调用，避免争抢 PanTransform。</summary>
    private void StopZoomAnimation()
    {
        if (!_isZoomAnimating)
        {
            return;
        }

        CompositionTarget.Rendering -= OnZoomAnimRendering;
        _isZoomAnimating = false;
        _zoomAnimTo = ViewModel.Zoom;
        _zoomSpring = ViewportSpring.Start(Math.Log(ViewModel.Zoom));
    }

    /// <summary>双击在适应窗口与 100% 实际像素之间切换，以视口中心为锚。</summary>
    private void OnImageHostDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        var contentRect = GetImageContentRect();

        if (contentRect.IsEmpty)
        {
            return;
        }

        double targetZoom;

        if (ViewModel.Zoom > 1.001)
        {
            targetZoom = 1.0;
        }
        else
        {
            var actualSizeZoom = GetActualSizeZoom();

            if (actualSizeZoom is null)
            {
                return;
            }

            // 100% 实际像素：内容显示宽度与位图像素宽之比即目标缩放比。
            targetZoom = actualSizeZoom.Value;
        }

        ZoomAt(targetZoom, GetViewportCenter());
        e.Handled = true;
    }

    /// <summary>工具栏放大：以视口中心为锚点，与滚轮共用弹簧动画。</summary>
    private void OnZoomInClick(object sender, RoutedEventArgs e)
    {
        var baseZoom = _isZoomAnimating ? _zoomAnimTo : ViewModel.Zoom;
        ZoomAt(baseZoom * ImageViewerViewModel.ZoomStep, GetViewportCenter());
    }

    /// <summary>工具栏缩小：以视口中心为锚点，与滚轮共用弹簧动画。</summary>
    private void OnZoomOutClick(object sender, RoutedEventArgs e)
    {
        var baseZoom = _isZoomAnimating ? _zoomAnimTo : ViewModel.Zoom;
        ZoomAt(baseZoom / ImageViewerViewModel.ZoomStep, GetViewportCenter());
    }

    /// <summary>工具栏适应窗口：以视口中心为锚点回到 100% 视图。</summary>
    private void OnResetZoomClick(object sender, RoutedEventArgs e) =>
        ZoomAt(1.0, GetViewportCenter());

    /// <summary>缩放首选项变更即时生效：适应窗口立即复位当前图；实际大小立即应用到当前图。</summary>
    private void ApplyInitialZoomForSettingChange()
    {
        if (ViewModel.ViewerInitialZoom == ViewerInitialZoom.FitToWindow)
        {
            PanTransform.X = 0;
            PanTransform.Y = 0;
            ViewModel.SetZoom(1.0);
            ClampPan();
            return;
        }

        // 切到实际大小：全图已就绪用精确值，否则退回元数据宽高近似（SourceImage 就绪时会被校正）。
        var targetZoom = GetActualSizeZoom() ?? GetActualSizeZoomFromMetadata();

        if (targetZoom is null)
        {
            return;
        }

        ViewModel.SetZoom(targetZoom.Value);
        ClampPan();
    }

    /// <summary>用索引库元数据宽高估算 100% 缩放比；宽高未回填或视口未就绪返回 null。</summary>
    /// <remarks>口径与 GetImageContentRect 一致（Uniform 适配），未计 EXIF 显示旋转，与双击 100% 同口径。</remarks>
    private double? GetActualSizeZoomFromMetadata()
    {
        var item = ViewModel.CurrentItem;

        if (item?.Width is not int pixelWidth || pixelWidth <= 0
            || item.Height is not int pixelHeight || pixelHeight <= 0
            || ImageHost.ActualWidth <= 0
            || ImageHost.ActualHeight <= 0)
        {
            return null;
        }

        double imageAspect = (double)pixelWidth / pixelHeight;
        double viewAspect = ImageHost.ActualWidth / ImageHost.ActualHeight;
        double contentWidth = imageAspect > viewAspect
            ? ImageHost.ActualWidth
            : ImageHost.ActualHeight * imageAspect;

        return pixelWidth / contentWidth;
    }

    /// <summary>100% 实际像素对应的缩放比（位图像素宽与内容显示宽之比）；图像未就绪返回 null。</summary>
    /// <remarks>与双击的 100% 同一口径，均未计显示旋转：横向旋转后 100% 以原宽为准，可接受。</remarks>
    private double? GetActualSizeZoom()
    {
        var contentRect = GetImageContentRect();

        if (contentRect.IsEmpty
            || ViewModel.DisplayImage is not BitmapImage bitmap
            || bitmap.PixelWidth == 0)
        {
            return null;
        }

        return bitmap.PixelWidth / contentRect.Width;
    }

    /// <summary>按缩放首选项应用打开时缩放：适应窗口已在装载时复位，此处只处理「按实际大小」。</summary>
    /// <remarks>
    /// 只在全分辨率图就绪（SourceImage 赋值）时应用——低清预览先到，按它的像素宽换算 100% 会错；
    /// 平移先归零再钳制，实际大小从居中状态起步，与适应窗口的复位语义一致。
    /// </remarks>
    private void ApplyInitialZoomIfNeeded()
    {
        if (ViewModel.ViewerInitialZoom != ViewerInitialZoom.ActualSize
            || ViewModel.SourceImage is null)
        {
            return;
        }

        var targetZoom = GetActualSizeZoom();

        if (targetZoom is null)
        {
            // 视口尚未完成首次布局（ActualWidth 为 0，缓存命中时图片可能快于布局就绪）：
            // 挂一次 SizeChanged 等布局就绪后重试，避免初始缩放静默丢失。
            if (!_initialZoomPendingLayout)
            {
                _initialZoomPendingLayout = true;
                ImageHost.SizeChanged += OnImageHostSizeChangedForInitialZoom;
            }

            return;
        }

        PanTransform.X = 0;
        PanTransform.Y = 0;
        ViewModel.SetZoom(targetZoom.Value);
        ClampPan();
    }

    /// <summary>布局就绪后的初始缩放重试入口：一次性退订，防止窗口缩放时反复触发。</summary>
    private void OnImageHostSizeChangedForInitialZoom(object sender, SizeChangedEventArgs e)
    {
        ImageHost.SizeChanged -= OnImageHostSizeChangedForInitialZoom;
        _initialZoomPendingLayout = false;
        ApplyInitialZoomIfNeeded();
    }

    /// <summary>图像内容在视口中的实际显示矩形（Uniform 适配后的区域，未含 RenderTransform）。</summary>
    private Rect GetImageContentRect()
    {
        if (ViewModel.DisplayImage is not BitmapImage bitmap
            || bitmap.PixelWidth == 0
            || bitmap.PixelHeight == 0
            || ImageHost.ActualWidth <= 0
            || ImageHost.ActualHeight <= 0)
        {
            return Rect.Empty;
        }

        double viewWidth = ImageHost.ActualWidth;
        double viewHeight = ImageHost.ActualHeight;
        double imageAspect = (double)bitmap.PixelWidth / bitmap.PixelHeight;
        double viewAspect = viewWidth / viewHeight;

        double contentWidth = imageAspect > viewAspect ? viewWidth : viewHeight * imageAspect;
        double contentHeight = imageAspect > viewAspect ? viewWidth / imageAspect : viewHeight;

        return new Rect(
            (viewWidth - contentWidth) / 2,
            (viewHeight - contentHeight) / 2,
            contentWidth,
            contentHeight);
    }

    /// <summary>
    /// 钳制平移：由「内容缩放后的尺寸与视口的差值」直接算出可视范围，未超出时归零（居中）。
    /// </summary>
    /// <remarks>
    /// 不用 TransformToVisual 求包围盒：平移/旋转/缩放就挂在 ImageHost 自身，而
    /// TransformToVisual 的结果不含目标元素自身的 RenderTransform，
    /// 以它为参照求出的包围盒恒为「适应窗口」时的尺寸，钳制结果永远为 0（每次拖动都被归位）。
    /// 旋转 90°/270° 时视觉宽高互换（TransformGroup 先缩放后旋转），故此处交换宽高。
    /// </remarks>
    private void ClampPan()
    {
        var contentRect = GetImageContentRect();

        if (contentRect.IsEmpty)
        {
            PanTransform.X = 0;
            PanTransform.Y = 0;
            return;
        }

        var next = ImageViewportMath.ClampPan(
            new ViewportPan(PanTransform.X, PanTransform.Y),
            new Size(contentRect.Width, contentRect.Height),
            new Size(ImageHost.ActualWidth, ImageHost.ActualHeight),
            ViewModel.RotationDegrees,
            ViewModel.Zoom);

        PanTransform.X = next.X;
        PanTransform.Y = next.Y;
    }

    /// <summary>视口中心在视口坐标系中的位置；所有缩放均以此点为锚。</summary>
    private Point GetViewportCenter() => new(ImageHost.ActualWidth / 2, ImageHost.ActualHeight / 2);

    /// <summary>指针在视口坐标系中的位置（视口左上角为原点）。</summary>
    /// <remarks>
    /// 参照元素必须是**无 RenderTransform 且与图像视口等宽的祖先**：ViewportGrid 铺满整窗且自身不变换；
    /// 相对 ImageHost 取坐标时其结果不含 ImageHost 自身的变换，拖动增量与缩放锚点会因此与真实屏幕位移不一致。
    /// 以 RootLayer 为参照则会把窗口态拖动条的高度计入锚点，与视口中心错位。
    /// </remarks>
    private Point GetScreenPoint(PointerRoutedEventArgs e) =>
        e.GetCurrentPoint(ViewportGrid).Position;

    private static double Distance(Point a, Point b)
    {
        double dx = a.X - b.X;
        double dy = a.Y - b.Y;
        return Math.Sqrt((dx * dx) + (dy * dy));
    }

    /// <summary>新图可显示时由视图模型发起转场请求。</summary>
    private void OnTransitionRequested(object? sender, EventArgs e)
    {
        // 请求发自解码 await 之后，彼时可能已在线程池线程，动画必须由 UI 线程播放。
        DispatcherQueue.TryEnqueue(BeginTransition);
    }

    /// <summary>按当前设置播放一次转场动画。</summary>
    private void BeginTransition()
    {
        // 位移按视口宽取比例：固定像素值对铺满窗口的图像观感是抖动而非滑动。
        var offset = PreviousImageElement.ActualWidth * TransitionAnimationFactory.SlideOffsetRatio;

        // 切换方式与幻灯片共用同一偏好：溶解在查看器里复用入场缩放层做推进，旧图无转场缩放层。
        var storyboard = ViewModel.TransitionMode switch
        {
            SlideShowTransitionMode.Fade => TransitionAnimationFactory.CreateFadeStoryboard(
                PreviousImageElement, DisplayImageElement, TransitionDuration),
            SlideShowTransitionMode.Dissolve => TransitionAnimationFactory.CreateDissolveStoryboard(
                PreviousImageElement, DisplayImageElement, EntryScaleTransform, null, TransitionDuration),
            _ => TransitionAnimationFactory.CreateSlideStoryboard(
                PreviousImageElement, PreviousImageTransform, DisplayImageElement, DisplayImageTransform, offset, TransitionDuration)
        };

        // 复位起始值：HoldEnd 会保留上一轮的终值，不复位则旧图一进场就是透明的。
        PreviousImageElement.Opacity = 1;
        DisplayImageElement.Opacity = 1;
        PreviousImageTransform.X = 0;
        DisplayImageTransform.X = 0;

        void OnCompleted(object? sender, object e)
        {
            storyboard.Completed -= OnCompleted;
            ViewModel.CompleteTransition();
        }

        storyboard.Completed += OnCompleted;
        storyboard.Begin();
    }

    private async void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        switch (e.Key)
        {
            case VirtualKey.Left:
                await ViewModel.GoPreviousCommand.ExecuteAsync(null);
                e.Handled = true;
                break;

            case VirtualKey.Right:
            case VirtualKey.Space:
                await ViewModel.GoNextCommand.ExecuteAsync(null);
                e.Handled = true;
                break;

            case VirtualKey.Escape:
                CloseWithFade();
                e.Handled = true;
                break;
        }
    }
}
