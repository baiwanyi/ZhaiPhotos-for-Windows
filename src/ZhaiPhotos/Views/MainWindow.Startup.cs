/**
 * 主窗口代码后置——启动遮罩（partial）。
 * 职责：把「窗口出现 → 应用就绪」之间的空窗期用白底 + 居中应用图标盖住，就绪后淡出并折叠。
 *      就绪信号共两路：外壳装配完成（无文件激活的常规启动）、文件激活的媒体已打开或已判定失败；
 *      另有超时兜底，保证任何装配链异常都不会让窗口被永久盖住。
 * 复用约定：图标取 Assets 目录下现成的 200px 小尺寸资产，按磁盘路径加载
 *          （unpackaged 场景 PRI 不索引 Content 项），避免为 96 DIP 的显示整幅解码 1000px 源图。
 * 关键约束：淡出必须幂等（两路就绪信号可能先后到达）；
 *          动画结束必须折叠而非只把 Opacity 置 0——画面之上长期残留铺满的图层会打断视频的
 *          硬件覆盖（zero-copy）呈现路径，这是本项目播放性能铁律。
 */

using System;
using System.IO;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using ZhaiPhotos.Core.Utilities;

namespace ZhaiPhotos.Views;

/// <summary>主窗口的启动遮罩。</summary>
public sealed partial class MainWindow
{
    /// <summary>遮罩淡出时长：够看出是一次淡出，又不至于让用户等视频出画。</summary>
    private static readonly TimeSpan StartupOverlayFadeDuration = TimeSpan.FromMilliseconds(320);

    /// <summary>遮罩的兜底显示上限；超过即强制淡出。</summary>
    private static readonly TimeSpan StartupOverlayTimeout = TimeSpan.FromSeconds(8);

    /// <summary>装配期间是否收到待处理的文件激活；有则由打开媒体的链路负责收场。</summary>
    private bool _hasPendingFileActivation;

    /// <summary>遮罩是否已开始淡出（幂等守卫；多路就绪信号只认第一次）。</summary>
    private bool _isStartupOverlayDismissed;

    /// <summary>遮罩淡出是否已挂起等待首个渲染帧；避免同一就绪状态重复订阅。</summary>
    private bool _isOverlayFadeArmed;

    /// <summary>启动初始化是否已挂起等待延迟；避免根布局加载事件重复调度。</summary>
    private bool _isStartupInitializationArmed;

    /// <summary>窗口首帧呈现的让出时长：先让遮罩完成首帧提交，再启动首屏等重活。</summary>
    private static readonly TimeSpan StartupInitializationDelay = TimeSpan.FromMilliseconds(200);

    /// <summary>延迟启动首屏初始化的计时器。</summary>
    private DispatcherQueueTimer? _startupInitializationTimer;

    /// <summary>淡出动画；必须持字段，否则 Storyboard 可能在播放中被回收。</summary>
    private Storyboard? _startupOverlayFade;

    /// <summary>兜底计时器：装配链异常时强制收场。</summary>
    private readonly DispatcherQueueTimer _startupOverlayTimer;

    /// <summary>装配遮罩：加载图标并启动兜底计时（构造期调用，遮罩层在 XAML 中默认可见）。</summary>
    private void InitializeStartupOverlay()
    {
        UpdateStartupIcon();

        _startupOverlayTimer.Interval = StartupOverlayTimeout;
        _startupOverlayTimer.Tick += (_, _) => DismissStartupOverlay();
        _startupOverlayTimer.Start();
    }

    /// <summary>按磁盘路径加载遮罩图标；装配期只加载一次（白底遮罩不随主题换图）。</summary>
    private void UpdateStartupIcon()
    {
        if (StartupIcon.Source is not null)
        {
            return;
        }

        // 取现成的 200px 资产而不是 1000px 的 app-icon.png：96 DIP 显示即便按 200% DPI
        // 也只需 192px，整幅解码 1000px 源图纯属浪费；该图已覆盖到 200% DPI，
        // 故不再限定解码尺寸（小图整幅解码质量最好）。
        // 不用 Square44x44Logo.targetsize-96：96px 源在 125% 以上 DPI 会被放大而发虚。
        var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "StoreLogo.scale-400.png");

        if (!File.Exists(iconPath))
        {
            return;
        }

        StartupIcon.Source = new BitmapImage(new Uri(iconPath));
    }

    /// <summary>登记「本次启动带文件激活」：遮罩改由媒体打开完成后收场。</summary>
    /// <remarks>
    /// 必须在分发文件激活前调用：外壳装配完成与媒体打开是两条独立链路，
    /// 不登记就会在外壳就绪时提前淡出，用户又会看到尚未就绪的窗口。
    /// </remarks>
    public void NotifyFileActivationPending() => _hasPendingFileActivation = true;

    /// <summary>外壳装配完成时调用：无待处理文件激活、根布局已加载且首屏收场后，等到首个渲染帧再淡出遮罩。</summary>
    private void DismissStartupOverlayWhenIdle()
    {
        if (_hasPendingFileActivation || !_isRootGridLoaded || !_isInitialGallerySettled || _isOverlayFadeArmed)
        {
            return;
        }

        // 启动链优化后首屏可能早于窗口首次呈现完成：等到渲染循环的首帧再启动淡出，
        // 避免 Storyboard 在窗口可见前推进完并折叠遮罩，表现为从黑屏直接进入应用。
        _isOverlayFadeArmed = true;
        CompositionTarget.Rendering += OnStartupOverlayFirstFrame;
    }

    /// <summary>窗口首个渲染帧到达：开始遮罩淡出（订阅由 <see cref="DismissStartupOverlay"/> 解除）。</summary>
    private void OnStartupOverlayFirstFrame(object? sender, object e) => DismissStartupOverlay();

    /// <summary>根布局加载后延迟片刻再启动启动初始化，让遮罩先完成首帧呈现。</summary>
    private void ScheduleStartupInitializationAfterFirstFrame()
    {
        if (_isStartupInitializationArmed)
        {
            return;
        }

        _isStartupInitializationArmed = true;

        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = StartupInitializationDelay;
        timer.IsRepeating = false;
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            _startupInitializationTimer = null;
            _ = InitializeAsync();
        };
        _startupInitializationTimer = timer;
        timer.Start();
    }

    /// <summary>淡出启动遮罩；幂等，重复调用无副作用。</summary>
    public void DismissStartupOverlay()
    {
        if (_isStartupOverlayDismissed)
        {
            return;
        }

        if (_isOverlayFadeArmed)
        {
            CompositionTarget.Rendering -= OnStartupOverlayFirstFrame;
            _isOverlayFadeArmed = false;
        }

        _isStartupOverlayDismissed = true;
        _startupOverlayTimer.Stop();
        StartupTrace.Mark("overlay.dismiss.begin", $"{StartupOverlay.Visibility} {StartupOverlay.ActualWidth:F0}x{StartupOverlay.ActualHeight:F0}");

        var fade = new DoubleAnimation
        {
            From = 1,
            To = 0,
            Duration = new Duration(StartupOverlayFadeDuration),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };

        Storyboard.SetTarget(fade, StartupOverlay);
        Storyboard.SetTargetProperty(fade, "Opacity");

        _startupOverlayFade = new Storyboard();
        _startupOverlayFade.Children.Add(fade);

        // 必须折叠而不是留一层透明：铺满画面的透明层会打断视频的硬件覆盖（zero-copy）
        // 呈现路径，迫使每帧经合成器混合（4K 下每帧数十 MB 拷贝）。
        _startupOverlayFade.Completed += (_, _) =>
        {
            StartupOverlay.Visibility = Visibility.Collapsed;
            StartupTrace.Mark("overlay.dismiss.end");
        };
        _startupOverlayFade.Begin();

        // 让路的启动初始化在此一并收场：媒体打开完成的正常收场与 8 秒兜底都会走到本方法，
        // 任一路径都能保证图库首屏最终被补上（方法自身幂等），不会因激活链路中断而永久搁置。
        if (_isStartupServicesDeferred)
        {
            DispatcherQueue.TryEnqueue(() => _ = ResumeDeferredStartupAsync());
        }
    }
}
