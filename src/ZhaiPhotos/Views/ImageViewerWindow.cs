/**
 * 图片查看器独立窗口（Lightbox 画中画）。
 * 职责：以独立顶层窗口承载图片查看器页，窗口形态由 FullscreenWindowBase 承担：全屏态为系统
 *      最大化（系统中间按钮显示还原，点击回窗口态）并叠加 Thin 亚克力透出桌面；窗口态为
 *      带系统标题栏按钮的可调窗口，用跟随应用主题的纯色背景与按钮配色。
 *      图库主窗口保持原样，不受任何布局或呈现状态影响。
 * 复用约定：查看器页由依赖注入提供（单例，跨窗口复用），窗口自身为瞬态；
 *          同一时刻至多一个查看器窗口，主窗口经引用跟踪复用未关闭实例；
 *          关闭统一经 Close() 收口，Closed 时摘除内容以触发页面 Unloaded 清理。
 * 关键约束：全屏态页面外层背景必须保持透明，否则会盖住亚克力；窗口态清除 backdrop 让页面
 *          主题背景层透出，系统标题栏按钮颜色按页面主题显式刷新（系统主题与页面主题可能不一致）；
 *          亚克力走 SystemBackdrop 子类模式——自管 DesktopAcrylicController 直接对 Window 调
 *          AddSystemBackdropTarget 会因拆分投影的接口类型不一致而 CS1503，
 *          必须经基类 OnTargetConnected 传入的框架目标接入；
 *          DesktopAcrylic 在系统关闭透明效果时自动退化为纯色，不影响功能。
 */

using System;
using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace ZhaiPhotos.Views;

/// <summary>图片查看器独立窗口。</summary>
public sealed class ImageViewerWindow : FullscreenWindowBase
{
    /// <summary>初始化图片查看器窗口：按初始设置直接以全屏或窗口形态创建。</summary>
    /// <param name="viewerPage">查看器页，由依赖注入提供。</param>
    /// <param name="startFullscreen">是否以全屏态创建；false 直接以窗口态创建，避免先全屏后还原的闪烁。</param>
    public ImageViewerWindow(ImageViewerPage viewerPage, bool startFullscreen)
        : base(
            isAlwaysOnTop: true,
            showFullscreenSystemButtons: true,
            useSystemMaximize: true,
            startFullscreen: startFullscreen)
    {
        ArgumentNullException.ThrowIfNull(viewerPage);

        ViewerPage = viewerPage;
        viewerPage.Owner = this;
        Content = viewerPage;
        Title = "图片查看器";

        // Thin 变体桌面亚克力背景（比默认 Base 更透更轻），经 SystemBackdrop 子类接入；
        // 窗口态不使用毛玻璃，直接置空并由页面主题背景层提供纯色背景。
        SystemBackdrop = startFullscreen ? new ThinAcrylicBackdrop(this) : null;
        ViewerPage.ApplyWindowBackdrop(startFullscreen);

        ViewerPage.ActualThemeChanged += OnViewerPageActualThemeChanged;

        // Closed 时摘除内容与主题订阅：页面脱离视觉树触发 Unloaded 清理，并为下次复用单例页解除引用。
        Closed += (_, _) =>
        {
            ViewerPage.ActualThemeChanged -= OnViewerPageActualThemeChanged;
            Content = null;
        };
    }

    /// <summary>承载的查看器页（单例，跨窗口复用）。</summary>
    public ImageViewerPage ViewerPage { get; }

    /// <summary>
    /// 按形态切换背景：全屏用 Thin 亚克力透出桌面，窗口态交还页面主题背景并按主题刷新按钮颜色。
    /// </summary>
    /// <param name="isFullscreen">是否已切入全屏态。</param>
    protected override void OnWindowModeChanged(bool isFullscreen)
    {
        if (isFullscreen)
        {
            if (SystemBackdrop is null)
            {
                SystemBackdrop = new ThinAcrylicBackdrop(this);
            }
        }
        else if (SystemBackdrop is not null)
        {
            SystemBackdrop = null;
        }

        ViewerPage.ApplyWindowBackdrop(isFullscreen);

        if (!isFullscreen)
        {
            ApplyViewerWindowTitleBarColors();
        }
    }

    /// <summary>页面实际主题变化时同步窗口态系统按钮颜色（全屏态恒为白色，无需处理）。</summary>
    private void OnViewerPageActualThemeChanged(FrameworkElement sender, object args)
    {
        if (!IsFullscreen)
        {
            ApplyViewerWindowTitleBarColors();
        }
    }

    /// <summary>窗口态系统按钮配色按应用主题取值：显式 RequestedTheme 优先，跟随系统时读 ActualTheme。</summary>
    private void ApplyViewerWindowTitleBarColors()
    {
        var useLightForeground = ViewerPage.RequestedTheme switch
        {
            ElementTheme.Dark => true,
            ElementTheme.Light => false,
            _ => ViewerPage.ActualTheme == ElementTheme.Dark
        };

        ApplyTitleBarButtonColors(useLightForeground);
    }
}

/// <summary>
/// Thin 变体桌面亚克力背景：Kind 只能经自管 DesktopAcrylicController 设置
/// （DesktopAcrylicBackdrop 简易路径不暴露 Kind），而 controller 直接对 Window 调
/// AddSystemBackdropTarget 会因拆分投影的接口类型不一致而失败；
/// SystemBackdrop 子类由框架在 OnTargetConnected 传入类型正确的目标，规避该问题。
/// 色调与亮度不透明度显式调低，使桌面透出更多、材质遮盖更轻。
/// </summary>
internal sealed class ThinAcrylicBackdrop : SystemBackdrop, IDisposable
{
    /// <summary>色调层不透明度：低于系统默认，减弱材质自身颜色对桌面的遮盖。</summary>
    private const float TintOpacity = 0.2f;

    /// <summary>亮度层不透明度：低于系统默认，让背景内容更清晰地透出。</summary>
    private const float LuminosityOpacity = 0.3f;

    private readonly DesktopAcrylicController _controller = new()
    {
        Kind = DesktopAcrylicKind.Thin,
        TintOpacity = TintOpacity,
        LuminosityOpacity = LuminosityOpacity
    };
    private readonly SystemBackdropConfiguration _configuration = new();
    private readonly Window _window;

    /// <summary>创建 Thin 亚克力背景并跟踪窗口激活状态（决定材质高亮程度）。</summary>
    /// <param name="window">宿主窗口。</param>
    public ThinAcrylicBackdrop(Window window)
    {
        _window = window;
        _window.Activated += OnWindowActivated;
    }

    /// <inheritdoc />
    protected override void OnTargetConnected(ICompositionSupportsSystemBackdrop connectedTarget, XamlRoot xamlRoot)
    {
        base.OnTargetConnected(connectedTarget, xamlRoot);
        _controller.AddSystemBackdropTarget(connectedTarget);
        _controller.SetSystemBackdropConfiguration(_configuration);
    }

    /// <inheritdoc />
    protected override void OnTargetDisconnected(ICompositionSupportsSystemBackdrop disconnectedTarget)
    {
        // 窗口销毁时框架自动断开：此处释放 controller，瞬态窗口多次开关不积累资源。
        _controller.RemoveSystemBackdropTarget(disconnectedTarget);
        _controller.Dispose();
        _window.Activated -= OnWindowActivated;

        base.OnTargetDisconnected(disconnectedTarget);
    }

    /// <summary>窗口激活状态变化同步给亚克力配置。</summary>
    private void OnWindowActivated(object sender, WindowActivatedEventArgs e) =>
        _configuration.IsInputActive = e.WindowActivationState != WindowActivationState.Deactivated;

    /// <summary>满足 CA1001（持有 IDisposable 字段）；实际释放发生在 OnTargetDisconnected。</summary>
    public void Dispose() => _controller.Dispose();
}
