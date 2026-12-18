/**
 * 应用程序入口（M2）。
 * 职责：构建依赖注入容器、创建并激活主窗口，并承担单实例收口与文件激活分发。
 * 复用约定：全部服务与页面统一在 ConfigureServices 中注册，禁止在页面内自行 new 依赖；
 *          数据库在构造阶段完成初始化，设置由外壳在窗口显示后加载，
 *          长时间运行的索引任务一律由界面触发；
 *          单实例走 Windows App SDK 的 AppInstance 键注册。
 * 关键约束：数据库初始化与目录创建必须在窗口显示前完成，否则首屏查询会失败；
 *          但不得在此执行全量索引扫描，否则会显著拖长冷启动时间；
 *          非主实例一律不初始化数据库与依赖容器，只把激活重定向给主实例后退出，
 *          否则两个进程会争抢同一个索引库并重复建立文件夹监视器；
 *          图片文件激活走轻量预览：不创建主窗口，只开查看器窗口，查看器关闭即退出进程；
 *          文件激活须延后一拍再打开，否则会与首屏缩略图解码争抢 UI 线程；
 *          Windows App SDK 的自包含引导由 NuGet 包在入口前自动完成，不得手工干预。
 */

using System.IO;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.Windows.AppLifecycle;
// 只取文件激活接口：整命名空间导入会让 LaunchActivatedEventArgs 在
// Microsoft.UI.Xaml 与 Windows.ApplicationModel.Activation 之间产生二义性。
using IFileActivatedEventArgs = Windows.ApplicationModel.Activation.IFileActivatedEventArgs;
// 域级未处理异常与 XAML 的 UnhandledExceptionEventArgs 同名，显式消歧（CS0104）。
using UnhandledExceptionEventArgs = System.UnhandledExceptionEventArgs;
using ZhaiPhotos.Core.Abstractions;
using ZhaiPhotos.Core.Models;
using ZhaiPhotos.Core.Services;
using ZhaiPhotos.Core.Utilities;
using ZhaiPhotos.Data.Backup;
using ZhaiPhotos.Data.Repositories;
using ZhaiPhotos.Data.Sqlite;
using ZhaiPhotos.Imaging.Services;
using ZhaiPhotos.Media.Services;
using ZhaiPhotos.Services;
using ZhaiPhotos.ViewModels;
using ZhaiPhotos.Views;
using ZhaiPhotos.WebServer;

namespace ZhaiPhotos;

/// <summary>宅片应用程序对象。</summary>
public partial class App : Application
{
    /// <summary>单实例键：进程间识别主实例用，与稀疏包的 Identity.Name 无关联。</summary>
    private const string SingleInstanceKey = "ZhaiPhotos-Main";

    private AppInstance? _mainInstance;

    private Window? _window;

    /// <summary>本次启动是否带文件激活（需主窗口承载）：用于让主窗口的启动遮罩等媒体打开后再收场。</summary>
    private bool _hasPendingFileActivation;

    /// <summary>轻量预览模式的查看器窗口（未创建主窗口时承载双击打开的图片）。</summary>
    private ImageViewerWindow? _lightweightViewer;

    /// <summary>全局服务提供器，供需要解析依赖的界面代码使用。</summary>
    public static ServiceProvider Services { get; private set; } = null!;

    /// <summary>后台执行的旧收藏迁移任务；收藏首屏查询前须等待其完成。</summary>
    public static Task LegacyFavoritesMigrationTask { get; private set; } = Task.CompletedTask;

    /// <summary>设置是否已由 App 在创建窗口前预加载（文件激活等非普通启动路径）。</summary>
    public static bool IsSettingsPreloaded { get; private set; }

    /// <summary>数据库初始化器；普通启动在窗口首帧后初始化，文件激活等路径在打开媒体前完成。</summary>
    private static SqliteDatabaseInitializer? _databaseInitializer;

    /// <summary>数据库初始化任务；多次调用复用同一任务。</summary>
    private static Task? _databaseInitializationTask;

    /// <summary>初始化应用程序对象、构建依赖注入容器并完成数据目录与数据库初始化。</summary>
    public App()
    {
        InitializeComponent();
        UnhandledException += OnUnhandledException;

        _mainInstance = AppInstance.FindOrRegisterForKey(SingleInstanceKey);

        // 非主实例：不建库也不建容器，由 OnLaunched 把激活转交主实例后退出。
        if (!_mainInstance.IsCurrent)
        {
            return;
        }

        AppPaths.EnsureCreated();

        // 全局异常的两条兜底通道：XAML 的 UnhandledException 只覆盖 UI 线程，
        // 后台线程与未观察的任务异常若不在此落盘，往往表现为「卡住/闪退但 crash.log 无痕」。
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;

        _databaseInitializer = new SqliteDatabaseInitializer(AppPaths.DatabasePath);
        Services = ConfigureServices(_databaseInitializer.ConnectionString);
    }

    /// <summary>确保数据库完成初始化并启动旧收藏迁移；重复调用复用同一任务。</summary>
    /// <remarks>初始化含打开连接、PRAGMA 与迁移，放到线程池执行；普通启动由主窗口在首帧后调用，
    ///          文件激活等路径在打开媒体前等待完成，避免访问未迁移的数据库。</remarks>
    public static Task EnsureDatabaseInitializedAsync() =>
        _databaseInitializationTask ??= Task.Run(() =>
        {
            _databaseInitializer!.Initialize();

            // 旧收藏模型迁移：仅在升级后首次启动（旧分组表存在）时实际执行，改由后台线程推进，
            // 不阻塞窗口创建；收藏首屏加载前会等待本任务完成，避免读到迁移前的空收藏。
            LegacyFavoritesMigrationTask = Task.Run(() =>
                Services.GetRequiredService<IFavoriteRepository>()
                    .MigrateLegacyFavoritesAsync(MediaContentHasher.TryComputeHash));
        });

    // —— 按钮悬停 / 按下底色（全应用统一管理入口） ——
    // 浅色主题的系统默认悬停底色（约 6% 黑）肉眼不可见，且实测经主题字典覆盖
    // （Default / Light 键）在浅色下不生效——浅色解析先按 Light 键命中框架合并字典后直接返回，
    // 不 fallback 到应用层 Default。故改为代码按主题向资源字典写入系统键直接键
    // （查找优先级最高），刷新时机：启动、设置切换主题、跟随系统主题反转。
    // 自定义模板按钮（标题栏设置按钮）不引用系统键，改用语义键 ZhaiPhotosButtonHoverBrush /
    // ZhaiPhotosButtonPressedBrush（App.xaml 主题字典定义，随主题自动切换，无需代码刷新）。
    // 两类键色值保持同值同语义；色值调整只改本处常量。

    /// <summary>浅色悬停底色 alpha（6% 黑，与标题栏设置按钮原悬停色一致）。</summary>
    private const byte HoverAlphaLight = 0x0F;

    /// <summary>浅色按下底色 alpha（8% 黑，比悬停深一档；本应用按下反馈仅靠加深）。</summary>
    private const byte PressedAlphaLight = 0x14;

    /// <summary>深色悬停底色 alpha（10% 白；系统 Subtle 令牌仅 6% 白，深色下不可见）。</summary>
    private const byte HoverAlphaDark = 0x1A;

    /// <summary>深色按下底色 alpha（15% 白）。</summary>
    private const byte PressedAlphaDark = 0x26;

    /// <summary>悬停底色资源键（Button 与 ToggleButton 各一）。</summary>
    private static readonly string[] HoverBrushKeys =
        ["ButtonBackgroundPointerOver", "ToggleButtonBackgroundPointerOver"];

    /// <summary>按下底色资源键（Button 与 ToggleButton 各一）。</summary>
    private static readonly string[] PressedBrushKeys =
        ["ButtonBackgroundPressed", "ToggleButtonBackgroundPressed"];

    /// <summary>按当前主题刷新全应用按钮悬停 / 按下底色（含 ToggleButton）。</summary>
    /// <param name="isDark">当前是否深色主题。</param>
    public static void ApplyButtonHoverBrushes(bool isDark)
    {
        var hover = new SolidColorBrush(isDark
            ? Microsoft.UI.ColorHelper.FromArgb(HoverAlphaDark, 0xFF, 0xFF, 0xFF)
            : Microsoft.UI.ColorHelper.FromArgb(HoverAlphaLight, 0x00, 0x00, 0x00));
        var pressed = new SolidColorBrush(isDark
            ? Microsoft.UI.ColorHelper.FromArgb(PressedAlphaDark, 0xFF, 0xFF, 0xFF)
            : Microsoft.UI.ColorHelper.FromArgb(PressedAlphaLight, 0x00, 0x00, 0x00));

        foreach (var key in HoverBrushKeys)
        {
            Current.Resources[key] = hover;
        }

        foreach (var key in PressedBrushKeys)
        {
            Current.Resources[key] = pressed;
        }
    }

    /// <summary>在应用启动完成时按需创建主窗口或轻量预览窗口，并处理本次激活参数。</summary>
    /// <param name="args">启动参数，当前阶段未使用。</param>
    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        if (_mainInstance is null)
        {
            return;
        }

        // 已有实例在运行：把本次激活（含双击关联文件）转交给它，本进程不建窗口。
        if (!_mainInstance.IsCurrent)
        {
            await _mainInstance.RedirectActivationToAsync(AppInstance.GetCurrent().GetActivatedEventArgs());
            Environment.Exit(0);
            return;
        }

        // 后续实例被重定向过来的激活在主实例里继续处理（例如再双击另一个文件）。
        _mainInstance.Activated += OnInstanceActivated;

        var activation = AppInstance.GetCurrent().GetActivatedEventArgs();

        // 先记录本次是否带文件激活：主窗口一构造完就登记给启动遮罩（见 ShowMainWindowAsync），
        // 避免外壳装配先就绪导致遮罩提前淡出、用户看到尚未就绪的窗口。
        _hasPendingFileActivation = activation.Kind == ExtendedActivationKind.File
            && activation.Data is IFileActivatedEventArgs { Files.Count: > 0 };

        // 普通启动（Launch）不在窗口出现前读设置或初始化数据库：二者推迟到白色启动遮罩
        // 首帧呈现后再执行，缩短从启动到显示 Logo 的等待；文件激活等路径在打开媒体前必须就绪，仍前置。
        if (activation.Kind != ExtendedActivationKind.Launch)
        {
            await Services.GetRequiredService<ISettingsService>().LoadAsync();
            IsSettingsPreloaded = true;
            var theme = Services.GetRequiredService<ISettingsService>().Current.Theme;
            ApplyButtonHoverBrushes(theme == AppTheme.Dark);
            await EnsureDatabaseInitializedAsync();
        }

        // 双击关联的图片文件走轻量预览：不建主窗口，只开查看器窗口。
        if (TryOpenLightweightViewer(activation))
        {
            // 轻量预览没有主窗口承载遮罩，标记不再有意义。
            _hasPendingFileActivation = false;
            return;
        }

        await ShowMainWindowAsync();

        // 处理本次启动的激活参数：双击关联文件时为文件激活，直接打开该文件。
        HandleActivation(activation);
    }

    /// <summary>创建并激活主窗口，随后恢复磁盘缓存与音乐库；已存在主窗口时直接返回。</summary>
    private async Task ShowMainWindowAsync()
    {
        if (_window is not null)
        {
            return;
        }

        _window = Services.GetRequiredService<MainWindow>();

        // 同一同步块内立即登记：主窗口的启动遮罩此时已装配，而外壳装配（InitializeAsync）
        // 仍在异步推进，登记必然早于它的任何续体，杜绝「外壳先就绪导致遮罩提前淡出」的竞态。
        if (_hasPendingFileActivation && _window is MainWindow mainWindow)
        {
            mainWindow.NotifyFileActivationPending();

            // 后台初始化一并让路：下面两段都不参与打开媒体，而缓存目录可达数 GB、
            // 枚举重建耗时可达秒级，挡在激活前面就是纯白等。改由主窗口在媒体打开完成后补做。
            mainWindow.MarkStartupServicesDeferred();
        }

        _window.Activate();

        if (_hasPendingFileActivation)
        {
            return;
        }

        await ResumeBackgroundServicesAsync();
    }

    /// <summary>后台初始化：把音乐库曲目恢复进内存。</summary>
    /// <remarks>
    /// 失败一律静默——音乐库失败短片页退化为无背景音乐，不该影响启动主链。
    /// 缩略图磁盘缓存已改为按稳定键直接定址、无启动扫描，故不再需要在此重建 LRU 表。
    /// 本次启动带文件激活时由主窗口在媒体打开完成后调用本方法
    /// （见 <see cref="ShowMainWindowAsync"/>），避免与媒体打开争线程与磁盘。
    /// </remarks>
    public static async Task ResumeBackgroundServicesAsync()
    {
        await EnsureDatabaseInitializedAsync();

        // 音乐库曲目：从索引库直接恢复到内存，避免每次启动都递归扫描音乐目录
        // （机械盘上扫描上千文件耗时可达秒级）。失败不影响首屏，短片页退化为无背景音乐。
        try
        {
            await Services.GetRequiredService<IMusicLibraryService>().LoadAsync();
        }
        catch (Exception)
        {
            // 音乐库加载失败仅影响短片页背景音乐，静默降级。
        }

        // 存量内容指纹后台回填：升级后普通条目 content_hash 为空，补算后才能参与收藏与缩略图跨目录关联；
        // 内部自带批间节流与批次数上限，循环推进直到全部完成，失败静默（下次启动续跑）。
        _ = RunHashBackfillAsync();
    }

    /// <summary>后台补齐存量条目的内容指纹，失败静默留待下次启动续跑。</summary>
    private static async Task RunHashBackfillAsync()
    {
        try
        {
            // 整段放到线程池执行：首批的 SQLite 查询、采样文件读取与批量写回在首个 await 前全部
            // 同步推进，直接在 UI 线程调用会阻塞窗口呈现（实测约 6 秒黑屏）。
            await Task.Run(() => Services.GetRequiredService<MediaHashBackfillService>()
                .BackfillAllAsync(maxBatches: int.MaxValue));
        }
        catch (Exception)
        {
            // 指纹回填为后台旁路任务：读取失败或取消均不影响主流程，未完成部分下次启动续跑。
        }
    }

    private void OnUnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
    {
        WriteCrashLog(e.Exception);

        // 标记已处理，避免应用直接终止；异常内容已落盘可供排查。
        e.Handled = true;
    }

    /// <summary>把异常追加到应用日志：日志写入必须绝对可靠，任何二次异常都会掩盖真正的崩溃原因。</summary>
    /// <param name="exception">待记录的异常。</param>
    private static void WriteCrashLog(Exception exception)
    {
        // 统一走 AppLog：自带目录创建、大小滚动与归档，无需各自拼路径与格式。
        AppLog.Error("Crash", "未处理的异常。", exception);
    }

    /// <summary>非 UI 线程未处理异常的兜底：进程即将终止，此处只能落盘。</summary>
    /// <param name="sender">事件源。</param>
    /// <param name="e">异常参数。</param>
    private static void OnDomainUnhandledException(object? sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception exception)
        {
            AppLog.Error("Domain", "非 UI 线程未处理异常。", exception);
        }
    }

    /// <summary>未观察的任务异常的兜底：不记录时 fire-and-forget 的失败会彻底消失。</summary>
    /// <param name="sender">事件源。</param>
    /// <param name="e">异常参数。</param>
    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        AppLog.Error("Task", "未观察的任务异常。", e.Exception);

        // 已记录即视为已观察，避免终结线程再次抛出导致进程终止。
        e.SetObserved();
    }

    /// <summary>后续实例把激活重定向过来时，在主实例中继续处理。</summary>
    /// <param name="sender">事件源。</param>
    /// <param name="e">被重定向的激活参数。</param>
    private void OnInstanceActivated(object? sender, AppActivationArguments e) => HandleActivation(e);

    /// <summary>处理激活参数：图片文件激活走轻量预览，其余交给主窗口打开。</summary>
    /// <param name="activationArgs">激活参数；非文件激活、无文件或窗口未就绪时直接返回。</param>
    private void HandleActivation(AppActivationArguments activationArgs)
    {
        if (_window is null)
        {
            // 轻量预览模式：图片只开查看器窗口；视频与普通启动仍需主窗口宿主，
            // 先建主窗口再分发，否则这类激活在本进程里没有任何界面响应。
            if (TryOpenLightweightViewer(activationArgs))
            {
                return;
            }

            _ = ShowMainWindowThenActivateAsync(activationArgs);
            return;
        }

        if (activationArgs.Kind != ExtendedActivationKind.File)
        {
            return;
        }

        if (_window is not MainWindow window
            || activationArgs.Data is not IFileActivatedEventArgs fileArgs
            || fileArgs.Files.Count == 0)
        {
            return;
        }

        var path = fileArgs.Files[0].Path;

        // 先把「本次启动带文件激活」登记给主窗口：启动遮罩须等媒体打开完成后再收场，
        // 否则外壳装配完成会把遮罩提前淡出，用户又会看到尚未就绪的窗口。
        window.NotifyFileActivationPending();

        // 延后一拍再打开：本方法可能在窗口尚未完成首帧布局时执行，
        // 立即打开查看器或播放器会与首屏缩略图解码争抢 UI 线程。
        window.DispatcherQueue.TryEnqueue(() => _ = window.OpenFileAsync(path));
    }

    /// <summary>轻量预览实例收到需要主窗口的激活（视频文件或普通启动）：先建主窗口再分发。</summary>
    /// <param name="activationArgs">激活参数。</param>
    private async Task ShowMainWindowThenActivateAsync(AppActivationArguments activationArgs)
    {
        try
        {
            await ShowMainWindowAsync();
            HandleActivation(activationArgs);
        }
        catch (Exception exception)
        {
            // 事件处理器里的 fire-and-forget：异常必须落盘，否则表现为「点了没反应」。
            WriteCrashLog(exception);
        }
    }

    /// <summary>尝试以轻量预览方式打开双击的图片文件：只开查看器窗口，不创建主窗口。</summary>
    /// <param name="activation">激活参数。</param>
    /// <returns>已按轻量方式打开时为 true；非图片文件激活或主窗口已存在时为 false，交由常规流程处理。</returns>
    private bool TryOpenLightweightViewer(AppActivationArguments activation)
    {
        if (_window is not null || activation.Kind != ExtendedActivationKind.File)
        {
            return false;
        }

        if (activation.Data is not IFileActivatedEventArgs fileArgs || fileArgs.Files.Count == 0)
        {
            return false;
        }

        var path = fileArgs.Files[0].Path;

        if (!MediaFileClassifier.IsSupported(path))
        {
            return false;
        }

        var item = UnindexedMediaItemFactory.Create(path);

        // 视频仍交主窗口：播放器页依赖主窗口的播放态宿主与标题栏放行区域，暂无独立宿主。
        if (item is null || item.Kind != MediaKind.Image)
        {
            return false;
        }

        var viewer = _lightweightViewer ??= CreateLightweightViewer();

        var settings = Services.GetRequiredService<ISettingsService>().Current;
        viewer.ApplyWindowMode(settings.ViewerWindowMode == ViewerWindowMode.Fullscreen);

        viewer.Activate();
        viewer.ViewerPage.BeginOpen();

        // 延后一拍再加载：窗口刚创建时尚未完成首帧布局，立即解码会与之争抢 UI 线程。
        viewer.DispatcherQueue.TryEnqueue(() => _ = LoadLightweightViewerAsync(item));

        return true;
    }

    /// <summary>创建轻量预览的查看器窗口，并收口「查看器关闭即退出进程」的生命周期。</summary>
    private ImageViewerWindow CreateLightweightViewer()
    {
        var viewer = Services.GetRequiredService<ImageViewerWindow>();
        var viewModel = Services.GetRequiredService<ImageViewerViewModel>();

        // 轻量模式没有主窗口，删除请求无人接管，此处自行删除未入库文件并推进播放列表。
        viewModel.DeleteRequested += OnLightweightViewerDeleteRequested;
        viewModel.PlaylistEmptied += (_, _) => viewer.Close();

        // 轻量模式没有主窗口应用主题，此处按用户设置给页面根指定一次。
        viewer.ViewerPage.RequestedTheme = MapTheme(Services.GetRequiredService<ISettingsService>().Current.Theme);

        viewer.Closed += (_, _) =>
        {
            _lightweightViewer = null;

            // 轻量模式没有主窗口：查看器一关进程就没有任何界面，必须退出，
            // 否则进程常驻后台，之后从开始菜单启动会被单实例重定向到这个无窗口实例。
            if (_window is null)
            {
                Environment.Exit(0);
            }
        };

        return viewer;
    }

    /// <summary>轻量预览的删除请求：删除未入库文件，成功后推进播放列表（列表空则由 PlaylistEmptied 关闭窗口）。</summary>
    private static async void OnLightweightViewerDeleteRequested(object? sender, MediaItem item)
    {
        var deleted = await Task.Run(() => RecycleBinHelper.SendToRecycleBin(item.Path));

        if (deleted)
        {
            await Services.GetRequiredService<ImageViewerViewModel>().RemoveFromPlaylistAsync(item);
        }
    }

    /// <summary>把文件加载进轻量预览的查看器；失败落盘留痕，不影响退出判断。</summary>
    /// <param name="item">未入库的图片条目。</param>
    private static async Task LoadLightweightViewerAsync(MediaItem item)
    {
        try
        {
            await Services.GetRequiredService<ImageViewerViewModel>().LoadPlaylistAsync([item], 0);
        }
        catch (Exception exception)
        {
            // fire-and-forget 里的异常是黑洞：轻量模式无主窗口承载提示，只能落盘。
            WriteCrashLog(exception);
        }
    }

    /// <summary>构造收藏缩略图豁免键异步加载器：把收藏内容指纹转换为磁盘缓存键（h{hash}）。</summary>
    /// <param name="services">服务提供器；延迟解析收藏仓储，避免注册阶段产生依赖环。</param>
    private static Func<CancellationToken, Task<IReadOnlySet<string>>> CreatePinnedThumbnailKeyLoader(
        IServiceProvider services) =>
        async cancellationToken =>
        {
            var hashes = await services.GetRequiredService<IFavoriteRepository>()
                .GetAllFavoriteHashesAsync(cancellationToken)
                .ConfigureAwait(false);

            return hashes
                .Where(hash => !string.IsNullOrWhiteSpace(hash))
                .Select(hash => $"h{hash.Trim().ToLowerInvariant()}")
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        };

    /// <summary>注册全部服务、视图模型与页面。</summary>
    /// <param name="connectionString">数据库连接字符串。</param>
    private static ServiceProvider ConfigureServices(string connectionString)
    {
        var services = new ServiceCollection();

        services.AddSingleton<IMemoryCache>(_ => new MemoryCache(new MemoryCacheOptions
        {
            // 缩略图缓存按字节数限额（条目 Size 为位图估算字节数）：解码档位统一为 512
            // （低档视图复用同一成品，显示端缩小），单条约 1MB，200 MB 限额下约 200 条常驻
            // ——位图长期驻留会推高 GC 与工作集，实测随浏览累积出现界面渐缓与未响应。
            SizeLimit = 200L * 1024 * 1024
        }));

        // 设置服务注入 DPAPI 保护器：Web 密码哈希落盘前加密，既有的明文哈希在下次保存时自动升级。
        services.AddSingleton<ISettingsService>(_ => new JsonSettingsService(hashProtector: new DpapiHashProtector()));

        // 缩略图磁盘缓存：LRU 2 GB。有损成品按 JPEG 编码（约 30–80 KB/条），容量由两千余条提升到数万条；
        // PNG 源仍保留无损编码。命中即跳过全量解码。
        // 收藏条目的缩略图永久豁免驱逐与清理：通过后台加载器按收藏内容指纹（h{hash}）识别。
        services.AddSingleton<IThumbnailDiskCache>(sp => new ThumbnailDiskCache(
            AppPaths.ThumbnailCacheDirectory,
            2L * 1024 * 1024 * 1024,
            CreatePinnedThumbnailKeyLoader(sp)));

        services.AddSingleton<IThumbnailService, ThumbnailService>();
        services.AddSingleton<IImageMetadataReader, ImageMetadataReader>();
        services.AddSingleton<IImageEditService, ImageEditService>();
        services.AddSingleton<IMediaItemRepository>(_ => new SqliteMediaItemRepository(connectionString));
        services.AddSingleton<ILibraryFolderRepository>(_ => new SqliteLibraryFolderRepository(connectionString));
        services.AddSingleton<ICategoryRepository>(_ => new SqliteCategoryRepository(connectionString));
        services.AddSingleton<ICategoryRuleRepository>(_ => new SqliteCategoryRuleRepository(connectionString));
        services.AddSingleton<IMusicTrackRepository>(_ => new SqliteMusicTrackRepository(connectionString));
        services.AddSingleton<IFavoriteRepository>(_ => new SqliteFavoriteRepository(connectionString));
        services.AddSingleton<IFavoriteGroupRepository>(_ => new SqliteFavoriteGroupRepository(connectionString));
        services.AddSingleton<IAppVersionProvider, AppVersionProvider>();
        services.AddSingleton<IUserDataBackupService>(sp => new SqliteUserDataBackupService(
            connectionString,
            sp.GetRequiredService<IAppVersionProvider>()));
        services.AddSingleton<IOneDriveBackupSyncService>(sp => new OneDriveBackupSyncService(
            sp.GetRequiredService<IUserDataBackupService>(),
            sp.GetRequiredService<IDatabaseSnapshotService>()));
        services.AddSingleton<IDatabaseSnapshotService>(_ => new SqliteDatabaseSnapshotService(
            AppPaths.DatabasePath,
            connectionString));
        services.AddSingleton<MediaIndexingService>();
        services.AddSingleton<IFolderLazyIndexService>(sp => sp.GetRequiredService<MediaIndexingService>());
        services.AddSingleton<IMediaMetadataProbe, MediaMetadataProbe>();
        services.AddSingleton<MediaMetadataBackfillService>();
        services.AddSingleton<MediaHashBackfillService>();

        // Web 服务器不再注册为 DI 单例：端口/密码/网卡变更后必须「停旧实例 + 建新实例」，
        // 而单例被 Dispose 之后再解析只会拿回同一个已释放对象（StartAsync 抛 ObjectDisposedException），
        // 表现为「开启状态下改密码不生效」。改由 SettingsViewModel 唯一持有，工厂每次新建。
        services.AddSingleton<ShellViewModel>();
        services.AddSingleton<IRecycleBinService, RecycleBinService>();
        services.AddSingleton<GalleryViewModel>();
        services.AddSingleton(sp => new SettingsViewModel(
            sp.GetRequiredService<ILibraryFolderRepository>(),
            sp.GetRequiredService<IMediaItemRepository>(),
            sp.GetRequiredService<IFavoriteRepository>(),
            sp.GetRequiredService<ISettingsService>(),
            sp.GetRequiredService<IMusicLibraryService>(),
            sp.GetRequiredService<IThumbnailService>(),
            () =>
            {
                // 延迟读设置：此时 ShellViewModel 已从磁盘加载完毕，Current 才是真实值。
                var webSettings = sp.GetRequiredService<ISettingsService>().Current;

                return new WebAccessServer(
                    sp.GetRequiredService<IMediaItemRepository>(),
                    sp.GetRequiredService<ILibraryFolderRepository>(),
                    sp.GetRequiredService<IFavoriteGroupRepository>(),
                    webSettings.WebPasswordHash,
                    Math.Clamp(webSettings.WebSharingPort, 1024, 65535),
                    new FileLogger(nameof(WebAccessServer)),
                    webSettings.WebSharingBindAddress);
            }));
        services.AddSingleton<ImageViewerViewModel>();
        services.AddSingleton<SlideShowViewModel>();
        services.AddSingleton<VideoPlayerViewModel>();
        services.AddSingleton<CategoryViewModel>();
        services.AddSingleton<FavoriteGroupViewModel>();
        services.AddSingleton<BackupViewModel>();
        services.AddSingleton<ShortViewModel>();
        services.AddSingleton<IVideoMetadataReader, VideoMetadataReader>();
        services.AddSingleton<IVideoPlaybackItemFactory, VideoPlaybackItemFactory>();
        services.AddSingleton<IMusicLibraryService, MusicLibraryService>();

        services.AddSingleton<GalleryPage>();
        services.AddSingleton<Func<GalleryPage>>(sp => () => sp.GetRequiredService<GalleryPage>());
        services.AddSingleton<SettingsPage>();
        services.AddSingleton<Func<SettingsPage>>(sp => () => sp.GetRequiredService<SettingsPage>());
        services.AddSingleton<Func<ShortPage>>(sp => () => sp.GetRequiredService<ShortPage>());
        services.AddSingleton<ImageViewerPage>();
        services.AddTransient<ImageViewerWindow>(sp => new ImageViewerWindow(
            sp.GetRequiredService<ImageViewerPage>(),
            sp.GetRequiredService<ISettingsService>().Current.ViewerWindowMode == ViewerWindowMode.Fullscreen));
        services.AddSingleton<SlideShowPage>();
        services.AddTransient<SlideShowWindow>();
        services.AddSingleton<VideoPlayerPage>();
        services.AddSingleton<CategoryPage>();
        services.AddSingleton<ShortPage>();
        services.AddSingleton<MainWindow>();

        return services.BuildServiceProvider();
    }

    /// <summary>把领域层的主题枚举映射为 WinUI 的主题枚举（主窗口与轻量预览窗口共用）。</summary>
    /// <param name="theme">领域层主题。</param>
    public static ElementTheme MapTheme(AppTheme theme) => theme switch
    {
        AppTheme.Light => ElementTheme.Light,
        AppTheme.Dark => ElementTheme.Dark,
        _ => ElementTheme.Default
    };
}
