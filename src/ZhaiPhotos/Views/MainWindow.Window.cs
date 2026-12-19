/**
 * 主窗口代码后置——窗口外壳与主题（partial）。
 * 职责：根布局加载后的初始装配（焦点、缩放比、logo、左栏滚动条模式）、DPI 变化跟进、
 *      标题栏 Passthrough 区域注册、系统标题栏按钮配色，以及设置变更向各视图模型与页面的分发。
 * 复用约定：设置回流统一入口为 ApplySettings（外壳与设置页两条广播链路共用）；
 *          主题映射统一在 App.MapTheme，悬停画刷刷新走 App.ApplyButtonHoverBrushes。
 * 关键约束：Passthrough 矩形为物理像素，须按 RasterizationScale 换算，布局与窗口状态
 *          变化后必须重新注册；系统标题栏按钮配色不随主题自动更新，须显式赋值，
 *          播放态恒取白色系（舞台与顶栏底恒为暗色）。
 */

using System.IO;
using System.Runtime.InteropServices;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;
using Windows.Graphics;
using ZhaiPhotos.Core.Models;
using ZhaiPhotos.Core.Utilities;

namespace ZhaiPhotos.Views;

/// <summary>主窗口的窗口外壳与主题。</summary>
public sealed partial class MainWindow
{
    private double _lastRasterizationScale;

    /// <summary>根布局是否已加载完成：与首屏加载结论共同决定备份等后置任务能否启动。</summary>
    private bool _isRootGridLoaded;

    /// <summary>首屏加载是否已收场（成功或异常均置位），用于错开备份同步等维护任务。</summary>
    private bool _isInitialGallerySettled;

    /// <summary>首屏后的备份同步与旧备份清理是否已启动，确保只调度一次。</summary>
    private bool _isPostStartupMaintenanceStarted;

    private void OnRootGridLoaded(object sender, RoutedEventArgs e)
    {
        _isRootGridLoaded = true;

        // 根布局加载后把焦点移到导航栏，避免搜索框一启动就获得焦点并显示输入光标。
        _ = NavigationViewControl.Focus(FocusState.Programmatic);
        UpdateTitleBarPassthrough();

        // 窗口在不同 DPI 的显示器之间移动时 XamlRoot 会变更缩放比，须持续跟进。
        RootGrid.XamlRoot.Changed += OnXamlRootChanged;
        SyncThumbnailScale();
        UpdateLogoImage();
        ApplyPaneScrollBarMode();
        TryStartPostStartupMaintenance();
        DismissStartupOverlayWhenIdle();
        ScheduleStartupInitializationAfterFirstFrame();
    }

    /// <summary>首屏列表呈现且根布局加载完成后，启动备份同步与旧备份清理，错开启动查询与缩略图解码高峰。</summary>
    private void TryStartPostStartupMaintenance()
    {
        if (!_isRootGridLoaded || !_isInitialGallerySettled || _isPostStartupMaintenanceStarted)
        {
            return;
        }

        _isPostStartupMaintenanceStarted = true;

        // 首屏后校准磁盘缓存账本并刷新收藏键豁免快照：账本先按会话增量维护，
        // 此处后台扫描既有总量，超限时才驱逐；收藏快照就绪前驱逐保守跳过。
        _ = _diskCache.RefreshPinnedKeysAsync();
        _ = _diskCache.CalibrateLedgerAsync();

        // 备份同步：应用非常驻，「每天/每周/每月」只能靠启动时判一次是否超期并补做。
        // fire-and-forget：同步失败只更新设置页状态文案，不影响启动路径。
        _ = _backup.RunStartupSyncIfDueAsync();

        // 整库还原产生的 .bak 副本不会自行消失（每个都是一份整库），启动时按「份数 + 年龄」清理一次。
        _ = Task.Run(() => _backup.CleanupObsoleteBackups());
    }

    /// <summary>标题栏品牌 logo 显示边长（DIP），与 MainWindow.xaml 中 LogoImage 的尺寸一致。</summary>
    private const double LogoDisplaySize = 24;

    /// <summary>标题栏品牌 logo 源图边长（像素），资产已按该尺寸预生成，解码边长不超过此值。</summary>
    private const int LogoSourceSize = 64;

    /// <summary>按实际生效主题刷新标题栏品牌 logo：浅色模式用深色图、深色模式用浅色图。</summary>
    /// <remarks>
    /// unpackaged 场景 PRI 不索引 Content 项，故按磁盘路径加载（与 app.ico 同一方式）；
    /// 源图已预生成为 64px，此处按「24 DIP × 当前显示缩放比」限定解码边长（不超过源尺寸），
    /// 既避免按源尺寸整幅解码，也不在高 DPI 下上采样。
    /// </remarks>
    private void UpdateLogoImage()
    {
        var fileName = RootGrid.ActualTheme == ElementTheme.Dark ? "logo-dark.png" : "logo-light.png";
        var logoPath = Path.Combine(AppContext.BaseDirectory, "Assets", fileName);
        if (!File.Exists(logoPath))
        {
            return;
        }

        var scale = _lastRasterizationScale > 0 ? _lastRasterizationScale : 1.0;
        var decodeWidth = (int)Math.Ceiling(LogoDisplaySize * scale);
        LogoImage.Source = new BitmapImage(new Uri(logoPath))
        {
            DecodePixelWidth = Math.Min(decodeWidth, LogoSourceSize)
        };
    }

    /// <summary>
    /// 让左栏菜单滚动条保持默认细样式，并在指针进入整个列表时显示、离开列表时隐藏。
    /// </summary>
    /// <remarks>
    /// ScrollViewer 维持 Auto 以沿用模板自带的细滚动条；显隐只通过模板内 VerticalScrollBar
    /// 的不透明度控制，不用 Disabled/Auto 切换，避免滚动条外观被改变。
    /// 只处理左栏菜单的滚动条，不触碰页面内容区各自的滚动条——那些由所属页面自行管理。
    /// NavigationView 模板在首帧才完成，故必须由 RootGrid.Loaded 触发，不能放在构造函数。
    /// </remarks>
    private void ApplyPaneScrollBarMode()
    {
        if (FindDescendantByName<ScrollViewer>(NavigationViewControl, "MenuItemsScrollViewer") is not { } viewer)
        {
            return;
        }

        viewer.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        viewer.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;

        if (FindDescendantByName<ScrollBar>(viewer, "VerticalScrollBar") is not { } scrollBar)
        {
            return;
        }

        scrollBar.Opacity = 0;
        viewer.PointerEntered += (_, _) => scrollBar.Opacity = 1;
        viewer.PointerExited += (_, _) => scrollBar.Opacity = 0;
    }

    /// <summary>按名称深度优先查找指定类型的后代，找不到返回 null。</summary>
    private static T? FindDescendantByName<T>(DependencyObject root, string name)
        where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T typed && typed is FrameworkElement { Name: var elementName } && elementName == name)
            {
                return typed;
            }

            if (FindDescendantByName<T>(child, name) is { } nested)
            {
                return nested;
            }
        }

        return null;
    }

    private void OnXamlRootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => SyncThumbnailScale();

    /// <summary>把当前显示缩放比同步给缩略图服务，使缩略图按物理像素解码；缩放比变化时重新加载已显示的缩略图。</summary>
    private void SyncThumbnailScale()
    {
        if (RootGrid.XamlRoot is not { } xamlRoot)
        {
            return;
        }

        var scale = xamlRoot.RasterizationScale;

        if (Math.Abs(scale - _lastRasterizationScale) < 0.01)
        {
            return;
        }

        // 首次同步时还没有已加载的缩略图，无需触发重新加载。
        var isFirstSync = _lastRasterizationScale == 0;
        _lastRasterizationScale = scale;
        _thumbnails.RasterizationScale = scale;

        if (!isFirstSync)
        {
            _ = _gallery.RefreshThumbnailsAsync();
        }
    }

    private void OnRootGridSizeChanged(object sender, SizeChangedEventArgs e) => UpdateTitleBarPassthrough();

    private void OnWindowActivated(object sender, WindowActivatedEventArgs e)
    {
        UpdateTitleBarPassthrough();

        // 图标只在首次激活时设置一次：构造函数阶段 HWND 与 AppWindow 尚未完全绑定，
        // 那时设置会被后续初始化覆盖，任务栏表现为一直空白。
        if (!_windowIconApplied)
        {
            _windowIconApplied = true;
            ApplyWindowIcon();
        }

        // 切回应用时复查扫描源目录：外接盘拔出、网络盘断开只在此刻才可能被察觉，
        // 探测本身在线程池执行，不阻塞激活路径。
        _ = RefreshFolderAvailabilityAsync();
    }

    /// <summary>是否已设置过窗口图标；图标不随激活次数变化，只设一次。</summary>
    private bool _windowIconApplied;

    private const uint WmSetIcon = 0x0080;
    private const int IconSmall = 0;
    private const int IconBig = 1;
    private const uint ImageIcon = 1;
    private const uint LrLoadFromFile = 0x0010;

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SendMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadImage(IntPtr hinst, string name, uint type, int cx, int cy, uint load);

    /// <summary>设置窗口图标（标题栏 / 任务栏 / Alt+Tab）；文件缺失或加载失败时保持系统默认。</summary>
    /// <remarks>
    /// 只走 Win32 WM_SETICON：曾同时调用 AppWindow.SetIcon 与 WM_SETICON，两者设置同一个窗口图标，
    /// 而框架路径会在激活之后再次刷新标题栏，把 Win32 设置结果覆盖成空图标（任务栏表现为透明）。
    /// ICON_BIG 同时服务任务栏与 Alt+Tab，ICON_SMALL 服务标题栏左上角。
    /// 传给窗口的 HICON 由系统接管生命周期，此处不 DestroyIcon。
    /// </remarks>
    private void ApplyWindowIcon()
    {
        var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico");

        if (!File.Exists(iconPath))
        {
            AppLog.Warn("Shell", "未找到应用图标文件，任务栏图标使用系统默认。");
            return;
        }

        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);

        if (hwnd == IntPtr.Zero)
        {
            AppLog.Warn("Shell", "窗口句柄不可用，跳过任务栏图标的 Win32 设置。");
            return;
        }

        var big = LoadImage(IntPtr.Zero, iconPath, ImageIcon, 32, 32, LrLoadFromFile);
        var small = LoadImage(IntPtr.Zero, iconPath, ImageIcon, 16, 16, LrLoadFromFile);

        if (big != IntPtr.Zero)
        {
            SendMessage(hwnd, WmSetIcon, IconBig, big);
        }

        if (small != IntPtr.Zero)
        {
            SendMessage(hwnd, WmSetIcon, IconSmall, small);
        }

        if (big == IntPtr.Zero && small == IntPtr.Zero)
        {
            AppLog.Warn("Shell", "LoadImage 未能加载应用图标，任务栏图标使用系统默认。");
        }
        else
        {
            AppLog.Info("Shell", "窗口图标已设置（Win32 WM_SETICON）。");
        }
    }

    /// <summary>
    /// 把标题栏交互控件的矩形注册为指针 Passthrough 区域。
    /// 矩形为物理像素（须按显示缩放换算），布局或窗口状态变化后必须重新注册。
    /// </summary>
    private void UpdateTitleBarPassthrough()
    {
        if (AppWindow is null || RootGrid.XamlRoot is null)
        {
            return;
        }

        var scale = RootGrid.XamlRoot.RasterizationScale;
        var rects = new List<RectInt32>();

        // 播放态下标题栏行由播放器页接管：放行其顶栏内的交互控件（返回按钮）；
        // 片段沉浸态下图库内播放的返回按钮落在标题栏行，同样需放行；
        // 常态放行搜索框与设置按钮；展开态的导航折叠按钮位于标题栏行，需一并放行，
        // 收起态它落到内容区则无需放行。被隐藏的一侧 ActualWidth 为 0、会被下方跳过。
        IEnumerable<FrameworkElement> elements = IsViewerVisible
            && VideoHost.Content is VideoPlayerPage videoPage
                ? videoPage.TitleBarInteractiveElements
                : _isShortClipImmersive && _galleryPage is { IsShortClipPlaying: true } gallery
                    ? gallery.ShortClipTitleBarElements
                    : _isPaneOpen
                        ? [PaneToggleButton, SearchBox, SettingsButton]
                        : [SearchBox, SettingsButton];

        foreach (var element in elements)
        {
            if (element is not { IsLoaded: true, ActualWidth: > 0 } framework)
            {
                continue;
            }

            var bounds = framework.TransformToVisual(null)
                .TransformBounds(new Rect(default, new Size(framework.ActualWidth, framework.ActualHeight)));

            rects.Add(new RectInt32(
                (int)Math.Round(bounds.X * scale),
                (int)Math.Round(bounds.Y * scale),
                (int)Math.Round(bounds.Width * scale),
                (int)Math.Round(bounds.Height * scale)));
        }

        InputNonClientPointerSource.GetForWindowId(AppWindow.Id)
            .SetRegionRects(NonClientRegionKind.Passthrough, [.. rects]);
    }

    private void OnSettingsChanged(object? sender, AppSettings settings)
    {
        ApplySettings(settings);
    }

    private void ApplySettings(AppSettings settings)
    {
        if (Content is FrameworkElement root)
        {
            root.RequestedTheme = App.MapTheme(settings.Theme);

            // 系统标题栏按钮不随应用主题变化，须在主题切换后显式刷新一次。
            UpdateCaptionButtonColors();

            // 按钮悬停 / 按下底色随主题切换刷新（主题字典覆盖在浅色下不生效，见 App）。
            App.ApplyButtonHoverBrushes(root.ActualTheme == ElementTheme.Dark);
        }

        // 查看器窗口独立于主窗口内容树，主题需同步到其页面，窗口态背景与按钮颜色才会跟随设置。
        if (_imageViewerWindow is not null)
        {
            _imageViewerWindow.ViewerPage.RequestedTheme = App.MapTheme(settings.Theme);
        }

        // SetThumbnailSizeAsync 的同步段先更新尺寸值，随后的 ApplyThumbnailSize
        // 触发的属性通知才能读到新值，顺序不可颠倒。
        _ = _gallery.SetThumbnailSizeAsync(settings.ThumbnailSize);

        // 图库页按需创建：尚未创建时跳过，首次创建时补应用当前视图设置。
        if (_galleryPage is not null)
        {
            _galleryPage.ApplyViewMode(settings.ViewMode);
            _galleryPage.ApplyThumbnailSize();
        }

        // 幻灯片间隔、播放顺序与切换方式：查看器不反向依赖设置服务，由外壳在设置变更时推送，
        // 放映途中改设置也能即时生效（ApplySettings 内部会保留播放状态续跑定时器）。
        _viewer.ApplySettings(settings);

        // 放映窗口打开期间（含放映内选项 Flyout 写回）同样须把设置推给放映视图模型；
        // 窗口未打开时无接收方，跳过（打开放映前 OpenSlideShowAsync 会先推送一次）。
        _slideShowWindow?.Page.ViewModel.ApplySettings(settings);

        // 片段区间档位：短片页同样不反向依赖设置服务，与幻灯片共用 ClipRangePlanner 规则。
        // 短片页按需创建：尚未创建时无需推送（创建工厂会补应用当前设置）。
        _shortPage?.ViewModel.ApplySettings(settings);

        NotifyTargetChanged();
    }

    /// <summary>跟随系统主题时，系统深浅反转同步刷新标题栏按钮颜色（背景渐变经 ThemeResource 随主题自动切换）。</summary>
    private void OnActualThemeChanged(FrameworkElement sender, object args)
    {
        UpdateCaptionButtonColors();
        UpdateLogoImage();

        // 按钮悬停 / 按下底色随主题反转同步刷新。
        App.ApplyButtonHoverBrushes(sender.ActualTheme == ElementTheme.Dark);
    }

    /// <summary>按实际生效主题刷新系统标题栏按钮（最小化/最大化/关闭）颜色。</summary>
    /// <remarks>
    /// ExtendsContentIntoTitleBar 开启后，系统按钮前景色不随应用主题更新，必须显式赋值；
    /// 按钮底色一律转透明以融入标题栏行（该行为透明，背景图由根布局底层透出）。
    /// 悬停/按下底色也必须显式赋值：不设时回落到系统默认高亮（暗色下约 20% 白），
    /// 视觉上远重于 Fluent 的 Subtle 反馈；此处取值与 SubtleFillColorSecondary/Tertiary
    /// 两个主题令牌一致（暗 8%/6% 白、浅 6%/4% 黑），与设置按钮的悬停观感对齐。
    /// 跟随系统时 ActualTheme 由系统决定，故此处读实际主题而非设置值。
    /// 播放态恒取白色系：舞台与顶栏底恒为暗色，与主题无关——浅色主题下若按主题取黑，
    /// 按钮会变成黑字压黑底而不可见。
    /// </remarks>
    private void UpdateCaptionButtonColors()
    {
        if (AppWindow?.TitleBar is not { } titleBar)
        {
            return;
        }

        var useLightForeground = IsViewerVisible
            || _isShortClipImmersive
            || (Content as FrameworkElement)?.ActualTheme == ElementTheme.Dark;
        var foreground = useLightForeground ? Microsoft.UI.Colors.White : Microsoft.UI.Colors.Black;

        // 悬停/按下高亮取 Subtle 令牌同值：AppliesToBorder 画刷无法直接用于 AppWindow（要 Color），
        // 故按主题分别给出与令牌等值的 ARGB。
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
}
