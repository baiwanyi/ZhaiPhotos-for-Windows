/**
 * 全屏无边框窗口基类。
 * 职责：提供沉浸式窗口宿主并支持「全屏 ↔ 窗口」双形态切换——放映页沿用手动无边框贴边铺满
 *      所在显示器；查看器沿用系统最大化语义，全屏态保留系统标题栏按钮组（中间按钮为还原，
 *      点击回窗口态），窗口态点击最大化进入全屏态；背景材质与页面内容由子类决定。
 * 复用约定：子类只负责设置 Content/Title/背景与关联回调，窗口形态初始化与切换收口在基类；
 *          系统最大化模式下窗口过程子类拦截 WM_SYSCOMMAND（SC_MAXIMIZE/SC_RESTORE），
 *          AppWindow.Changed 同步系统触发的最大化/还原并回调 OnWindowModeChanged。
 * 关键约束：Win11 会把带标题栏窗口的 ShowWindow(SW_MAXIMIZE) 裁剪回工作区，必须先在非最大化
 *          状态把窗口外框摆到完整显示器（含 DWM 隐形边框），再置 WS_MAXIMIZE 样式位并用
 *          SetWindowPlacement 写回还原矩形，否则无法覆盖任务栏或还原位置错乱；
 *          全屏态不得清掉 WS_CAPTION，否则系统标题栏按钮组不会绘制。
 */

using System;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Windows.Graphics;

namespace ZhaiPhotos.Views;

/// <summary>全屏无边框窗口基类：贴边、直角、图标与可选置顶。</summary>
public abstract class FullscreenWindowBase : Window
{
    /// <summary>MONITOR_DEFAULTTONEAREST：取窗口所在（最近的）显示器。</summary>
    private const uint MonitorDefaultToNearest = 2;

    /// <summary>GWL_STYLE 索引。</summary>
    private const int GwlStyle = -16;

    /// <summary>WM_SYSCOMMAND：系统菜单命令消息。</summary>
    private const uint WmSysCommand = 0x0112;

    /// <summary>SC_MAXIMIZE：系统最大化命令。</summary>
    private const uint ScMaximize = 0xF030;

    /// <summary>SC_RESTORE：系统还原命令。</summary>
    private const uint ScRestore = 0xF120;

    /// <summary>WS_MAXIMIZE 样式位：系统据此判定窗口处于最大化状态（IsZoomed、按钮为还原）。</summary>
    private const long WsMaximize = 0x01000000;

    /// <summary>WINDOWPLACEMENT.showCmd：以最大化形态展示（写回还原矩形时保持）。</summary>
    private const uint SwShowMaximized = 3;

    /// <summary>窗口过程子类 ID（单实例窗口只需一个固定值）。</summary>
    private const nuint SubclassId = 1;

    /// <summary>SM_CXSIZEFRAME：可调边框宽度。</summary>
    private const int SmCxSizeFrame = 32;

    /// <summary>SM_CXPADDEDBORDER：DWM 附加边框宽度。</summary>
    private const int SmCxPaddedBorder = 92;

    /// <summary>SetWindowPos 标志：不激活窗口。</summary>
    private const uint SwpNoActivate = 0x0010;

    /// <summary>窗口样式位：标题栏（含系统菜单）。</summary>
    private const long WsCaption = 0x00C00000;

    /// <summary>窗口样式位：可调整大小的粗边框（DWM 据此保留隐形 resize 边距）。</summary>
    private const long WsThickFrame = 0x00040000;

    /// <summary>SetWindowPos 标志：保持位置 / 尺寸 / Z 序不变，仅强制重算非客户区框架。</summary>
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpFrameChanged = 0x0020;

    /// <summary>DWM 属性：窗口角偏好（Win11）。</summary>
    private const int DwmWindowAttributeCornerPreference = 33;

    /// <summary>窗口角偏好值：禁用圆角（直角）。</summary>
    private const int DwmWindowCornerPreferenceDoNotRound = 1;

    /// <summary>窗口角偏好值：默认（Win11 按系统规则画圆角）。</summary>
    private const int DwmWindowCornerPreferenceDefault = 0;

    /// <summary>窗口态的默认宽度（逻辑尺寸按物理像素计）；显示器过小时钳制到工作区。</summary>
    private const int WindowedWidth = 1280;

    /// <summary>窗口态的默认高度。</summary>
    private const int WindowedHeight = 800;

    /// <summary>窗口态顶部拖动区高度（逻辑像素）。</summary>
    private const double TopDragHeight = 44;

    /// <summary>窗口态右上系统按钮组的预留宽度（逻辑像素）；子类划定拖动区时复用。</summary>
    protected const double SystemButtonReserve = 150;

    /// <summary>构造时确定的演示器引用；形态切换复用同一实例。</summary>
    private readonly OverlappedPresenter? _presenter;

    /// <summary>全屏态是否显示系统标题栏按钮组（无边框但保留标题栏按钮）。</summary>
    private readonly bool _showFullscreenSystemButtons;

    /// <summary>全屏态是否走系统最大化语义（窗口态点最大化也进入全屏态）。</summary>
    private readonly bool _useSystemMaximize;

    /// <summary>系统最大化模式下安装的窗口子类委托；字段持有防止 GC 回收。</summary>
    private readonly SubclassProc? _subclassProc;

    /// <summary>窗口态的还原矩形（屏幕物理像素）；切回窗口态时按此恢复。</summary>
    private RectInt32 _restoreRect;

    /// <summary>以全屏启动时等待首次激活后再置最大化样式位，避免显示前带样式被 Win11 拉回工作区。</summary>
    private bool _pendingInitialMaximize;

    /// <summary>程序化切换形态期间忽略 AppWindow.Changed，避免与系统状态同步互相递归。</summary>
    private bool _isApplyingMode;

    /// <summary>初始化沉浸式窗口：默认全屏并加载应用图标。</summary>
    /// <param name="isAlwaysOnTop">是否置顶；置顶后 z 序进入最高层。</param>
    /// <param name="showFullscreenSystemButtons">手动全屏路径是否显示系统标题栏按钮组；false 时完全无标题栏。</param>
    /// <param name="useSystemMaximize">全屏态改用系统最大化语义：显示系统按钮组、中间按钮为还原，窗口态最大化即进入全屏。</param>
    /// <param name="startFullscreen">创建时是否直接进入全屏态；false 直接以窗口态创建，避免先全屏再还原造成闪烁。</param>
    protected FullscreenWindowBase(
        bool isAlwaysOnTop = true,
        bool showFullscreenSystemButtons = false,
        bool useSystemMaximize = false,
        bool startFullscreen = true)
    {
        _showFullscreenSystemButtons = showFullscreenSystemButtons;
        _useSystemMaximize = useSystemMaximize;
        // unpackaged 应用标题栏/任务栏不会自动继承 exe 图标，与主窗口同一方式加载。
        var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico");
        if (File.Exists(iconPath))
        {
            AppWindow.SetIcon(iconPath);
        }

        // 模式 C：无边框窗口铺满所在显示器的完整分辨率（视觉同全屏，本质是普通窗口，
        // 任务栏只是被盖住而非销毁）。去掉边框标题栏须走 OverlappedPresenter 的成员方法。
        _presenter = AppWindow.Presenter as OverlappedPresenter;

        if (useSystemMaximize && _presenter is not null)
        {
            _subclassProc = OnWindowSubclass;
            InitializeSystemMaximizeMode(isAlwaysOnTop, startFullscreen);
            return;
        }

        if (_presenter is not null)
        {
            // WinUI 禁止 Border=false 且 TitleBar=true 的组合；要显示系统按钮只能两者都开，
            // 再由 ExtendsContentIntoTitleBar 把内容铺满标题栏区域以维持无边框观感。
            _presenter.SetBorderAndTitleBar(showFullscreenSystemButtons, showFullscreenSystemButtons);
            _presenter.IsAlwaysOnTop = isAlwaysOnTop;
        }

        if (showFullscreenSystemButtons)
        {
            ConfigureFullscreenTitleBarButtons();
        }

        var hwnd = GetHwnd();

        // Win11 会给一切窗口（含无边框）默认画圆角，四角露出桌面形同「未贴边」；
        // 全屏画布必须直角（DWMWA_WINDOW_CORNER_PREFERENCE = DWMWCP_DONOTROUND）。
        SetCornerPreference(hwnd, DwmWindowCornerPreferenceDoNotRound);

        // 要显示系统按钮必须加回标题栏样式位（与窗口态一致），再靠 ExtendsContentIntoTitleBar
        // 让内容铺满标题栏区域；否则按钮不绘制且标题栏露出白色空条。无需按钮时清干净实现真贴边。
        SetFrameStyles(hwnd,
            add: showFullscreenSystemButtons ? WsCaption | WsThickFrame : 0,
            remove: showFullscreenSystemButtons ? 0 : WsCaption | WsThickFrame);

        AppWindow.MoveAndResize(GetMonitorRect());
    }

    /// <summary>初始化系统最大化模式：安装系统命令子类，并按初始形态直接落位。</summary>
    /// <param name="isAlwaysOnTop">全屏态是否置顶。</param>
    /// <param name="startFullscreen">是否以全屏态启动；false 直接以窗口态创建。</param>
    private void InitializeSystemMaximizeMode(bool isAlwaysOnTop, bool startFullscreen)
    {
        // 系统按钮组必须依赖合法的 Border/TitleBar 组合；清空拖动区避免吞掉顶部图像交互。
        _presenter!.SetBorderAndTitleBar(true, true);
        ExtendsContentIntoTitleBar = true;

        var hwnd = GetHwnd();

        var subclass = _subclassProc!;
        _ = SetWindowSubclass(hwnd, subclass, SubclassId, 0);
        Closed += (_, _) => _ = RemoveWindowSubclass(hwnd, subclass, SubclassId);

        _restoreRect = GetWindowedRect();
        IsFullscreen = startFullscreen;
        _pendingInitialMaximize = startFullscreen;
        AppWindow.Changed += OnAppWindowChanged;

        if (startFullscreen)
        {
            _presenter.IsAlwaysOnTop = isAlwaysOnTop;
            SetCornerPreference(hwnd, DwmWindowCornerPreferenceDoNotRound);
            ConfigureFullscreenTitleBarButtons();

            // 先落窗口态矩形再摆到完整显示器：此时暂不置 WS_MAXIMIZE，窗口显示前带最大化
            // 样式会被 Win11 裁回工作区；等首次激活后再补样式位与还原矩形（见 OnInitialActivated）。
            AppWindow.MoveAndResize(_restoreRect);
            ApplyMonitorCoverRect(hwnd);
            Activated += OnInitialActivated;
        }
        else
        {
            AppWindow.MoveAndResize(_restoreRect);
            ApplyWindowSystemChrome();
        }
    }

    /// <summary>以全屏启动时在首次激活后补置 WS_MAXIMIZE 样式位与还原矩形，窗口画面不跳动。</summary>
    private void OnInitialActivated(object sender, WindowActivatedEventArgs args)
    {
        if (!_pendingInitialMaximize)
        {
            return;
        }

        _pendingInitialMaximize = false;
        Activated -= OnInitialActivated;
        _isApplyingMode = true;
        try
        {
            ApplyMaximizeStyle(GetHwnd());
        }
        finally
        {
            _isApplyingMode = false;
        }
    }

    /// <summary>当前是否处于全屏形态；构造默认全屏。</summary>
    public bool IsFullscreen { get; private set; } = true;

    /// <summary>切换全屏与窗口形态；窗口态取消置顶并恢复标题栏，全屏态重新贴边置顶。</summary>
    public void ToggleFullscreen() => SetFullscreen(!IsFullscreen);

    /// <summary>
    /// 按设置应用窗口形态：true 为无边框铺满（全屏态），false 为预设尺寸的窗口态。
    /// 与当前形态相同时直接跳过，供每次打开查看器前无条件调用。
    /// </summary>
    /// <param name="fullscreen">是否使用全屏形态。</param>
    public void ApplyWindowMode(bool fullscreen) => SetFullscreen(fullscreen);

    /// <summary>
    /// 设置窗口形态。两个方向都必须对称处理样式位：全屏态不清干净会留约 8px 隐形边距，
    /// 窗口态不恢复则标题栏显示出来却拖不动、调不了大小。
    /// 系统最大化模式下全屏态由演示器最大化实现，窗口态由演示器还原实现。
    /// </summary>
    /// <param name="fullscreen">true 切入全屏态；false 切入窗口态。</param>
    private void SetFullscreen(bool fullscreen)
    {
        if (_useSystemMaximize && _presenter is not null)
        {
            SetSystemMaximizeFullscreen(fullscreen);
            return;
        }

        if (IsFullscreen == fullscreen)
        {
            return;
        }

        var hwnd = GetHwnd();

        if (fullscreen)
        {
            if (_presenter is not null)
            {
                _presenter.SetBorderAndTitleBar(_showFullscreenSystemButtons, _showFullscreenSystemButtons);
                _presenter.IsAlwaysOnTop = true;
            }

            SetFrameStyles(hwnd,
                add: _showFullscreenSystemButtons ? WsCaption | WsThickFrame : 0,
                remove: _showFullscreenSystemButtons ? 0 : WsCaption | WsThickFrame);
            SetCornerPreference(hwnd, DwmWindowCornerPreferenceDoNotRound);
            if (_showFullscreenSystemButtons)
            {
                ConfigureFullscreenTitleBarButtons();
            }
            else
            {
                ExtendsContentIntoTitleBar = false;
            }

            AppWindow.MoveAndResize(GetMonitorRect());
        }
        else
        {
            if (_presenter is not null)
            {
                _presenter.SetBorderAndTitleBar(true, true);
                _presenter.IsAlwaysOnTop = false;
            }

            SetFrameStyles(hwnd, add: WsCaption | WsThickFrame, remove: 0);
            SetCornerPreference(hwnd, DwmWindowCornerPreferenceDefault);

            // 内容延伸进标题栏：画面铺满窗口，系统按钮透明浮在内容上（前景白色保证深底可读）；
            // 按钮前景不随主题更新，必须显式设全部四组颜色。
            ExtendsContentIntoTitleBar = true;
            ApplyTitleBarButtonColors(useLightForeground: true);

            // 默认拖动区为顶部全宽，会吞掉顶部浮动按钮的点击；先按系统按钮预留宽度
            // 给一个安全拖区，页面布局完成后由放映页按顶部按钮位置精确化。
            ApplyWindowTitleBarDragRegions();

            AppWindow.MoveAndResize(GetWindowedRect());
        }

        IsFullscreen = fullscreen;
        OnWindowModeChanged(fullscreen);
    }

    /// <summary>
    /// 系统最大化模式的形态切换：全屏态手动摆满完整显示器并置最大化样式位，
    /// 窗口态清除样式位并恢复到记录的窗口矩形，同时同步应用外观与形态回调。
    /// </summary>
    /// <param name="fullscreen">true 切入全屏态；false 切入窗口态。</param>
    private void SetSystemMaximizeFullscreen(bool fullscreen)
    {
        if (fullscreen)
        {
            // 启动即全屏时尚未激活补全：矩形已摆满，等首次激活事件处理。
            if (_pendingInitialMaximize)
            {
                return;
            }

            if (IsFullscreen && _presenter!.State == OverlappedPresenterState.Maximized)
            {
                OnWindowModeChanged(true);
                return;
            }

            if (!IsFullscreen)
            {
                // 正常窗口态直接记录当前矩形；若系统已先最大化（WS_MAXIMIZE），
                // 当前矩形已是工作区，须改读系统记录的窗口态还原矩形。
                var style = GetWindowLongPtr(GetHwnd(), GwlStyle).ToInt64();
                _restoreRect = (style & WsMaximize) != 0
                    ? ReadNormalWindowRect()
                    : GetCurrentWindowRect();
            }

            IsFullscreen = true;
            _isApplyingMode = true;
            try
            {
                ApplyFullscreenSystemChrome();
                MaximizeToMonitor(GetHwnd());
            }
            finally
            {
                _isApplyingMode = false;
            }

            OnWindowModeChanged(true);
            return;
        }

        if (!IsFullscreen && _presenter!.State == OverlappedPresenterState.Restored)
        {
            OnWindowModeChanged(false);
            return;
        }

        if (_pendingInitialMaximize)
        {
            _pendingInitialMaximize = false;
            Activated -= OnInitialActivated;
        }

        IsFullscreen = false;
        _isApplyingMode = true;
        try
        {
            RestoreWindowedRect(GetHwnd());
            ApplyWindowSystemChrome();
        }
        finally
        {
            _isApplyingMode = false;
        }

        OnWindowModeChanged(false);
    }

    /// <summary>退出全屏：摘掉 WS_MAXIMIZE 样式位并把窗口摆回记录的窗口矩形。</summary>
    private void RestoreWindowedRect(nint hwnd)
    {
        var style = GetWindowLongPtr(hwnd, GwlStyle).ToInt64();
        if ((style & WsMaximize) != 0)
        {
            _ = SetWindowLongPtr(hwnd, GwlStyle, (nint)(style & ~WsMaximize));
        }

        _ = SetWindowPos(
            hwnd,
            nint.Zero,
            _restoreRect.X,
            _restoreRect.Y,
            _restoreRect.Width,
            _restoreRect.Height,
            SwpNoZOrder | SwpNoActivate);
    }

    /// <summary>
    /// 进入全屏：先摆满完整显示器（含 DWM 隐形边框），再置 WS_MAXIMIZE 样式位并回写还原矩形。
    /// 顺序不可颠倒：已有 WS_MAXIMIZE 时系统会劫持 SetWindowPos 把窗口拉回工作区。
    /// </summary>
    private void MaximizeToMonitor(nint hwnd)
    {
        ApplyMonitorCoverRect(hwnd);
        ApplyMaximizeStyle(hwnd);
    }

    /// <summary>把窗口外框摆到所在显示器完整矩形（含 DWM 隐形边框）；如带最大化样式先摘掉。</summary>
    private void ApplyMonitorCoverRect(nint hwnd)
    {
        var monitor = GetMonitorRect();
        var border = GetWindowBorderWidth(hwnd);
        var style = GetWindowLongPtr(hwnd, GwlStyle).ToInt64();
        if ((style & WsMaximize) != 0)
        {
            _ = SetWindowLongPtr(hwnd, GwlStyle, (nint)(style & ~WsMaximize));
        }

        _ = SetWindowPos(
            hwnd,
            nint.Zero,
            monitor.X - border,
            monitor.Y - border,
            monitor.Width + (border * 2),
            monitor.Height + (border * 2),
            SwpNoZOrder | SwpNoActivate);
    }

    /// <summary>置 WS_MAXIMIZE 样式位（系统据此显示还原按钮并维护最大化状态），并修正系统还原矩形。</summary>
    private void ApplyMaximizeStyle(nint hwnd)
    {
        var style = GetWindowLongPtr(hwnd, GwlStyle).ToInt64();
        if ((style & WsMaximize) == 0)
        {
            _ = SetWindowLongPtr(hwnd, GwlStyle, (nint)(style | WsMaximize));
        }

        ApplyRestorePlacement(hwnd);
    }

    /// <summary>
    /// 把 WINDOWPLACEMENT 的 rcNormalPosition 写回窗口态矩形并保持最大化展示，
    /// 让系统自身触发的还原（含外部 ShowWindow）也回到正确窗口位置。
    /// rcNormalPosition 使用工作区坐标，需按当前显示器的 rcWork - rcMonitor 偏移换算。
    /// </summary>
    private void ApplyRestorePlacement(nint hwnd)
    {
        var placement = new WINDOWPLACEMENT { length = Marshal.SizeOf<WINDOWPLACEMENT>() };
        if (!GetWindowPlacement(hwnd, ref placement))
        {
            return;
        }

        var (monitor, work) = GetMonitorRects();
        var offsetX = work.X - monitor.X;
        var offsetY = work.Y - monitor.Y;
        placement.rcNormalPosition = new RECT
        {
            Left = _restoreRect.X + offsetX,
            Top = _restoreRect.Y + offsetY,
            Right = _restoreRect.X + _restoreRect.Width + offsetX,
            Bottom = _restoreRect.Y + _restoreRect.Height + offsetY
        };
        placement.showCmd = SwShowMaximized;
        _ = SetWindowPlacement(hwnd, ref placement);
    }

    /// <summary>取窗口当前矩形（屏幕物理像素）。</summary>
    private RectInt32 GetCurrentWindowRect()
    {
        var rect = new RECT();
        _ = GetWindowRect(GetHwnd(), out rect);
        return new RectInt32(rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top);
    }

    /// <summary>DWM 隐形边框宽度（四边相同）：窗口外框须在完整显示器四周各扩该宽度。</summary>
    private static int GetWindowBorderWidth(nint hwnd)
    {
        var dpi = (uint)GetDpiForWindow(hwnd);
        return GetSystemMetricsForDpi(SmCxSizeFrame, dpi) + GetSystemMetricsForDpi(SmCxPaddedBorder, dpi);
    }

    /// <summary>全屏态按钮浮在内容上：透明底白字，在任意图像或亚克力背景上保持可读。</summary>
    private void ConfigureFullscreenTitleBarButtons()
    {
        ExtendsContentIntoTitleBar = true;
        ApplyTitleBarButtonColors(useLightForeground: true);

        // 清空拖动区：全屏态不需要移动窗口，顶部区域仍归图像交互，按钮本身不受影响。
        AppWindow.TitleBar.SetDragRectangles([]);
    }

    /// <summary>按前景色明暗显式设置系统标题栏按钮颜色；透明底与悬停/按下反馈随前景翻转。</summary>
    /// <param name="useLightForeground">true 用白色前景（深色背景），false 用黑色前景（浅色背景）。</param>
    protected void ApplyTitleBarButtonColors(bool useLightForeground)
    {
        var titleBar = AppWindow.TitleBar;
        var foreground = useLightForeground ? Microsoft.UI.Colors.White : Microsoft.UI.Colors.Black;

        // 悬停/按下高亮与主窗口标题栏一致：暗 8%/6% 白、浅 6%/4% 黑。
        var hoverBackground = useLightForeground
            ? Microsoft.UI.ColorHelper.FromArgb(0x14, 0xFF, 0xFF, 0xFF)
            : Microsoft.UI.ColorHelper.FromArgb(0x0F, 0x00, 0x00, 0x00);
        var pressedBackground = useLightForeground
            ? Microsoft.UI.ColorHelper.FromArgb(0x0F, 0xFF, 0xFF, 0xFF)
            : Microsoft.UI.ColorHelper.FromArgb(0x0A, 0x00, 0x00, 0x00);

        titleBar.ButtonBackgroundColor = Microsoft.UI.Colors.Transparent;
        titleBar.ButtonInactiveBackgroundColor = Microsoft.UI.Colors.Transparent;
        titleBar.ButtonHoverBackgroundColor = hoverBackground;
        titleBar.ButtonPressedBackgroundColor = pressedBackground;
        titleBar.ButtonForegroundColor = foreground;
        titleBar.ButtonInactiveForegroundColor = foreground;
        titleBar.ButtonHoverForegroundColor = foreground;
        titleBar.ButtonPressedForegroundColor = foreground;
    }

    /// <summary>系统最大化模式下的全屏态窗口外观：置顶、直角、透明白字按钮组并清空拖动区。</summary>
    private void ApplyFullscreenSystemChrome()
    {
        _presenter!.IsAlwaysOnTop = true;
        SetCornerPreference(GetHwnd(), DwmWindowCornerPreferenceDoNotRound);
        ConfigureFullscreenTitleBarButtons();
    }

    /// <summary>系统最大化模式下的窗口态窗口外观：取消置顶、默认圆角、保留顶栏拖动区并交还按钮颜色。</summary>
    private void ApplyWindowSystemChrome()
    {
        _presenter!.IsAlwaysOnTop = false;
        SetCornerPreference(GetHwnd(), DwmWindowCornerPreferenceDefault);
        ExtendsContentIntoTitleBar = true;
        ResetTitleBarButtonsToDefault();
        ApplyWindowTitleBarDragRegions();
    }

    /// <summary>把标题栏按钮颜色交还系统，由当前亮/暗主题决定前景与背景。</summary>
    private void ResetTitleBarButtonsToDefault()
    {
        var titleBar = AppWindow.TitleBar;
        titleBar.ButtonBackgroundColor = null;
        titleBar.ButtonForegroundColor = null;
        titleBar.ButtonInactiveBackgroundColor = null;
        titleBar.ButtonInactiveForegroundColor = null;
        titleBar.ButtonHoverBackgroundColor = null;
        titleBar.ButtonPressedBackgroundColor = null;
        titleBar.ButtonHoverForegroundColor = null;
        titleBar.ButtonPressedForegroundColor = null;
    }

    /// <summary>
    /// 系统触发窗口状态变化（贴靠、Win+Up/Win+Down 等未走 WM_SYSCOMMAND 的路径）时同步应用形态。
    /// 仅系统最大化模式启用；程序化切换与启动待激活期间由标志屏蔽。
    /// </summary>
    private void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (!_useSystemMaximize || _isApplyingMode || _pendingInitialMaximize || _presenter is null)
        {
            return;
        }

        if (!args.DidSizeChange && !args.DidPositionChange && !args.DidPresenterChange)
        {
            return;
        }

        var state = _presenter.State;

        // 最小化不是形态切换：保留当前全屏/窗口状态，待还原后按演示器状态续接。
        if (state == OverlappedPresenterState.Minimized)
        {
            return;
        }

        var isMaximized = state == OverlappedPresenterState.Maximized;
        if (isMaximized == IsFullscreen)
        {
            // 已是全屏但系统把矩形算回工作区时重摆满屏，保持覆盖任务栏。
            if (isMaximized && !IsMonitorCoverRect(GetHwnd()))
            {
                _isApplyingMode = true;
                try
                {
                    MaximizeToMonitor(GetHwnd());
                }
                finally
                {
                    _isApplyingMode = false;
                }
            }

            return;
        }

        IsFullscreen = isMaximized;
        _isApplyingMode = true;
        try
        {
            if (isMaximized)
            {
                // 系统直接最大化（Win+Up / 贴靠）会被裁到工作区：读取系统还原矩形后重摆满屏。
                _restoreRect = ReadNormalWindowRect();
                ApplyFullscreenSystemChrome();
                MaximizeToMonitor(GetHwnd());
            }
            else
            {
                RestoreWindowedRect(GetHwnd());
                ApplyWindowSystemChrome();
            }
        }
        finally
        {
            _isApplyingMode = false;
        }

        OnWindowModeChanged(isMaximized);
    }

    /// <summary>窗口态顶部拖动区：按系统按钮预留宽度让出右侧区域，其余顶部可拖动/双击最大化。</summary>
    private void ApplyWindowTitleBarDragRegions()
    {
        var dpi = GetDpiForWindow(GetHwnd());
        var scale = dpi > 0 ? dpi / 96.0 : 1.0;
        var size = AppWindow.Size;
        var dragWidth = Math.Max(0, size.Width - (int)(SystemButtonReserve * scale));
        AppWindow.TitleBar.SetDragRectangles(
        [
            new RectInt32(0, 0, dragWidth, (int)(TopDragHeight * scale))
        ]);
    }

    /// <summary>
    /// 窗口子类过程：拦截系统最大化/还原命令，绕开 Win11 把最大化窗口裁回工作区的行为，
    /// 并让系统按钮、双击标题栏触发的形态切换统一走程序的形态切换与外观同步。
    /// </summary>
    private nint OnWindowSubclass(nint hwnd, uint msg, nint wParam, nint lParam, nuint uIdSubclass, nuint dwRefData)
    {
        if (msg == WmSysCommand)
        {
            var cmd = ((uint)wParam.ToInt64()) & 0xFFF0;

            if (cmd == ScMaximize && !IsFullscreen)
            {
                SetFullscreen(true);
                return nint.Zero;
            }

            // 最小化状态下点任务栏恢复也会发 SC_RESTORE，此时演示器为 Minimized，不能当作退出全屏。
            if (cmd == ScRestore && IsFullscreen && _presenter?.State == OverlappedPresenterState.Maximized)
            {
                SetFullscreen(false);
                return nint.Zero;
            }
        }

        return DefSubclassProc(hwnd, msg, wParam, lParam);
    }

    /// <summary>当前窗口矩形是否等于所在显示器完整外框（含 DWM 隐形边框）。</summary>
    private bool IsMonitorCoverRect(nint hwnd)
    {
        var monitor = GetMonitorRect();
        var border = GetWindowBorderWidth(hwnd);
        var rect = new RECT();
        _ = GetWindowRect(hwnd, out rect);
        return rect.Left == monitor.X - border
            && rect.Top == monitor.Y - border
            && rect.Right == monitor.X + monitor.Width + border
            && rect.Bottom == monitor.Y + monitor.Height + border;
    }

    /// <summary>读取系统记录的窗口态还原矩形并从工作区坐标换算回屏幕坐标。</summary>
    private RectInt32 ReadNormalWindowRect()
    {
        var hwnd = GetHwnd();
        var placement = new WINDOWPLACEMENT { length = Marshal.SizeOf<WINDOWPLACEMENT>() };
        if (!GetWindowPlacement(hwnd, ref placement))
        {
            return _restoreRect;
        }

        var (monitor, work) = GetMonitorRects();
        var offsetX = monitor.X - work.X;
        var offsetY = monitor.Y - work.Y;
        var normal = placement.rcNormalPosition;
        return new RectInt32(
            normal.Left + offsetX,
            normal.Top + offsetY,
            normal.Right - normal.Left,
            normal.Bottom - normal.Top);
    }

    /// <summary>取本窗口句柄。</summary>
    private nint GetHwnd() => Microsoft.UI.Win32Interop.GetWindowFromWindowId(AppWindow.Id);

    /// <summary>形态切换钩子：子类据此切换与形态绑定的背景材质。</summary>
    /// <param name="isFullscreen">是否已切入全屏态。</param>
    protected virtual void OnWindowModeChanged(bool isFullscreen)
    {
    }

    /// <summary>设置窗口角偏好的 DWM 属性。</summary>
    private static void SetCornerPreference(nint hwnd, int preference)
    {
        _ = DwmSetWindowAttribute(
            hwnd,
            DwmWindowAttributeCornerPreference,
            ref preference,
            sizeof(int));
    }

    /// <summary>取本窗口所在显示器的完整矩形（含任务栏区域），经 Win32 查询，多显示器精确。</summary>
    /// <returns>显示器矩形（物理像素）。</returns>
    private RectInt32 GetMonitorRect() => GetMonitorRects().Monitor;

    /// <summary>取窗口态矩形：预设尺寸钳制到所在显示器工作区后居中。</summary>
    /// <returns>窗口矩形（物理像素）。</returns>
    private RectInt32 GetWindowedRect()
    {
        var (monitor, work) = GetMonitorRects();
        _ = monitor;

        var width = Math.Min(WindowedWidth, work.Width);
        var height = Math.Min(WindowedHeight, work.Height);

        return new RectInt32(
            work.X + ((work.Width - width) / 2),
            work.Y + ((work.Height - height) / 2),
            width,
            height);
    }

    /// <summary>查询所在显示器的完整矩形与工作区矩形；查询失败兜底回主显示器。</summary>
    /// <returns>显示器矩形与工作区矩形（物理像素）。</returns>
    private (RectInt32 Monitor, RectInt32 Work) GetMonitorRects()
    {
        var hwnd = GetHwnd();
        var monitorHandle = MonitorFromWindow(hwnd, MonitorDefaultToNearest);

        var info = new MONITORINFO();
        info.cbSize = Marshal.SizeOf(info);

        if (GetMonitorInfo(monitorHandle, ref info))
        {
            return (
                new RectInt32(info.rcMonitor.Left, info.rcMonitor.Top,
                    info.rcMonitor.Right - info.rcMonitor.Left, info.rcMonitor.Bottom - info.rcMonitor.Top),
                new RectInt32(info.rcWork.Left, info.rcWork.Top,
                    info.rcWork.Right - info.rcWork.Left, info.rcWork.Bottom - info.rcWork.Top));
        }

        // 查询失败兜底：退回主显示器，保证窗口始终铺满一块屏幕。
        var primary = DisplayArea.Primary;
        return (primary.WorkArea, primary.WorkArea);
    }

    /// <summary>增删窗口的标题栏 / 粗边框样式位并强制重算非客户区框架。</summary>
    /// <param name="hwnd">窗口句柄。</param>
    /// <param name="add">要置位的样式位。</param>
    /// <param name="remove">要清除的样式位。</param>
    private static void SetFrameStyles(nint hwnd, long add, long remove)
    {
        var style = GetWindowLongPtr(hwnd, GwlStyle).ToInt64();
        SetWindowLongPtr(hwnd, GwlStyle, (nint)((style & ~remove) | add));
        _ = SetWindowPos(hwnd, nint.Zero, 0, 0, 0, 0, SwpNoSize | SwpNoMove | SwpNoZOrder | SwpFrameChanged);
    }

    [DllImport("user32.dll")]
    private static extern nint MonitorFromWindow(nint hwnd, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfo(nint hMonitor, ref MONITORINFO lpmi);

    [DllImport("comctl32.dll", SetLastError = true)]
    private static extern bool SetWindowSubclass(nint hWnd, SubclassProc pfnSubclass, nuint uIdSubclass, nuint dwRefData);

    [DllImport("comctl32.dll", SetLastError = true)]
    private static extern bool RemoveWindowSubclass(nint hWnd, SubclassProc pfnSubclass, nuint uIdSubclass);

    [DllImport("comctl32.dll")]
    private static extern nint DefSubclassProc(nint hWnd, uint uMsg, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(nint hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern bool GetWindowPlacement(nint hWnd, ref WINDOWPLACEMENT lpwndpl);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPlacement(nint hWnd, ref WINDOWPLACEMENT lpwndpl);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern nint GetWindowLongPtr(nint hwnd, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern nint SetWindowLongPtr(nint hwnd, int index, nint value);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(
        nint hwnd,
        nint hwndAfter,
        int x,
        int y,
        int cx,
        int cy,
        uint flags);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(
        nint hwnd,
        int attribute,
        ref int value,
        int sizeOfValue);

    [DllImport("user32.dll")]
    private static extern int GetDpiForWindow(nint hwnd);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetricsForDpi(int nIndex, uint dpi);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate nint SubclassProc(nint hwnd, uint msg, nint wParam, nint lParam, nuint uIdSubclass, nuint dwRefData);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINDOWPLACEMENT
    {
        public int length;
        public int flags;
        public uint showCmd;
        public POINT ptMinPosition;
        public POINT ptMaxPosition;
        public RECT rcNormalPosition;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }
}
