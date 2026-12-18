/**
 * 设置页视图模型（M2）。
 * 职责：管理媒体库扫描源的增删启停与索引扫描进度（添加成功后自动索引新源），
 *      并在索引完成后发起后台元数据回填，以及主题、幻灯片与图片查看器行为等界面偏好，
 *      并收口局域网共享的启停与退出时的即时关闭。
 * 复用约定：设置变更先写入 ISettingsService 持久化，再通知外壳应用；
 *          扫描整体经 Task.Run 交给线程池（枚举器是惰性迭代，留在调用线程会把 UI 卡住），
 *          进度通过 IProgress 回到 UI 线程更新计数与文案；
 *          元数据回填走 MediaMetadataBackfillService，与扫描的进度体系相互独立。
 * 关键约束：扫描期间禁止再次启动扫描，否则两个任务会同时写入同一批路径；
 *          移除扫描源时清理其下的索引条目与缩略图缓存，但收藏按内容指纹独立存在、
 *          其缩略图缓存必须保留（收藏视图以缺失状态展示）；否则会留下僵尸记录与空占 LRU 配额的孤儿条目；
 *          路径来自用户选择，入库前必须经 PathGuard 规范化，保证与索引时的前缀一致；
 *          目录总量在枚举完成前不可知，进度只上报累计值，界面按不确定进度条呈现；
 *          回填结果不影响索引成败，故不纳入扫描的状态流转与错误处理，只作静默后台推进。
 */

using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using System.Security.Cryptography;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Dispatching;
using ZhaiPhotos.Core.Abstractions;
using ZhaiPhotos.Core.Models;
using ZhaiPhotos.Core.Services;
using ZhaiPhotos.Core.Utilities;
using ZhaiPhotos.Services;
using ZhaiPhotos.WebServer;
using ZhaiPhotos.WebServer.Security;

namespace ZhaiPhotos.ViewModels;

/// <summary>设置页视图模型。</summary>
public sealed partial class SettingsViewModel : ObservableObject
{
    private readonly ILibraryFolderRepository _libraryFolders;
    private readonly IMediaItemRepository _mediaItems;
    private readonly IFavoriteRepository _favorites;
    private readonly MediaIndexingService _indexingService;
    private readonly MediaMetadataBackfillService _metadataBackfill;
    private readonly MediaHashBackfillService _hashBackfill;
    private readonly ISettingsService _settings;
    private readonly IMusicLibraryService _musicLibrary;
    private readonly IThumbnailService _thumbnails;
    private readonly DispatcherQueue _dispatcherQueue;
    private readonly Func<WebAccessServer> _webServerFactory;
    private WebAccessServer? _webServer;

    [ObservableProperty]
    private bool _isIndexing;

    [ObservableProperty]
    private string _statusText = "就绪";

    [ObservableProperty]
    private int _indexedCount;

    /// <summary>索引进度百分比（0–100）；以该扫描源已索引条目数估算总量。</summary>
    [ObservableProperty]
    private double _indexProgress;

    /// <summary>首次索引（库中无该目录条目）时总量未知，进度条以不确定模式显示。</summary>
    [ObservableProperty]
    private bool _isIndexProgressIndeterminate;

    /// <summary>回填是否已在运行（互锁标志，1 表示在跑）。</summary>
    private int _backfillRunning;

    /// <summary>常驻续跑循环是否已启动（进程内一份即可，重复启动会空转多份循环）。</summary>
    private int _residencyStarted;

    /// <summary>常驻续跑的首轮启动延迟：避开应用首屏的缩略图解码与磁盘缓存扫描的 IO 竞争。</summary>
    private static readonly TimeSpan BackfillStartupDelay = TimeSpan.FromSeconds(8);

    /// <summary>常驻续跑的轮间间隔：一轮 25 批跑完后给前台留出无争抢窗口再推进下一轮。</summary>
    private static readonly TimeSpan BackfillResidencyInterval = TimeSpan.FromMinutes(1);

    [ObservableProperty]
    private string _webStatusText = "未启用";

    /// <summary>已启动时可点击访问的地址列表；未启用或启动失败时为空。</summary>
    [ObservableProperty]
    private IReadOnlyList<string> _webAccessUrls = [];

    /// <summary>可绑定的监听网卡选项（首项为「全部网卡」哨兵）；进入设置页与网卡变化时刷新。</summary>
    [ObservableProperty]
    private IReadOnlyList<WebBindOption> _webBindOptions = [];

    /// <summary>监听网卡下拉的当前索引（0 = 全部网卡）。</summary>
    [ObservableProperty]
    private int _selectedWebBindIndex;

    /// <summary>当前选择的绑定地址；空串表示监听全部网卡。</summary>
    public string SelectedWebBindAddress =>
        WebBindOptions is { Count: > 0 } options
            && SelectedWebBindIndex >= 0
            && SelectedWebBindIndex < options.Count
                ? options[SelectedWebBindIndex].Address
                : string.Empty;

    /// <summary>刷新网卡选项并回填已保存的绑定地址；保存的地址已不存在（换网卡 / 换 IP）时回落「全部网卡」。</summary>
    /// <remarks>回落而非报错：设置页必须始终可就地调整共享配置，网卡缺失不应把用户挡在开关之外。</remarks>
    public void RefreshWebBindOptions()
    {
        var options = NetworkInterfaceProvider.GetBindOptions();
        WebBindOptions = options;

        var saved = _settings.Current.WebSharingBindAddress;
        var index = 0;

        for (var i = 0; i < options.Count; i++)
        {
            if (string.Equals(options[i].Address, saved, StringComparison.Ordinal))
            {
                index = i;
                break;
            }
        }

        SelectedWebBindIndex = index;
    }

    /// <summary>活跃会话列表（IP 已脱敏、不含令牌）；供设置页逐设备展示与踢出。</summary>
    [ObservableProperty]
    private IReadOnlyList<ActiveSession> _activeSessions = [];

    /// <summary>是否存在活跃会话；驱动「踢出全部设备」按钮的可用性。</summary>
    [ObservableProperty]
    private bool _hasActiveSessions;

    [ObservableProperty]
    private string _musicStatusText = "尚未添加音乐目录";

    /// <summary>稀疏包注册状态说明；进入设置页时刷新一次。</summary>
    [ObservableProperty]
    private string _identityStatusText = "正在查询…";

    /// <summary>图库文件夹计数的展示文本；承载「图库位置」行的副标题。</summary>
    [ObservableProperty]
    private string _folderCountText = "尚未添加文件夹";

    /// <summary>最近一次索引完成时间的展示文本；承载「刷新库」行的默认副标题。</summary>
    [ObservableProperty]
    private string _lastIndexText = "尚未索引";

    public SettingsViewModel(
        ILibraryFolderRepository libraryFolders,
        IMediaItemRepository mediaItems,
        IFavoriteRepository favorites,
        MediaIndexingService indexingService,
        MediaMetadataBackfillService metadataBackfill,
        MediaHashBackfillService hashBackfill,
        ISettingsService settings,
        IMusicLibraryService musicLibrary,
        IThumbnailService thumbnails,
        Func<WebAccessServer> webServerFactory,
        DispatcherQueue? dispatcherQueue = null)
    {
        ArgumentNullException.ThrowIfNull(libraryFolders);
        ArgumentNullException.ThrowIfNull(mediaItems);
        ArgumentNullException.ThrowIfNull(favorites);
        ArgumentNullException.ThrowIfNull(indexingService);
        ArgumentNullException.ThrowIfNull(metadataBackfill);
        ArgumentNullException.ThrowIfNull(hashBackfill);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(musicLibrary);
        ArgumentNullException.ThrowIfNull(thumbnails);

        _libraryFolders = libraryFolders;
        _mediaItems = mediaItems;
        _favorites = favorites;
        _indexingService = indexingService;
        _metadataBackfill = metadataBackfill;
        _hashBackfill = hashBackfill;
        _settings = settings;
        _musicLibrary = musicLibrary;
        _thumbnails = thumbnails;
        _webServerFactory = webServerFactory;
        _dispatcherQueue = dispatcherQueue ?? DispatcherQueue.GetForCurrentThread();

        // 「刷新库」行副标题是三个来源属性的计算值：任一变化都联动通知（不依赖生成器回调，
        // 规避 partial hook 签名与源生成器版本的耦合）。
        PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(IsIndexing) or nameof(StatusText) or nameof(LastIndexText))
            {
                OnPropertyChanged(nameof(IndexLineText));
            }
        };
    }

    /// <summary>扫描源集合。</summary>
    public ObservableCollection<LibraryFolderRow> Folders { get; } = [];

    /// <summary>音乐库目录集合；与图库扫描源相互独立，只服务短片页的背景音乐。</summary>
    public ObservableCollection<MusicFolderRow> MusicFolders { get; } = [];

    /// <summary>「刷新库」行副标题：索引进行中跟随进度文字，默认显示上次索引时间。</summary>
    public string IndexLineText => IsIndexing ? StatusText : LastIndexText;

    /// <summary>当前主题。</summary>
    public AppTheme Theme
    {
        get => _settings.Current.Theme;
        set
        {
            if (_settings.Current.Theme == value)
            {
                return;
            }

            _ = SaveSettingsAsync(_settings.Current with { Theme = value });
            OnPropertyChanged();
        }
    }

    /// <summary>幻灯片播放间隔（秒）。</summary>
    public int SlideShowIntervalSeconds
    {
        get => _settings.Current.SlideShowIntervalSeconds;
        set
        {
            var clamped = Math.Clamp(value, 1, 3600);

            if (_settings.Current.SlideShowIntervalSeconds == clamped)
            {
                return;
            }

            _ = SaveSettingsAsync(_settings.Current with { SlideShowIntervalSeconds = clamped });
            OnPropertyChanged();
        }
    }

    /// <summary>图片查看器中鼠标滚轮的行为。</summary>
    public ViewerWheelMode ViewerWheelMode
    {
        get => _settings.Current.ViewerWheelMode;
        set
        {
            if (_settings.Current.ViewerWheelMode == value)
            {
                return;
            }

            _ = SaveSettingsAsync(_settings.Current with { ViewerWheelMode = value });
            OnPropertyChanged();
        }
    }

    /// <summary>图片打开时的初始缩放方式。</summary>
    public ViewerInitialZoom ViewerInitialZoom
    {
        get => _settings.Current.ViewerInitialZoom;
        set
        {
            if (_settings.Current.ViewerInitialZoom == value)
            {
                return;
            }

            _ = SaveSettingsAsync(_settings.Current with { ViewerInitialZoom = value });
            OnPropertyChanged();
        }
    }

    /// <summary>幻灯片播放时选取下一张的顺序。</summary>
    public SlideShowPlayOrder SlideShowOrder
    {
        get => _settings.Current.SlideShowOrder;
        set
        {
            if (_settings.Current.SlideShowOrder == value)
            {
                return;
            }

            _ = SaveSettingsAsync(_settings.Current with { SlideShowOrder = value });
            OnPropertyChanged();
        }
    }

    /// <summary>幻灯片切换图片时的过渡方式。</summary>
    public SlideShowTransitionMode SlideShowTransition
    {
        get => _settings.Current.SlideShowTransition;
        set
        {
            if (_settings.Current.SlideShowTransition == value)
            {
                return;
            }

            _ = SaveSettingsAsync(_settings.Current with { SlideShowTransition = value });
            OnPropertyChanged();
        }
    }

    /// <summary>是否播放完整视频；关闭时按截取片段策略播放。</summary>
    public bool SlideShowFullVideoPlayback
    {
        get => _settings.Current.SlideShowFullVideoPlayback;
        set
        {
            if (_settings.Current.SlideShowFullVideoPlayback == value)
            {
                return;
            }

            _ = SaveSettingsAsync(_settings.Current with { SlideShowFullVideoPlayback = value });
            OnPropertyChanged();
        }
    }

    /// <summary>静音播放开关：是否启用背景音乐体系；关闭时放映完全无声。</summary>
    public bool SlideShowSilentPlayback
    {
        get => _settings.Current.SlideShowSilentPlayback;
        set
        {
            if (_settings.Current.SlideShowSilentPlayback == value)
            {
                return;
            }

            _ = SaveSettingsAsync(_settings.Current with { SlideShowSilentPlayback = value });
            OnPropertyChanged();
        }
    }

    /// <summary>幻灯片放映的背景音乐模式；仅在静音播放开启时生效。</summary>
    public BackgroundMusicMode SlideShowBackgroundMusic
    {
        get => _settings.Current.SlideShowBackgroundMusic;
        set
        {
            if (_settings.Current.SlideShowBackgroundMusic == value)
            {
                return;
            }

            _ = SaveSettingsAsync(_settings.Current with { SlideShowBackgroundMusic = value });
            OnPropertyChanged();
        }
    }

    /// <summary>背景音乐音量（0–1），设置界面以百分比呈现。</summary>
    public double SlideShowBackgroundMusicVolume
    {
        get => _settings.Current.SlideShowBackgroundMusicVolume;
        set
        {
            var clamped = Math.Clamp(value, 0, 1);

            if (_settings.Current.SlideShowBackgroundMusicVolume == clamped)
            {
                return;
            }

            _ = SaveSettingsAsync(_settings.Current with { SlideShowBackgroundMusicVolume = clamped });
            OnPropertyChanged();
        }
    }

    /// <summary>
    /// 幻灯片是否启用画面动画（Ken Burns）：开启后每张照片随机应用一种缓慢的
    /// 放大 / 缩小 / 左移 / 右移效果，仅对图片生效。
    /// </summary>
    public bool SlideShowAnimationEnabled
    {
        get => _settings.Current.SlideShowAnimationEnabled;
        set
        {
            if (_settings.Current.SlideShowAnimationEnabled == value)
            {
                return;
            }

            _ = SaveSettingsAsync(_settings.Current with { SlideShowAnimationEnabled = value });
            OnPropertyChanged();
        }
    }

    /// <summary>幻灯片放映是否以当前照片的虚化放大图作为背景；关闭为纯黑背景。</summary>
    public bool SlideShowBlurBackdrop
    {
        get => _settings.Current.SlideShowBlurBackdrop;
        set
        {
            if (_settings.Current.SlideShowBlurBackdrop == value)
            {
                return;
            }

            _ = SaveSettingsAsync(_settings.Current with { SlideShowBlurBackdrop = value });
            OnPropertyChanged();
        }
    }

    /// <summary>截取片段上限的合法档位（秒）。</summary>
    private static readonly int[] ClipPresetOptions = { 10, 30, 60, 90, 120 };

    /// <summary>截取片段的时长上限（秒），合法值 10/30/60/90/120，非法值回落 60。</summary>
    public int SlideShowClipPresetSeconds
    {
        get => _settings.Current.SlideShowClipPresetSeconds;
        set
        {
            var clamped = ClipPresetOptions.Contains(value) ? value : 60;

            if (_settings.Current.SlideShowClipPresetSeconds == clamped)
            {
                return;
            }

            _ = SaveSettingsAsync(_settings.Current with { SlideShowClipPresetSeconds = clamped });
            OnPropertyChanged();
        }
    }

    /// <summary>设置变更后的回调，供外壳重新应用主题与视图配置。</summary>
    public event EventHandler<AppSettings>? SettingsChanged;

    /// <summary>当前设置快照。</summary>
    public AppSettings Settings => _settings.Current;

    /// <summary>加载扫描源列表。</summary>
    [RelayCommand]
    public async Task LoadAsync()
    {
        var folders = await _libraryFolders.GetAllAsync();

        // GetAllAsync 内部使用 ConfigureAwait(false)，切回 UI 线程后再改绑定集合。
        await _dispatcherQueue.EnqueueAsync(() =>
        {
            Folders.Clear();

            foreach (var folder in folders)
            {
                Folders.Add(new LibraryFolderRow(folder));
            }

            FolderCountText = Folders.Count == 0
                ? "尚未添加文件夹"
                : $"共 {Folders.Count} 个文件夹";
            RefreshLastIndexText();
        });

        RefreshIdentityStatus();

        // 活跃会话随设置页加载刷新一次：MainWindow 可能在页面打开前已自动恢复共享。
        await _dispatcherQueue.EnqueueAsync(RefreshActiveSessions);
    }

    /// <summary>刷新稀疏包注册状态：注册脚本执行后无需重启应用即可看到最新状态。</summary>
    /// <remarks>查询需遍历当前用户已安装的包，故只在进入设置页时调用一次，不由界面绑定直接触发。</remarks>
    public void RefreshIdentityStatus() => IdentityStatusText = IdentityPackageService.GetStatusText();

    /// <summary>打开系统「默认应用」设置页。</summary>
    /// <remarks>
    /// Windows 不允许应用把自己设为默认：UserChoice 受哈希保护，程序改写会被系统重置，
    /// 也没有可用 API 弹「打开方式」对话框。故只能引导用户在系统设置里按文件类型选择宅片。
    /// </remarks>
    [RelayCommand]
    public async Task OpenDefaultAppsAsync()
    {
        // 顺带刷新：用户可能在系统设置里改过默认应用，回到本页时状态即为最新。
        RefreshIdentityStatus();

        await IdentityPackageService.OpenDefaultAppsSettingsAsync();
    }

    /// <summary>用系统默认程序打开随产物分发的第三方许可声明。</summary>
    /// <remarks>
    /// 声明文件由 csproj 的 Content 项复制到输出目录根，按磁盘路径解析
    /// （与 app.ico 同一约定：unpackaged 时 PRI 不索引 Content 项）。
    /// 文件缺失时明确提示而不静默，否则用户会以为按钮失效。
    /// </remarks>
    [RelayCommand]
    private void OpenThirdPartyNotices()
    {
        const string FileName = "THIRD-PARTY-NOTICES.md";
        var path = Path.Combine(AppContext.BaseDirectory, FileName);

        if (!File.Exists(path))
        {
            StatusText = "未找到第三方许可声明文件，请检查安装目录是否完整。";
            return;
        }

        // UseShellExecute 交给 shell 决定打开方式（.md 通常落到记事本或编辑器），
        // 与「在资源管理器中显示」同一模式，无需自行拼接命令行参数。
        using var process = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
    }

    /// <summary>加载音乐库目录列表。</summary>
    [RelayCommand]
    public async Task LoadMusicFoldersAsync()
    {
        var paths = _settings.Current.MusicLibraryPaths;

        await _dispatcherQueue.EnqueueAsync(() =>
        {
            MusicFolders.Clear();

            foreach (var path in paths)
            {
                MusicFolders.Add(new MusicFolderRow(path));
            }

            MusicStatusText = MusicFolders.Count == 0
                ? "尚未添加音乐目录"
                : $"共 {MusicFolders.Count} 个音乐目录";
        });
    }

    /// <summary>添加音乐目录：保存后立即重扫，让新目录下的曲目尽快可用。</summary>
    /// <param name="path">目录路径。</param>
    [RelayCommand]
    public async Task AddMusicFolderAsync(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        string normalized;

        try
        {
            // 与 JsonSettingsService.NormalizeMusicPaths 同口径：绝对路径且不带结尾分隔符，
            // 否则同一个目录会被判成两条记录。
            normalized = Path.GetFullPath(path)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception ex) when (ex is ArgumentException
                                      or NotSupportedException
                                      or PathTooLongException)
        {
            MusicStatusText = "路径无效，请重新选择。";
            return;
        }

        var current = _settings.Current.MusicLibraryPaths;

        if (current.Any(p => string.Equals(p, normalized, StringComparison.OrdinalIgnoreCase)))
        {
            MusicStatusText = "该目录已在音乐库中。";
            return;
        }

        var updated = _settings.Current with { MusicLibraryPaths = [.. current, normalized] };
        await SaveMusicSettingsAsync(updated);

        var count = await _musicLibrary.ScanAsync();
        MusicStatusText = $"已添加并完成扫描，音乐库共 {count} 首";
    }

    /// <summary>移除音乐目录：其下曲目经重扫后自然从音乐库消失。</summary>
    /// <param name="row">目标目录行。</param>
    [RelayCommand]
    public async Task RemoveMusicFolderAsync(MusicFolderRow? row)
    {
        if (row is null)
        {
            return;
        }

        var updated = _settings.Current with
        {
            MusicLibraryPaths = _settings.Current.MusicLibraryPaths
                .Where(p => !string.Equals(p, row.Path, StringComparison.OrdinalIgnoreCase))
                .ToList()
        };

        await SaveMusicSettingsAsync(updated);

        var count = await _musicLibrary.ScanAsync();
        MusicStatusText = $"已移除：{row.Path}，音乐库剩余 {count} 首";
    }

    /// <summary>保存音乐库设置：落盘、广播变更并刷新界面列表。</summary>
    /// <param name="settings">新的设置快照。</param>
    private async Task SaveMusicSettingsAsync(AppSettings settings)
    {
        await _settings.SaveAsync(settings);
        SettingsChanged?.Invoke(this, settings);
        await LoadMusicFoldersAsync();
    }

    /// <summary>添加扫描源，成功后立即索引新添加的文件夹，让新增媒体尽快可用。</summary>
    /// <param name="path">目录路径。</param>
    [RelayCommand]
    public async Task AddFolderAsync(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        string normalized;

        try
        {
            normalized = PathGuard.NormalizeDirectory(path);
            await _libraryFolders.AddAsync(normalized);
            await LoadAsync();
        }
        catch (ArgumentException ex)
        {
            StatusText = $"路径无效：{ex.Message}";
            return;
        }

        var added = Folders.FirstOrDefault(
            f => string.Equals(f.Path, normalized, StringComparison.OrdinalIgnoreCase));

        if (added is null)
        {
            return;
        }

        // 已有全量索引在跑时不叠加单源扫描，避免两个任务并发写同一批路径；
        // 新增文件夹可稍后用「立即索引」补扫。
        if (IsIndexing)
        {
            StatusText = "已有索引任务进行中，新增文件夹可稍后用「立即索引」扫描。";
            return;
        }

        IsIndexing = true;

        try
        {
            await ScanFolderAsync(added);
            StatusText = $"已添加并完成索引：{added.DisplayName}";
            StartMetadataBackfillAsync();
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException
                                      or UnauthorizedAccessException)
        {
            StatusText = "索引中断，请检查目录权限后重试";
        }
        finally
        {
            IsIndexing = false;
            NotifyIndexingStateChanged();
        }
    }

    /// <summary>重建单个扫描源目录的索引：只扫描该目录，不触发其它扫描源。</summary>
    /// <param name="row">目标扫描源。</param>
    [RelayCommand(CanExecute = nameof(CanStartIndexing))]
    public async Task ReindexFolderAsync(LibraryFolderRow? row)
    {
        if (row is null || IsIndexing)
        {
            return;
        }

        IsIndexing = true;
        NotifyIndexingStateChanged();

        try
        {
            await ScanFolderAsync(row);
            StatusText = $"已重建索引：{row.DisplayName}";
            StartMetadataBackfillAsync();
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException
                                      or UnauthorizedAccessException)
        {
            StatusText = "索引中断，请检查目录权限后重试";
        }
        finally
        {
            IsIndexing = false;
            NotifyIndexingStateChanged();
        }
    }

    /// <summary>在指定扫描源下创建子文件夹；空文件夹不产生索引条目，无需触发扫描。</summary>
    /// <param name="args">目标扫描源与新子文件夹名称。</param>
    [RelayCommand]
    public async Task CreateSubFolderAsync((LibraryFolderRow? Row, string? Name) args)
    {
        var (row, name) = args;

        if (row is null || string.IsNullOrWhiteSpace(name))
        {
            return;
        }

        var target = Path.Combine(row.Path, name.Trim());

        if (Directory.Exists(target))
        {
            StatusText = "同名文件夹已存在。";
            return;
        }

        try
        {
            await Task.Run(() => Directory.CreateDirectory(target));
            StatusText = $"已创建文件夹：{name.Trim()}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusText = $"创建失败：{ex.Message}";
        }
    }

    /// <summary>重命名扫描源：磁盘目录改名后迁移库记录，清理旧索引条目并按新路径重新扫描。</summary>
    /// <param name="args">目标扫描源与新目录名。</param>
    [RelayCommand(CanExecute = nameof(CanStartIndexing))]
    public async Task RenameFolderAsync((LibraryFolderRow? Row, string? Name) args)
    {
        var (row, newName) = args;

        if (row is null || IsIndexing || string.IsNullOrWhiteSpace(newName))
        {
            return;
        }

        var rawNewPath = Path.Combine(
            Path.GetDirectoryName(row.Path) ?? string.Empty,
            newName.Trim());

        // 入库前必须规范化，与 AddFolderAsync 保持同一口径：库里的路径都是规范化后的形态，
        // 直接用拼接结果入库会让索引的前缀比对失配，留下无法对账的僵尸记录。
        string newPath;

        try
        {
            newPath = PathGuard.NormalizeDirectory(rawNewPath);
        }
        catch (ArgumentException ex)
        {
            StatusText = $"路径无效：{ex.Message}";
            return;
        }

        if (string.Equals(newPath, row.Path, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        try
        {
            await Task.Run(() => Directory.Move(row.Path, rawNewPath));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusText = $"重命名失败：{ex.Message}";
            return;
        }

        // 旧路径下的索引条目整体失效：删除后按新路径入库重建，扫描自带对账保证一致。
        var stalePaths = await _mediaItems.GetPathsUnderDirectoryAsync(row.Path);

        if (stalePaths.Count > 0)
        {
            var stalePairs = await _mediaItems.GetIdPathHashesByPathsAsync(stalePaths);
            await _mediaItems.DeleteByPathsAsync(stalePaths);
            await InvalidateThumbnailsAsync(stalePaths, stalePairs);
        }

        await _libraryFolders.RemoveAsync(row.Folder.Id);
        await _libraryFolders.AddAsync(newPath);
        await LoadAsync();

        var renamed = Folders.FirstOrDefault(
            f => string.Equals(f.Path, newPath, StringComparison.OrdinalIgnoreCase));

        if (renamed is null)
        {
            return;
        }

        IsIndexing = true;
        NotifyIndexingStateChanged();

        try
        {
            await ScanFolderAsync(renamed);
            StatusText = $"已重命名并完成索引：{renamed.DisplayName}";
            StartMetadataBackfillAsync();
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException
                                      or UnauthorizedAccessException)
        {
            StatusText = "重命名完成，但索引中断，请稍后用「立即索引」补扫。";
        }
        finally
        {
            IsIndexing = false;
            NotifyIndexingStateChanged();
        }
    }

    /// <summary>删除扫描源文件夹：整个文件夹移入系统回收站，并清理图库索引与扫描源记录。</summary>
    /// <param name="row">目标扫描源。</param>
    [RelayCommand(CanExecute = nameof(CanStartIndexing))]
    public async Task DeleteFolderAsync(LibraryFolderRow? row)
    {
        if (row is null || IsIndexing)
        {
            return;
        }

        var removed = await Task.Run(() => RecycleBinHelper.SendToRecycleBin(row.Path));

        if (!removed)
        {
            StatusText = "删除失败：文件夹可能正被占用，请关闭相关程序后重试。";
            return;
        }

        var staleCount = await RemoveFolderAsync(row);
        StatusText = $"已删除文件夹（移入回收站），并清理 {staleCount} 条索引。";
    }

    /// <summary>对单个扫描源执行索引扫描并回写扫描时间；供「立即索引」、自动索引与单目录重建共用。</summary>
    /// <param name="row">目标扫描源。</param>
    private async Task ScanFolderAsync(LibraryFolderRow row)
    {
        StatusText = $"正在扫描：{row.Folder.Path}";
        IndexedCount = 0;
        IndexProgress = 0;

        // 以该目录已索引条目数估算本次总量：重扫时与本次发现集合接近。
        var estimatedTotal = await _mediaItems.CountByQueryAsync(
            new MediaQuery { DirectoryPath = row.Folder.Path });

        if (estimatedTotal == 0)
        {
            // 首次索引库中尚无该目录条目：在线程池用枚举器快速统计受支持文件数作为分母。
            // 只做 FileInfo 遍历（不解码、不写库），代价远低于索引本身，换来真实的百分比反馈，
            // 否则进度只能停在不确定模式，左栏标题后无法追加百分比。
            var root = PathGuard.NormalizeDirectory(row.Folder.Path);
            var counter = new InaccessibleDirectoryCounter();
            estimatedTotal = await Task.Run(() =>
                FileSystemMediaFileEnumerator.Instance.Enumerate(root, counter).Count());
        }

        IsIndexProgressIndeterminate = estimatedTotal == 0;

        var progress = new Progress<IndexingProgress>(p =>
        {
            IndexedCount = p.ProcessedCount;
            if (estimatedTotal > 0)
            {
                IndexProgress = Math.Min(100.0, (double)p.ProcessedCount / estimatedTotal * 100);
            }

            StatusText = p.Phase == IndexingPhase.Reconciling
                ? $"已处理 {p.ProcessedCount} 个文件，正在清理失效条目…"
                : $"已处理 {p.ProcessedCount} 个文件";
        });

        // 扫描整体交给线程池：枚举器是惰性迭代，首批写入前的那段枚举原本在调用线程
        // （即 UI 线程）上同步执行，目录里文件极多时会把消息循环卡住数秒乃至更久，
        // 表现为界面无响应。进度仍经 Progress 回到 UI 线程更新，界面全程可响应。
        // 索引期间暂停后台内容指纹回填：两者都需逐文件读盘，同时运行会争抢磁盘让扫描明显变慢。
        _hashBackfill.Pause();

        try
        {
            var report = await Task.Run(() => _indexingService.ScanAsync(row.Folder, progress));
            IndexProgress = 100;
            row.UpdateLastScan(report.CompletedUtc);
            RefreshLastIndexText();

            // 对账误删防护的可观测出口：存在不可访问目录时发现集合不完整，
            // 服务端已跳过失效条目清理，须明确告知用户（否则「条目没被清掉」会被误判为扫描失灵）。
            if (report.InaccessibleDirectoryCount > 0)
            {
                StatusText = report.InaccessibleDirectoryCount == 1
                    ? "警告：1 个子目录无法访问，本次已跳过失效条目清理以保护索引数据。"
                    : $"警告：{report.InaccessibleDirectoryCount} 个子目录无法访问，本次已跳过失效条目清理以保护索引数据。";
            }
        }
        finally
        {
            _hashBackfill.Resume();
        }
    }

    /// <summary>汇总各扫描源的最近扫描时间，刷新「上次索引」展示文本。</summary>
    private void RefreshLastIndexText()
    {
        var last = Folders
            .Where(f => f.LastScanUtc.HasValue)
            .Select(f => f.LastScanUtc!.Value)
            .DefaultIfEmpty(DateTimeOffset.MinValue)
            .Max();

        LastIndexText = last == DateTimeOffset.MinValue
            ? "尚未索引"
            : $"上次索引：{last.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture)}";
    }

    /// <summary>索引完成后发起后台元数据回填：为新建或重建的索引条目补上宽高与时长。</summary>
    /// <remarks>
    /// 回填与索引刻意解耦：扫描完成时界面已经可用，回填只是让下次打开该文件夹更快，
    /// 故不参与扫描的状态流转、不向用户暴露进度，失败也无需打断用户当前操作。
    /// 已在回填时直接返回而不排队：两个回填任务会各自取到同一批待处理条目
    /// （彼此的更新尚未提交），重复探测同一批文件并在数据库写锁上互相等待，
    /// 叠加的持续文件 IO 会让前台浏览表现为卡死。
    /// 落下的条目由常驻续跑循环（若已启动）或下次索引后的回填接手。
    /// </remarks>
    private void StartMetadataBackfillAsync()
    {
        _ = RunBackfillRoundAsync();
    }

    /// <summary>发起一轮回填（最多 25 批）；返回本轮处理条数，-1 表示因互锁未执行。</summary>
    /// <remarks>
    /// 用互锁标志而非布尔字段做排他：扫描回调、启动流程与常驻循环可能并发进入。
    /// 扫描触发的调用不关心返回值；常驻循环用它区分「清零」与「本轮被占用」。
    /// </remarks>
    private async Task<int> RunBackfillRoundAsync()
    {
        if (Interlocked.CompareExchange(ref _backfillRunning, 1, 0) != 0)
        {
            return -1;
        }

        try
        {
            return await _metadataBackfill.BackfillAllAsync();
        }
        catch (OperationCanceledException)
        {
            // 取消属预期行为，未完成的条目会在下一轮继续推进。
            return -1;
        }
        finally
        {
            Interlocked.Exchange(ref _backfillRunning, 0);
        }
    }

    /// <summary>启动元数据回填的常驻续跑循环（幂等，进程内一份）。</summary>
    /// <remarks>
    /// 断点续跑：每轮回填最多推进 25 批（5000 条），存量条目要等「下次索引」才能继续；
    /// 本循环让余量在应用存续期间按间隔自动推进直至清零。延迟首轮避开启动首屏的
    /// 缩略图解码与磁盘缓存扫描的 IO 竞争；每批独立提交，应用退出时未完成部分随
    /// 进程终止，无状态损坏，下次启动自动接续。
    /// </remarks>
    public void StartBackfillResidency()
    {
        if (Interlocked.CompareExchange(ref _residencyStarted, 1, 0) != 0)
        {
            return;
        }

        _ = RunBackfillResidencyLoopAsync();
    }

    private async Task RunBackfillResidencyLoopAsync()
    {
        try
        {
            await Task.Delay(BackfillStartupDelay);

            while (true)
            {
                var processed = await RunBackfillRoundAsync();

                // 0 = 本轮清零（无待处理条目）：循环退出，之后新增扫描源经扫描流程触发。
                // -1 = 本轮被扫描触发的回填占用互锁（或取消）：让出，按间隔重试。
                if (processed == 0)
                {
                    return;
                }

                await Task.Delay(BackfillResidencyInterval);
            }
        }
        catch (Exception)
        {
            // 数据库等基础设施异常时终止常驻循环：反复重试只会持续占盘且必然失败，
            // 落下的条目由下次索引或下次启动接手。静默即可，不打扰用户。
        }
    }


    /// <summary>扫描任务进入或退出后统一刷新相关命令的可用状态。</summary>
    private void NotifyIndexingStateChanged()
    {
        StartIndexingCommand.NotifyCanExecuteChanged();
        ReindexFolderCommand.NotifyCanExecuteChanged();
    }

    /// <summary>移除扫描源并清理其下的索引条目；返回清理的索引条目数。</summary>
    /// <param name="row">待移除的扫描源。</param>
    [RelayCommand]
    public async Task<int> RemoveFolderAsync(LibraryFolderRow? row)
    {
        if (row is null)
        {
            return 0;
        }

        var stalePaths = await _mediaItems.GetPathsUnderDirectoryAsync(row.Folder.Path);

        if (stalePaths.Count > 0)
        {
            var stalePairs = await _mediaItems.GetIdPathHashesByPathsAsync(stalePaths);
            await _mediaItems.DeleteByPathsAsync(stalePaths);
            await InvalidateThumbnailsAsync(stalePaths, stalePairs);
        }

        await _libraryFolders.RemoveAsync(row.Folder.Id);
        await LoadAsync();

        StatusText = $"已移除扫描源并清理 {stalePaths.Count} 条索引";
        return stalePaths.Count;
    }

    /// <summary>批量清理指定媒体的内存位图与磁盘缩略图条目。</summary>
    /// <param name="paths">源媒体文件完整路径。</param>
    /// <param name="pairs">删除索引前查得的主键、路径与内容指纹。</param>
    /// <remarks>逐条 Invalidate 含同步文件删除，大目录放线程池避免阻塞界面；不接受取消令牌，与索引清理同属必须完成的收尾。
    /// 已收藏条目的缩略图缓存必须保留：收藏独立于索引，缺失收藏仍依赖缓存展示。主键映射查不到时按 0 走路径键。</remarks>
    private async Task InvalidateThumbnailsAsync(
        IReadOnlyList<string> paths,
        IReadOnlyList<(long Id, string Path, string? ContentHash)> pairs)
    {
        var hashes = pairs
            .Where(pair => !string.IsNullOrWhiteSpace(pair.ContentHash))
            .Select(pair => pair.ContentHash!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var favoriteHashes = await _favorites.GetFavoriteHashesAsync(hashes, CancellationToken.None);

        await Task.Run(() =>
        {
            var idsByPath = pairs.ToDictionary(
                pair => pair.Path,
                pair => (pair.Id, pair.ContentHash),
                StringComparer.OrdinalIgnoreCase);

            foreach (var path in paths)
            {
                var (id, contentHash) = idsByPath.TryGetValue(path, out var pair) ? pair : (0, null);

                if (!string.IsNullOrWhiteSpace(contentHash) && favoriteHashes.Contains(contentHash))
                {
                    continue;
                }

                _thumbnails.Invalidate(id, contentHash, path);
            }
        }, CancellationToken.None);
    }

    /// <summary>对全部启用的扫描源执行索引扫描。</summary>
    [RelayCommand(CanExecute = nameof(CanStartIndexing))]
    public async Task StartIndexingAsync()
    {
        if (IsIndexing)
        {
            return;
        }

        IsIndexing = true;
        NotifyIndexingStateChanged();

        try
        {
            foreach (var row in Folders.Where(f => f.Folder.IsEnabled).ToList())
            {
                await ScanFolderAsync(row);
            }

            StatusText = "索引完成";
            StartMetadataBackfillAsync();
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException
                                      or UnauthorizedAccessException)
        {
            StatusText = "索引中断，请检查目录权限后重试";
        }
        finally
        {
            IsIndexing = false;
            NotifyIndexingStateChanged();
        }
    }

    private bool CanStartIndexing() => !IsIndexing;

    private async Task SaveSettingsAsync(AppSettings settings)
    {
        await _settings.SaveAsync(settings);
        SettingsChanged?.Invoke(this, settings);
    }

    /// <summary>刷新活跃会话展示；服务未运行时归零。须在 UI 线程调用。</summary>
    /// <remarks>会话元数据只存内存且 IP 经脱敏，本方法不回传任何令牌。</remarks>
    public void RefreshActiveSessions()
    {
        var sessions = _webServer?.ActiveSessions ?? [];

        HasActiveSessions = sessions.Count > 0;
        ActiveSessions = sessions;
    }

    /// <summary>吊销全部活跃会话：所有已登录设备将需要重新登录。</summary>
    public void RevokeAllSessions()
    {
        _webServer?.RevokeAllSessions();
        RefreshActiveSessions();
    }

    /// <summary>按公开会话 ID 踢出单个设备；该设备下次请求即 401，需重新登录。</summary>
    /// <param name="sessionId">会话的公开 ID（来自 ActiveSessions，非认证令牌）。</param>
    public void RevokeSessionById(string sessionId)
    {
        _webServer?.RevokeSessionById(sessionId);
        RefreshActiveSessions();
    }

    /// <summary>应用局域网 Web 访问配置：保存设置并按需启停服务。</summary>
    /// <param name="isEnabled">是否启用。</param>
    /// <param name="port">监听端口。</param>
    /// <param name="bindAddress">绑定的本机 IPv4 地址；空串表示全部网卡，null 表示沿用当前设置。</param>
    /// <remarks>
    /// 密码不由调用方传入：它由 <see cref="SetWebPasswordEnabledAsync"/> 随机生成并落盘。
    /// 但共享开关每切换一次（开启或关闭）都会换一个新密码——旧密码随即作废，
    /// 保证同一个 6 位码不会被带进下一次共享；密码开关本身仍保持启用状态（关闭共享不清密码）。
    /// 已开启状态下改端口 / 网卡不换密码，否则调一次端口就要每台手机重新登录。
    /// </remarks>
    public async Task ApplyWebSharingAsync(bool isEnabled, int port, string? bindAddress = null)
    {
        var current = _settings.Current;
        var plain = current.WebPasswordPlain;
        var hash = current.WebPasswordHash;

        // 只在「开关状态确实变了」时换码：值没变的应用（初次回填、改端口、改网卡）不能换，
        // 否则调一次端口就要每台手机重新登录。hash 非空才算「密码确实启用」，
        // 旧版本遗留的「仅哈希无明文」也在此顺带补齐明文。
        if (isEnabled != current.IsWebSharingEnabled && hash is not null)
        {
            plain = GenerateWebPassword();
            hash = AuthService.HashPassword(plain);
        }

        var updated = current with
        {
            IsWebSharingEnabled = isEnabled,
            WebSharingPort = Math.Clamp(port, 1024, 65535),
            WebSharingBindAddress = bindAddress ?? current.WebSharingBindAddress,
            WebPasswordPlain = plain,
            WebPasswordHash = hash
        };

        await _settings.SaveAsync(updated);
        SettingsChanged?.Invoke(this, updated);

        OnPropertyChanged(nameof(WebAccessPassword));
        OnPropertyChanged(nameof(WebAccessPasswordText));
        OnPropertyChanged(nameof(IsWebPasswordEnabled));

        await RestartWebServerAsync(updated);
    }

    /// <summary>当前访问密码的明文（未启用密码时为 null）；仅供界面回显。</summary>
    public string? WebAccessPassword => _settings.Current.WebPasswordPlain;

    /// <summary>
    /// 是否已启用访问密码：明文或哈希任一存在即为真。
    /// 旧版本只存哈希、无法回显明文，此时开关仍须显示为开启，否则会误判成「无密码」。
    /// </summary>
    public bool IsWebPasswordEnabled =>
        !string.IsNullOrEmpty(WebAccessPassword)
        || !string.IsNullOrEmpty(_settings.Current.WebPasswordHash);

    /// <summary>界面显示的密码文本：旧版哈希解不出明文，明确提示需要重新生成。</summary>
    public string WebAccessPasswordText =>
        !string.IsNullOrEmpty(WebAccessPassword)
            ? WebAccessPassword
            : IsWebPasswordEnabled ? "旧密码（点「重新生成」更换）" : "未启用密码";

    /// <summary>切换访问密码：开启时随机生成 6 位数字，关闭时清除哈希与明文，随后按需重建服务。</summary>
    /// <param name="enabled">true 表示生成并启用；false 表示清除。</param>
    /// <remarks>
    /// 密码不再由用户自定义，因此不走 <see cref="AuthService.ValidatePasswordStrength"/>：
    /// 那条规则要求 8 位以上且不能纯数字，与「6 位数字随机码」的形态互斥。
    /// 强度改由「系统随机 + 登录限流（10 次/分钟）+ 失败锁定」共同承担，而不是字符复杂度。
    /// </remarks>
    public async Task SetWebPasswordEnabledAsync(bool enabled)
    {
        var plain = enabled ? GenerateWebPassword() : null;

        var updated = _settings.Current with
        {
            WebPasswordPlain = plain,
            WebPasswordHash = plain is null ? null : AuthService.HashPassword(plain)
        };

        await _settings.SaveAsync(updated);
        SettingsChanged?.Invoke(this, updated);

        OnPropertyChanged(nameof(WebAccessPassword));
        OnPropertyChanged(nameof(WebAccessPasswordText));
        OnPropertyChanged(nameof(IsWebPasswordEnabled));

        await RestartWebServerAsync(updated);
    }

    /// <summary>生成 6 位随机数字密码；首位避免 0，防止被误读成位数不足。</summary>
    private static string GenerateWebPassword()
    {
        const int Length = 6;
        Span<char> buffer = stackalloc char[Length];

        // 访问密码属认证凭据，必须用 CSPRNG：Random.Shared 是伪随机，
        // 状态可由足够多的输出反推，进而预测后续生成的密码。
        buffer[0] = (char)('1' + RandomNumberGenerator.GetInt32(9));

        for (var i = 1; i < Length; i++)
        {
            buffer[i] = (char)('0' + RandomNumberGenerator.GetInt32(10));
        }

        return new string(buffer);
    }

    /// <summary>按给定设置重建 Web 服务实例并刷新状态；调用方负责先落盘并广播。</summary>
    /// <param name="settings">已保存的设置快照。</param>
    private async Task RestartWebServerAsync(AppSettings settings)
    {
        // 端口或密码变更都需要重建服务器实例（AuthService 不可变）。
        await StopWebServerAsync();

        if (!settings.IsWebSharingEnabled)
        {
            WebStatusText = "未启用";
            WebAccessUrls = [];
            RefreshActiveSessions();
            return;
        }

        // 公用网络（机场、咖啡厅 Wi-Fi）下拒绝暴露：此时同网段任意设备都可能浏览整个媒体库，
        // 未设密码时即完全公开。绑定到具体网卡可收敛暴露面，但闸门保持一致——公用网络下不启动。
        if (NetworkCategoryDetector.IsPublicNetwork())
        {
            WebStatusText = "已拒绝启动：当前网络为「公用」，请切换为「专用」网络后再开启共享。";
            WebAccessUrls = [];
            return;
        }

        try
        {
            _webServer = _webServerFactory();
            await _webServer.StartAsync();

            // 状态文字与地址分离：地址由界面渲染为可点击链接，纯文本拼接无法承载点击语义。
            WebStatusText = "已启动，点击地址可在浏览器中打开：";
            WebAccessUrls = _webServer.ActiveUrls;
            RefreshActiveSessions();
        }
        catch (Exception ex) when (ex is SocketException
                                      or IOException
                                      or InvalidOperationException
                                      or ArgumentOutOfRangeException
                                      or ObjectDisposedException)
        {
            WebStatusText = "启动失败：端口可能被占用或所选网卡地址已失效，请检查后重试。";
            WebAccessUrls = [];
        }
    }

    /// <summary>收口局域网共享：停止服务并把开关落盘为关闭，使下次启动默认不启用。</summary>
    /// <remarks>
    /// 供退出与启动两处调用：退出时立即停监听；启动时复位上次未正常退出残留的开启状态。
    /// 必须经本类收口：服务器实例的唯一持有者是本类，绕开它停止会让监听残留、端口一直被占用。
    /// 不能复用 <see cref="ApplyWebSharingAsync"/>：那条路径在开关变化时会换密码，
    /// 这里只是复位运行状态，不应无谓作废旧密码。
    /// 全程 ConfigureAwait(false) 且不碰绑定属性：退出可能从窗口关闭事件同步等待，
    /// 启动复位时界面尚未绑定，两者都不需要 UI 线程参与。
    /// </remarks>
    public async Task ShutdownWebSharingAsync()
    {
        if (_webServer is not null)
        {
            await StopWebServerAsync().ConfigureAwait(false);
        }

        var current = _settings.Current;
        if (current.IsWebSharingEnabled)
        {
            var updated = current with { IsWebSharingEnabled = false };
            await _settings.SaveAsync(updated).ConfigureAwait(false);
        }
    }

    /// <summary>停止并释放当前 Web 服务实例，清空运行状态。</summary>
    private async Task StopWebServerAsync()
    {
        if (_webServer is null)
        {
            return;
        }

        await _webServer.StopAsync().ConfigureAwait(false);
        await _webServer.DisposeAsync().ConfigureAwait(false);
        _webServer = null;
    }
}

/// <summary>扫描源列表行，用于在界面上呈现并可就地更新扫描时间。</summary>
public sealed partial class LibraryFolderRow : ObservableObject
{
    [ObservableProperty]
    private DateTimeOffset? _lastScanUtc;

    public LibraryFolderRow(LibraryFolder folder)
    {
        Folder = folder;
        _lastScanUtc = folder.LastScanUtc;
    }

    /// <summary>底层扫描源。</summary>
    public LibraryFolder Folder { get; }

    /// <summary>目录路径。</summary>
    public string Path => Folder.Path;

    /// <summary>展示名称。</summary>
    public string DisplayName => Folder.DisplayName;

    /// <summary>是否启用。</summary>
    public bool IsEnabled => Folder.IsEnabled;

    /// <summary>最近扫描时间的展示文本。</summary>
    public string LastScanText =>
        LastScanUtc.HasValue
            ? LastScanUtc.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture)
            : "尚未扫描";

    /// <summary>更新扫描时间并刷新展示文本。</summary>
    public void UpdateLastScan(DateTimeOffset scannedUtc)
    {
        LastScanUtc = scannedUtc;
        OnPropertyChanged(nameof(LastScanText));
    }
}

/// <summary>音乐库目录行，用于在界面上呈现并可就地移除。</summary>
public sealed class MusicFolderRow
{
    /// <summary>初始化目录行。</summary>
    /// <param name="path">目录完整路径。</param>
    public MusicFolderRow(string path)
    {
        Path = path;
    }

    /// <summary>目录完整路径。</summary>
    public string Path { get; }
}
