/**
 * 图库页视图模型（主文件）：筛选、集合与分页加载。
 * 职责：维护排序/筛选/搜索状态并按条件分页加载媒体条目，管理集合替换与页头统计；
 *      删除链路（回收站 + 通知条）见 GalleryViewModel.Delete.cs，
 *      缩略图调度与尺寸预取管线见 GalleryViewModel.Thumbnails.cs。
 * 复用约定：数据访问全部经 IMediaItemRepository 与 IFavoriteRepository，禁止在此编写 SQL 或直接触碰文件系统；
 *          收藏相关视图（收藏夹 / 分组 / 未分组）从独立收藏表查询，可返回索引缺失的收藏条目；
 *          列表查询与页头统计共用同一组条件，保证两处条件同源、数字与内容一致。
 * 关键约束：分页为追加模式，切换筛选或搜索时必须先清空集合并把 Skip 归零，否则会串页；
 *          非随机排序翻页以已加载末条构造键集游标，删除收缩集合后游标天然落在新末条上；
 *          随机排序由固定 random_rank 游标分页，翻页自上一页末条之后推进。
 */

using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;
using ZhaiPhotos.Core.Abstractions;
using ZhaiPhotos.Core.Models;
using ZhaiPhotos.Core.Services;
using ZhaiPhotos.Services;

namespace ZhaiPhotos.ViewModels;

/// <summary>图库页视图模型。</summary>
public sealed partial class GalleryViewModel : ObservableObject, IDisposable
{
    private const int PageSize = 50;

    /// <summary>切换视图触发后台强制 GC 的已释放条目数阈值：低于该值交由常规 GC 自然回收，
    /// 避免为几百 KB 的回收付出全堆标记的停顿。</summary>
    private const int AggressiveGcItemThreshold = 300;

    /// <summary>
    /// 切换视图后触发内存压缩的托管堆阈值：低于此值跳过 GC——
    /// blocking 式收集是 STW（冻结含 UI 线程在内的全部托管线程），只有在
    /// 位图大量驻留、不压缩会演变为分配风暴时才值得付出这笔停顿。
    /// </summary>
    private const long MemoryCompactionThresholdBytes = 1024L * 1024 * 1024;

    /// <summary>随机序值的取模上界，须与 Schema v4 触发器/回填的表达式严格一致。</summary>
    private const long RandomRankModulus = 2147483647;

    private readonly IMediaItemRepository _mediaItems;
    private readonly IFavoriteRepository _favorites;
    private readonly IFavoriteGroupRepository _favoriteGroups;
    private readonly IFolderLazyIndexService _folderLazyIndex;
    private readonly IThumbnailService _thumbnails;
    private readonly IRecycleBinService _recycleBin;
    private readonly IUiDispatcher _dispatcherQueue;

    /// <summary>当前文件夹清单（当前目录直接文件，已过滤与排序）；文件夹视图懒索引的内存数据源。</summary>
    private List<MediaItem> _folderFiles = [];
    private List<MediaItem> _folderOrdered = [];

    /// <summary>窗口内已入库条目缓存（路径 → 完整条目），以及已提交窗口索引的路径集合。</summary>
    private readonly Dictionary<string, MediaItem> _folderIndexed = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _folderIndexedPaths = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>文件夹视图已加载显示的条目数（按页推进）。</summary>
    private int _folderLoadedCount;

    /// <summary>未入库临时条目的负主键发生器：保证当前列表内每个临时条目主键唯一（查看器按主键定位）。</summary>
    private long _nextFolderTempId;

    private CancellationTokenSource? _folderIndexCts;
    private int _folderIndexGeneration;

    /// <summary>条目集合被整体替换（切目录 / 筛选 / 搜索 / 重载）时触发。
    /// 翻页追加与删除只发 ItemCount 通知，不发本事件——页面据此区分「替换需回顶重建」
    /// 与「追加/收缩须保持滚动位置」两种语义。</summary>
    public event EventHandler? ItemsReplaced;

    /// <summary>等高视图（ItemsRepeater）选择服务：以条目引用维护选中集合并回写 IsSelected。</summary>
    public GallerySelectionService JustifiedSelection { get; }

    private MediaKind? _kindFilter;
    private bool _onlyFavorites;
    private long? _categoryFilter;
    private string? _categoryName;

    /// <summary>收藏分组主键；有值时只显示该分组内的收藏条目。</summary>
    private long? _favoriteGroupId;

    /// <summary>是否只显示「已收藏但未归入任何分组」的条目。</summary>
    private bool _onlyUngrouped;

    private string? _favoriteGroupName;
    private string? _directoryPath;
    private string? _directoryName;
    private MediaSortKey _sortKey = MediaSortKey.ModifiedDate;
    private SortDirection _sortDirection = SortDirection.Descending;
    private int _randomSeed;

    /// <summary>随机浏览的游标（random_rank 起点，含端点）；视图重置（洗牌）时生成，翻页时推进。
    /// 取值域与 Schema v4 的 rank 一致：[0, RandomRankModulus - 1]。</summary>
    private long? _randomCursor;
    private string _searchText = string.Empty;

    private ObservableCollection<MediaItemViewModel> _items = [];

    /// <summary>条目集合，供界面做增量虚拟化展示。</summary>
    /// <remarks>
    /// 重置（切换文件夹/导航）时整体替换实例而非原地清空再逐条添加：新集合尚无绑定订阅者，
    /// 填充不触发任何集合通知，随后一次属性通知完成 ItemsSource 整体替换，界面只重建一轮。
    /// 原地逐条添加会为每条付一次双视图集合通知，切换文件夹时的 UI 卡顿主要来自这里。
    /// </remarks>
    public ObservableCollection<MediaItemViewModel> Items => _items;

    /// <summary>原地 Clear + Add 替换条目内容（保持集合实例）。
    /// 让 ItemsRepeater 走 CollectionChanged 路径（Reset + Add）：由框架正确处理清空旧元素与按新集合
    /// realize，与方形 GridView 的 ContainerContentChanging 兜底路径一致；无需页面层手动
    /// ItemsSource=null/new 重建，避免旧元素挂着上一列表缩略图、ForceCreate 后旧元素不释放等
    /// ItemsRepeater 复用残留类问题。
    /// 仅补发 ItemCount 通知：Items 实例未变，x:Bind 无需重新赋值。</summary>
    private void ReplaceItemsCore(IReadOnlyList<MediaItemViewModel> fresh)
    {
        _items.Clear();
        foreach (var item in fresh)
        {
            _items.Add(item);
        }

        _deferredEvictions.Clear();
        OnPropertyChanged(nameof(ItemCount));
        ItemsReplaced?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>数据库侧累计读取的条目数（分页游标）。删除只收缩界面集合、不回退该游标，
    /// 否则增量分页的 Skip 与数据库偏移错位，已展示的条目会被重复拉取。</summary>
    private int _loadedCount;

    [ObservableProperty]
    private bool _isLoading;

    /// <summary>内容区查询就绪状态：页面初始化即为 true（先 loading 后出内容），首次加载撤除。</summary>
    [ObservableProperty]
    private bool _isQuerying = true;

    /// <summary>最近一次加载是否失败；空状态据此显示失败提示而非「没有照片或视频」。
    /// 每次发起新查询时复位，成功完成时再次复位。</summary>
    [ObservableProperty]
    private bool _isLoadFailed;

    [ObservableProperty]
    private bool _hasMore = true;

    [ObservableProperty]
    private string _statusText = "就绪";

    [ObservableProperty]
    private MediaItemViewModel? _selectedItem;

    [ObservableProperty]
    private int _photoTotal;

    [ObservableProperty]
    private int _videoTotal;

    public GalleryViewModel(
        IMediaItemRepository mediaItems,
        IFavoriteRepository favorites,
        IFavoriteGroupRepository favoriteGroups,
        IFolderLazyIndexService folderLazyIndex,
        IThumbnailService thumbnails,
        IRecycleBinService recycleBin,
        IUiDispatcher? dispatcherQueue = null)
    {
        ArgumentNullException.ThrowIfNull(mediaItems);
        ArgumentNullException.ThrowIfNull(favorites);
        ArgumentNullException.ThrowIfNull(favoriteGroups);
        ArgumentNullException.ThrowIfNull(folderLazyIndex);
        ArgumentNullException.ThrowIfNull(thumbnails);
        ArgumentNullException.ThrowIfNull(recycleBin);

        _mediaItems = mediaItems;
        _favorites = favorites;
        _favoriteGroups = favoriteGroups;
        _folderLazyIndex = folderLazyIndex;
        _thumbnails = thumbnails;
        _recycleBin = recycleBin;
        _dispatcherQueue = dispatcherQueue ?? new UiDispatcherAdapter(DispatcherQueue.GetForCurrentThread());
        _scheduler = new ThumbnailLoadScheduler(() => Items, () => _thumbnailSize, _dispatcherQueue.CreateTimer());
        JustifiedSelection = new GallerySelectionService(() => Items);
        _thumbnails.ThumbnailEvicted += OnThumbnailEvicted;
    }

    /// <summary>当前条目总数。</summary>
    public int ItemCount => Items.Count;

    /// <summary>页头标题：随导航目标（图库 / 视频 / 收藏夹）变化；按文件夹或分类过滤时显示其名称。</summary>
    public string PageTitle =>
        _directoryName
        ?? _categoryName
        ?? _favoriteGroupName
        ?? (_onlyFavorites ? "收藏夹" : _kindFilter == MediaKind.Video ? "视频" : "图库");

    /// <summary>当前生效的类型筛选，供页头图标与筛选菜单勾选取用。</summary>
    public MediaKind? KindFilter => _kindFilter;

    /// <summary>页头图标的字形码，与左侧导航同形；文件夹与分类过滤归入空心文件夹图形。</summary>
    /// <remarks>
    /// SymbolIcon 只暴露 Symbol、无法设置字号，与标题文字对齐须改用 FontIcon，
    /// 而 FontIcon 的 Glyph 是字符串。Symbol 枚举值即 Unicode 码点，直接强转即可。
    /// 空心文件夹用 \uED25：Segoe Fluent Icons 的 E8B7（Symbol.Folder）是实心 FolderFill，
    /// E8B7 在 MDL2 中又是另一图形（文件+书签），ED25 在两代字体下均为空心斜开盖文件夹。
    /// 收藏夹用 \uEB51（空心爱心，用户指定）；EB52 为实心爱心（Symbol.Favorite），E734 为线性星形。
    /// </remarks>
    public string PageIconGlyph => _directoryPath is not null || _categoryFilter.HasValue
        ? "\uED25"
        : _onlyFavorites ? "\uEB51"
        : ((char)(_kindFilter == MediaKind.Video ? Symbol.Video : Symbol.Pictures)).ToString();

    /// <summary>页头统计文本，反映当前筛选结果而非全库。</summary>
    /// <remarks>某一类为 0 时整项不显示，避免「123 张照片，0 个视频」这类无信息量的零值。</remarks>
    public string StatisticsText
    {
        get
        {
            if (PhotoTotal == 0 && VideoTotal == 0)
            {
                return "0 项";
            }

            if (VideoTotal == 0)
            {
                return $"{PhotoTotal} 张照片";
            }

            if (PhotoTotal == 0)
            {
                return $"{VideoTotal} 个视频";
            }

            return $"{PhotoTotal} 张照片，{VideoTotal} 个视频";
        }
    }

    /// <summary>当前目录过滤的完整路径；null 表示未限定目录（全库视图）。</summary>
    public string? DirectoryPath => _directoryPath;

    /// <summary>当前生效的筛选条件（不含分页），供列表查询与页头统计共用，避免两处条件漂移。</summary>
    private MediaQuery CurrentQuery => new()
    {
        Kind = _kindFilter,
        IsFavorite = _onlyFavorites ? true : null,
        CategoryId = _categoryFilter,
        FavoriteGroupId = _favoriteGroupId,
        OnlyUngrouped = _onlyUngrouped,
        DirectoryPath = _directoryPath,
        SortKey = _sortKey,
        SortDirection = _sortDirection,
        RandomSeed = _randomSeed,
        SearchText = string.IsNullOrWhiteSpace(_searchText) ? null : _searchText
    };

    /// <summary>应用媒体类型筛选并重新加载。</summary>
    /// <param name="kind">媒体类型；为 null 表示全部。</param>
    public Task ApplyKindFilterAsync(MediaKind? kind)
    {
        _kindFilter = kind;
        ResetFavoriteGroupFilter();
        NotifyFilterChanged();
        return _directoryPath is not null && !_onlyFavorites
            ? ExecuteLoadAsync(reset: true, relist: false)
            : ReloadAsync();
    }

    /// <summary>应用「仅收藏」筛选并重新加载。</summary>
    /// <param name="onlyFavorites">是否仅显示收藏条目。</param>
    public Task ApplyFavoritesOnlyAsync(bool onlyFavorites)
    {
        _onlyFavorites = onlyFavorites;
        ResetFavoriteGroupFilter();
        NotifyFilterChanged();
        return ReloadAsync();
    }

    /// <summary>一次性应用导航目标对应的类型与收藏筛选，避免两个维度分别触发两次查询；同时重置文件夹与分类过滤，供根视图使用。</summary>
    /// <param name="kind">媒体类型；为 null 表示全部。</param>
    /// <param name="onlyFavorites">是否仅显示收藏条目。</param>
    public Task ApplyNavigationFilterAsync(MediaKind? kind, bool onlyFavorites)
    {
        // 启动期左栏选中项与统一初始化入口可能同拍触发同一根筛选：状态已一致且已有加载发起
        //（非失败态）时跳过重复查询，避免前一次刚启动就被下一次作废并重复刷新 UI 加载态。
        var isSameRootFilter = _kindFilter == kind
            && _onlyFavorites == onlyFavorites
            && _categoryFilter is null
            && _directoryPath is null
            && _favoriteGroupId is null
            && !_onlyUngrouped
            && !IsLoadFailed
            && _loadSequence > 0;

        if (isSameRootFilter)
        {
            return Task.CompletedTask;
        }

        _kindFilter = kind;
        _onlyFavorites = onlyFavorites;
        _categoryFilter = null;
        _categoryName = null;
        _directoryPath = null;
        _directoryName = null;
        ResetFavoriteGroupFilter();
        NotifyFilterChanged();
        return ReloadAsync();
    }

    /// <summary>应用媒体文件夹过滤并重新加载：文件夹视图从磁盘实时列出当前目录直接文件，并按浏览窗口懒索引。</summary>
    /// <param name="path">文件夹完整路径。</param>
    /// <param name="displayName">文件夹显示名，用于页头标题。</param>
    public Task ApplyMediaFolderFilterAsync(string path, string displayName)
    {
        _kindFilter = null;
        _onlyFavorites = false;
        _categoryFilter = null;
        _categoryName = null;
        _directoryPath = path;
        _directoryName = displayName;
        ResetFavoriteGroupFilter();

        // 切换目录：丢弃上一个目录的内存清单与窗口索引缓存，进入时重新枚举当前目录。
        _folderFiles = [];
        _folderOrdered = [];
        _folderIndexed.Clear();
        _folderIndexedPaths.Clear();
        _folderLoadedCount = 0;

        NotifyFilterChanged();
        return ReloadAsync();
    }

    /// <summary>应用分类过滤并重新加载：显示已归入该分类的媒体。</summary>
    /// <param name="categoryId">分类主键。</param>
    /// <param name="categoryName">分类名称，用于页头标题。</param>
    public Task ApplyCategoryFilterAsync(long categoryId, string categoryName)
    {
        _kindFilter = null;
        _onlyFavorites = false;
        _categoryFilter = categoryId;
        _categoryName = categoryName;
        _directoryPath = null;
        _directoryName = null;
        ResetFavoriteGroupFilter();
        NotifyFilterChanged();
        return ReloadAsync();
    }

    /// <summary>应用收藏分组过滤并重新加载：显示已归入该分组的收藏条目。</summary>
    /// <param name="groupId">分组主键。</param>
    /// <param name="groupName">分组名称，用于页头标题。</param>
    public Task ApplyFavoriteGroupFilterAsync(long groupId, string groupName) =>
        ApplyFavoriteGroupCoreAsync(groupId, ungrouped: false, groupName);

    /// <summary>应用「未分组」过滤并重新加载：显示已收藏但未归入任何分组的条目。</summary>
    /// <param name="groupName">展示名称，用于页头标题。</param>
    public Task ApplyUngroupedFavoritesFilterAsync(string groupName) =>
        ApplyFavoriteGroupCoreAsync(groupId: null, ungrouped: true, groupName);

    /// <summary>分组维度的统一入口：分组是「收藏之下的再分类」，故一律置上「仅收藏」。</summary>
    /// <param name="groupId">分组主键；为 null 时须配合 ungrouped 使用。</param>
    /// <param name="ungrouped">是否只取未分组的收藏条目。</param>
    /// <param name="groupName">页头标题。</param>
    private Task ApplyFavoriteGroupCoreAsync(long? groupId, bool ungrouped, string groupName)
    {
        _kindFilter = null;
        _onlyFavorites = true;
        _categoryFilter = null;
        _categoryName = null;
        _directoryPath = null;
        _directoryName = null;
        _favoriteGroupId = groupId;
        _onlyUngrouped = ungrouped;
        _favoriteGroupName = groupName;
        NotifyFilterChanged();
        return ReloadAsync();
    }

    /// <summary>清空收藏分组维度；除分组入口外的全部筛选切换都必须调用，
    /// 否则分组条件会与分类 / 文件夹等维度叠加，表现为「在某个分类里只看到某个分组的条目」。</summary>
    private void ResetFavoriteGroupFilter()
    {
        _favoriteGroupId = null;
        _onlyUngrouped = false;
        _favoriteGroupName = null;
    }

    /// <summary>页头标题与图标随过滤维度变化，须一并通知刷新。</summary>
    private void NotifyFilterChanged()
    {
        OnPropertyChanged(nameof(PageTitle));
        OnPropertyChanged(nameof(PageIconGlyph));
    }

    /// <summary>应用排序方式并重新加载。</summary>
    /// <param name="sortKey">排序依据。</param>
    /// <param name="sortDirection">排序方向；sortKey 为 Random 时被忽略。</param>
    public Task ApplySortOrderAsync(MediaSortKey sortKey, SortDirection sortDirection)
    {
        _sortKey = sortKey;
        _sortDirection = sortDirection;

        // 每次切到随机都换一个种子，用户得以反复重排；同一次随机浏览中种子不变，
        // 否则增量分页会拿到与已加载页重复或错位的条目。
        _randomSeed = sortKey == MediaSortKey.Random ? Random.Shared.Next(1, 1000000) : 0;

        return _directoryPath is not null && !_onlyFavorites
            ? ExecuteLoadAsync(reset: true, relist: false)
            : ReloadAsync();
    }

    /// <summary>应用搜索关键词并重新加载。</summary>
    /// <param name="searchText">关键词。</param>
    public Task ApplySearchAsync(string searchText)
    {
        _searchText = searchText ?? string.Empty;
        return _directoryPath is not null && !_onlyFavorites
            ? ExecuteLoadAsync(reset: true, relist: false)
            : ReloadAsync();
    }

    /// <summary>切换收藏状态。</summary>
    /// <param name="item">目标条目。</param>
    [RelayCommand]
    public async Task ToggleFavoriteAsync(MediaItemViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        var target = !item.Item.IsFavorite;
        var hash = await EnsureContentHashAsync(item);

        if (string.IsNullOrWhiteSpace(hash))
        {
            return;
        }

        // 收藏身份为内容指纹：收藏写入独立收藏表，取消收藏同时解除全部分组归属。
        if (!target)
        {
            await _favoriteGroups.ClearMembershipAsync([hash]);
        }

        await _favorites.SetFavoriteAsync([hash], target);
        _thumbnails.NotifyFavoritesChanged();

        await _dispatcherQueue.EnqueueAsync(() =>
        {
            var index = Items.IndexOf(item);

            if (index < 0)
            {
                return;
            }

            // 收藏夹视图下取消收藏：条目已不符合「收藏夹内容」的列表语义，原地移除而非保留显示。
            // 必须与删除链路一致地同步缩略图调度、选中态与派生统计，否则空状态不显示、
            // 页头数字陈旧，且已离开集合的条目仍占着解码槽位。
            if (_onlyFavorites && !target)
            {
                item.CancelPendingLoad();
                Items.RemoveAt(index);
                _scheduler.Remove(item);
                JustifiedSelection.Remove(item);

                // 收藏视图按偏移分页：取消收藏会同时删除收藏行，已加载计数须同步减一，
                // 否则下一页从旧偏移继续取会跳过一条。
                _loadedCount = Math.Max(0, _loadedCount - 1);
                OnPropertyChanged(nameof(ItemCount));
                _ = RefreshStatisticsAsync(_loadSequence);
                return;
            }

            // 原位更新而非替换条目：保留已解码缩略图与显示容器，避免条目闪回骨架屏，
            // 也让条目上正在播放的收藏动画不被元素重建打断。
            item.SetFavorite(target);
        });
    }

    /// <summary>把选中条目加入或移出指定收藏分组；加入隐含置收藏。
    /// 不整页重载：选择模式下用户会连续勾多个分组，重载会清空选择并打断操作。</summary>
    /// <param name="items">选中条目。</param>
    /// <param name="groupId">分组主键。</param>
    /// <param name="isMember">true 为加入，false 为移出。</param>
    public async Task ApplySelectionGroupAsync(
        IReadOnlyList<MediaItemViewModel> items,
        long groupId,
        bool isMember)
    {
        if (items.Count == 0)
        {
            return;
        }

        var hashes = await EnsureContentHashesAsync(items);

        if (hashes.Count == 0)
        {
            return;
        }

        await _favoriteGroups.SetMembershipAsync(groupId, hashes, isMember);

        // 移出分组不动收藏状态，条目显示无需回写；加入分组隐含置收藏，需刷新豁免快照。
        if (isMember)
        {
            _thumbnails.NotifyFavoritesChanged();
            await MarkSelectionFavoritedAsync(items);
        }
    }

    /// <summary>把选中条目标记为「仅收藏、不分组」：清除全部分组归属并置收藏。</summary>
    /// <param name="items">选中条目。</param>
    public async Task ApplySelectionUngroupedAsync(IReadOnlyList<MediaItemViewModel> items)
    {
        if (items.Count == 0)
        {
            return;
        }

        var hashes = await EnsureContentHashesAsync(items);

        if (hashes.Count == 0)
        {
            return;
        }

        await _favoriteGroups.ClearMembershipAsync(hashes);
        await _favorites.SetFavoriteAsync(hashes, true);
        _thumbnails.NotifyFavoritesChanged();
        await MarkSelectionFavoritedAsync(items);
    }

    /// <summary>批量确保条目具备全量内容指纹，返回去重后的指纹集合；无法读取的文件直接跳过。</summary>
    private async Task<List<string>> EnsureContentHashesAsync(IReadOnlyList<MediaItemViewModel> items)
    {
        var hashes = new List<string>(items.Count);

        foreach (var item in items)
        {
            var hash = await EnsureContentHashAsync(item);

            if (!string.IsNullOrWhiteSpace(hash))
            {
                hashes.Add(hash);
            }
        }

        return hashes.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>确保条目具备全量内容指纹：索引阶段未收藏的普通文件此处按需计算并写回索引与条目。</summary>
    /// <param name="item">目标条目。</param>
    /// <returns>全量内容指纹；文件不可读或计算失败时为 null。</returns>
    private async Task<string?> EnsureContentHashAsync(MediaItemViewModel item)
    {
        if (!string.IsNullOrWhiteSpace(item.ContentHash))
        {
            return item.ContentHash;
        }

        var path = item.Item.Path;
        var (contentHash, quickHash) = await Task.Run(() =>
        {
            var full = MediaContentHasher.TryComputeHash(path);
            var quick = string.IsNullOrWhiteSpace(full) ? null : MediaContentHasher.TryComputeQuickHash(path);
            return (full, quick);
        });

        if (string.IsNullOrWhiteSpace(contentHash))
        {
            return null;
        }

        await _mediaItems.UpsertBatchAsync([item.Item with { ContentHash = contentHash, QuickHash = quickHash }]);
        await _dispatcherQueue.EnqueueAsync(() => item.SetHashes(contentHash, quickHash));
        return contentHash;
    }

    /// <summary>把选中条目的收藏态回写到界面；仓储内部 ConfigureAwait(false)，写 UI 须切回 UI 线程。</summary>
    /// <param name="items">选中条目。</param>
    private async Task MarkSelectionFavoritedAsync(IReadOnlyList<MediaItemViewModel> items) =>
        await _dispatcherQueue.EnqueueAsync(() =>
        {
            foreach (var item in items)
            {
                item.SetFavorite(true);
            }
        });

    /// <summary>重命名磁盘文件并同步更新索引中的路径信息。</summary>
    /// <param name="item">待重命名条目。</param>
    /// <param name="newName">不含路径的新文件名。</param>
    /// <returns>错误信息；成功时为 null。</returns>
    public async Task<string?> RenameAsync(MediaItemViewModel item, string newName)
    {
        var oldPath = item.Item.Path;
        var directory = Path.GetDirectoryName(oldPath) ?? string.Empty;

        // 只接受单个合法文件名：Windows 下 Path.Combine 遇到 @"..\x.jpg" 会解析到上级目录，
        // 遇到绝对路径会直接丢弃 directory，导致照片被移出库区且索引路径失配。
        if (string.IsNullOrWhiteSpace(newName)
            || newName is "." or ".."
            || newName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
            || newName.Contains(Path.DirectorySeparatorChar, StringComparison.Ordinal)
            || newName.Contains(Path.AltDirectorySeparatorChar, StringComparison.Ordinal)
            || !string.Equals(Path.GetFileName(newName), newName, StringComparison.Ordinal))
        {
            return "文件名不合法：不能包含路径分隔符或非法字符。";
        }

        var newPath = Path.Combine(directory, newName);

        if (File.Exists(newPath))
        {
            return $"目标已存在同名文件：{newPath}";
        }

        try
        {
            File.Move(oldPath, newPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
        {
            return ex.Message;
        }

        var source = item.Item;
        var updated = source with
        {
            Path = newPath,
            FileName = newName,
            Directory = directory,
        };

        await _mediaItems.UpsertBatchAsync(new[] { updated });

        if (SelectedItem == item)
        {
            SelectedItem = null;
        }

        await ReloadAsync();
        return null;
    }

    private bool CanLoadMore() => HasMore && !IsLoading;

    /// <summary>重新加载第一页数据。</summary>
    [RelayCommand]
    public async Task ReloadAsync()
    {
        await ExecuteLoadAsync(reset: true);
    }

    /// <summary>加载下一页数据。</summary>
    [RelayCommand(CanExecute = nameof(CanLoadMore))]
    public async Task LoadMoreAsync()
    {
        // 滚动过程中的连续触发由守卫吸收：加载中不重复发起，否则旧的加载代数会被新请求作废。
        if (IsLoading || !HasMore)
        {
            return;
        }

        await ExecuteLoadAsync(reset: false);
    }

    /// <summary>加载请求代数：新请求立即使旧请求过期，旧任务不得再写 UI 或收尾加载状态。</summary>
    private int _loadSequence;

    /// <summary>与代数配套的取消源：切走后立即终止旧请求的尺寸预取，停止继续灌文件 IO。</summary>
    private CancellationTokenSource? _loadCts;

    private async Task ExecuteLoadAsync(bool reset, bool relist = true)
    {

        // 不以 IsLoading 提前返回：快速切换文件夹时旧加载往往仍在途（尺寸预取与缩略图解码耗时），
        // 吞掉新请求会表现为「点了没反应」的卡顿。改为最新请求胜出——旧任务在各阶段检查代数后放弃。
        var sequence = ++_loadSequence;

        // 立即终止旧请求的预取：旧全量文件 IO 若继续跑会与新请求线性叠加，多次快速切换后
        // IO 竞争拖垮预取与解码。只取消不释放，理由同 MediaItemViewModel 的 CTS 约定。
        _loadCts?.Cancel();
        _loadCts = new CancellationTokenSource();
        var prefetchToken = _loadCts.Token;

        // 任何新的加载都使旧窗口索引任务过期：新加载可能切换目录、筛选或重排清单。
        _folderIndexCts?.Cancel();
        _folderIndexCts = null;
        _folderIndexGeneration++;

        IsLoading = true;
        LoadMoreCommand.NotifyCanExecuteChanged();
        StatusText = "正在加载…";

        // 切换视图时立即点亮点击反馈之外的内容区 loading 覆盖层：此时仍在点击处理器同步段，
        // 通知先于后续任何重活到达界面；缩略图全部就绪才撤层会造成长时间转圈，
        // 故撤层时机定在宽高比写回（布局定型）之后，见下方 reset 分支。
        if (reset)
        {
            IsQuerying = true;
            IsLoadFailed = false;

            // 切换视图即彻底释放当前列表（用户方案）：位图被 ViewModel、条目模板与
            // 内存缓存三处引用，仅替换集合引用会让数百 MB 位图滞留为垃圾，等下一次
            // 分配风暴触发 GC 时以长暂停形式爆发（实测点「随机」即未响应）。
            // 此处同步解绑三处引用；触发底翻页后（规模超阈值）再主动压缩内存——
            // 切换是一次性的用户动作，数百毫秒的确定性停顿远好于随后的 GC 风暴。
            // 注意用 Release 而非 Invalidate：磁盘成品仍有效，删磁盘会让每次切换
            // 清空上一目录缓存，下一轮全部重新解码（实测即切即卡 + 未响应的元凶）。
            var staleCount = _items.Count;

            foreach (var stale in _items)
            {
                stale.CancelPendingLoad();
                _thumbnails.Release(stale.Item.Path);
                stale.Thumbnail = null;
            }

            if (staleCount > 0)
            {
                ReplaceItemsCore(Array.Empty<MediaItemViewModel>());
            }

            if (staleCount > AggressiveGcItemThreshold)
            {
                // 后台线程收集：blocking+compacting 在 GB 级堆上会令 UI 完全暂停数秒
                // （实测即未响应），移到后台后 UI 仅在标记阶段短暂参与。
                // 延迟错峰：切换后的前两秒是首屏容器生成与解码高峰，GC 标记与之
                // 竞争会拖慢切换感知，先让首屏渲染完成再压缩。
                _ = Task.Run(async () =>
                {
                    await Task.Delay(TimeSpan.FromSeconds(2));

                    // 仅在内存压力真实存在时才压缩：blocking:true 的 gen2 收集是 STW，
                    // 会冻结全部托管线程（含 UI 线程），「移到后台线程」并不规避停顿；
                    // 常规切换经上方的逐条 Release 已回收位图大头，多数情况无须付这笔停顿。
                    if (GC.GetTotalMemory(forceFullCollection: false) < MemoryCompactionThresholdBytes)
                    {
                        return;
                    }

                    GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: false);
                    GC.WaitForPendingFinalizers();
                    GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: false);
                });
            }

            // 随机浏览在此洗牌：每次切换视图都生成新的随机起点，翻页时游标随后推进。
            if (_sortKey == MediaSortKey.Random)
            {
                _randomCursor = Random.Shared.NextInt64(0, RandomRankModulus);
            }

            // SQLite 的 Async 方法多为同步完成的包装：直接继续时 await 不会让出 UI 线程，
            // 替换块会先于首帧渲染入队执行。
            // 覆盖层通知在点击处理器同步段发出，本身早于任何重活到达界面，无需额外等待。
        }

        try
        {
            // 文件夹视图：以当前目录磁盘清单为数据源，按浏览窗口懒索引，不再依赖全量索引库。
            if (_directoryPath is not null && !_onlyFavorites)
            {
                await ExecuteFolderLoadAsync(reset, relist, sequence, prefetchToken);
                return;
            }

            // 非随机排序走键集分页：以已加载末条为界继续取，替代 OFFSET 深翻——
            // 后者在数十万条时每页都要全表 CASE 排序并丢弃前 N 行，翻得越深越慢；
            // 随机排序已由 random_rank 索引游标承担同样的职责。
            // 删除收缩集合后游标自动落在当前末条上，天然避免 OFFSET 的错位重复。
            var keyset = _sortKey != MediaSortKey.Random && !_onlyFavorites && !reset && _items.Count > 0
                ? BuildKeysetCursor(_items[^1].Item)
                : null;

            // Skip 用与集合数量解耦的游标：删除操作会原地收缩 Items，若以 Items.Count 为偏移，
            // 下一页会与数据库错位、把已展示的条目重复拉取一遍。
            var query = CurrentQuery with
            {
                Skip = reset ? 0 : _loadedCount,
                Take = PageSize,
                RandomCursor = _sortKey == MediaSortKey.Random ? _randomCursor : null,
                Keyset = keyset
            };

            // 收藏视图从独立收藏表取数（含关联不到索引行的缺失条目），其余视图沿用索引查询。
            // 仓储内部使用 ConfigureAwait(false)，await 之后当前线程已是线程池线程；
            // ObservableCollection 与 BitmapImage 只能在 UI 线程操作，故条目创建放在此处、
            // 集合写入与位图加载切回 UI 线程。
            List<MediaItemViewModel> pageVms = [];
            var pageCount = 0;
            List<(MediaItem Item, bool IsMissing)> sourceItems;

            if (_onlyFavorites)
            {
                var entries = await _favorites.QueryAsync(new FavoriteQuery
                {
                    Kind = _kindFilter,
                    FavoriteGroupId = _favoriteGroupId,
                    OnlyUngrouped = _onlyUngrouped,
                    SearchText = string.IsNullOrWhiteSpace(_searchText) ? null : _searchText,
                    SortKey = _sortKey,
                    SortDirection = _sortDirection,
                    RandomSeed = _randomSeed,
                    Skip = reset ? 0 : _loadedCount,
                    Take = PageSize
                });

                pageCount = entries.Count;
                sourceItems = [.. entries.Select(entry => (entry.Item, entry.IsMissing))];
            }
            else
            {
                var page = await _mediaItems.QueryAsync(query);
                pageCount = page.Count;
                sourceItems = [.. page.Select(item => (item, false))];
            }

            // 缺失宽高不在首屏呈现前阻塞：先按库内已有尺寸构造并呈现列表/骨架屏，
            // 再由后台补探测（只读文件头，已有宽高/内存缓存命中跳过），结果分批回填当前页比例。
            // 收藏内容固定不索引；只探测本地文件仍在且宽高确实缺失的条目，缺失收藏不探测。
            List<MediaItem> probeSource = [
                .. sourceItems.Where(entry => !entry.IsMissing).Select(entry => entry.Item)
            ];

            foreach (var (sourceItem, isMissing) in sourceItems)
            {
                pageVms.Add(new MediaItemViewModel(sourceItem, _thumbnails.LoadThumbnailAsyncCore, isMissing));
            }

            List<MediaItemViewModel> pending = [];

            // 本页新建的条目：作为缩略图解码的提交来源。
            var added = new List<MediaItemViewModel>(pageCount);

            // 期间又来了新请求：本次结果作废，不触碰集合与加载状态。
            if (sequence != _loadSequence)
            {
                return;
            }

            // 集合替换是单次最大的 UI 块工作（数百容器同步生成），必须保持 Normal 优先级：
            // 列表/骨架屏尽量早呈现，后续尺寸预取与缩略图提交都排在其后执行；若降为 Low，
            // 替换会迟迟得不到执行，表现为切换后长时间空白无反馈。
            await _dispatcherQueue.EnqueueAsync(() =>
            {
                // 入队与执行之间可能已有更新请求：过期请求放弃整块 UI 重建。快速连续切换时
                // 若不做此检查，每次都要付一次「200 容器销毁 + 创建 + 全量重排」（实测
                // UI 线程 2~5 秒/次），十次切换即表现为未响应；只保留最新一次的重建。
                if (sequence != _loadSequence)
                {
                    return;
                }

                if (reset)
                {
                    foreach (var stale in _items)
                    {
                        stale.CancelPendingLoad();
                    }

                    _scheduler.Reset();

                    // 集合原地 Clear + Add：让 ItemsRepeater 走 CollectionChanged 路径，由框架
                    // 正确处理「先 Reset 清空旧元素、再 Add realize 新元素」，避免 ItemsSource
                    // 替换引发的 ItemsRepeater 复用残留（首格串内容 / 缩略图复用）。
                    foreach (var vm in pageVms)
                    {
                        added.Add(vm);
                    }

                    ReplaceItemsCore(added);
                    _loadedCount = 0;
                }
                else
                {
                    foreach (var vm in pageVms)
                    {
                        _items.Add(vm);
                        added.Add(vm);
                    }

                    // 位图内存交由内存缓存的字节限额 LRU 统一管理（容量淘汰经事件回置条目），
                    // 不按索引做头部瘦身——解码量已由调度器收敛到视口，无「释放→重解」自激。
                }

                _loadedCount += pageVms.Count;
                HasMore = pageVms.Count == PageSize;

                // 随机游标推进到本页末条之后：翻页自下一条继续，不重复不遗漏。
                // 扫到尾部（count < PageSize）时 HasMore 归假，用户再点「随机」即重新洗牌。
                // 收藏视图以偏移分页并保持内容指纹的稳定顺序，不参与随机游标推进。
                if (!_onlyFavorites
                    && _sortKey == MediaSortKey.Random
                    && pageVms.Count > 0
                    && pageVms[^1].Item.RandomRank is { } lastRank)
                {
                    _randomCursor = lastRank + 1;
                }

                StatusText = $"共 {_items.Count} 项";
                OnPropertyChanged(nameof(ItemCount));

                if (reset)
                {
                    // 删除 spinner：集合替换完成即撤除加载态，直接呈现条目与骨架屏；
                    // 尺寸探测与缩略图解码转后台渐进完成，不再等缩略图批才露出列表。
                    IsQuerying = false;
                    IsLoadFailed = false;
                }

                // 只提交本页新增条目：全量扫描会把头部瘦身置空的历史条目重新提交解码，
                // 与瘦身叠加成「越翻页提交越多」的自激放大（实测第 5 页单次 906 条）。
                // 被瘦身条目的重解改由页面按视口窗口经 RestoreEvictedInWindowAsync 驱动。
                pending = added;
            });

            if (sequence != _loadSequence)
            {
                return;
            }

            if (reset)
            {
                // 统计不阻塞主加载链：COUNT 在后台并行推进，回写前校验代数，
                // 过期结果直接丢弃。页头数字允许比列表晚到位。
                _ = RefreshStatisticsAsync(sequence);
            }

            // 首屏展示不等待缩略图解码：列表/骨架屏已通过上方撤除加载态呈现，缩略图在后台渐进加载。
            _ = RunBackgroundAsync(LoadThumbnailsForVisibleItemsAsync(pending, _loadSequence));

            // 缺失宽高在列表呈现后补探测：结果只回填仍在当前页的条目并写回索引，不阻塞加载。
            if (probeSource.Count > 0)
            {
                _ = RunBackgroundAsync(BackfillProbedDimensionsAsync(probeSource, sequence, prefetchToken));
            }

        }
        catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException)
        {
            if (sequence == _loadSequence)
            {
                await _dispatcherQueue.EnqueueAsync(() =>
                {
                    StatusText = "加载失败，请重试";
                    IsLoadFailed = true;
                    IsQuerying = false;
                });
            }
        }
        finally
        {
            // 只有仍是最新的请求才能收尾，避免旧请求提前关闭新请求的加载状态。
            if (sequence == _loadSequence)
            {
                // await EnqueueAsync 的延续会落回线程池线程，IsLoading 触发的 PropertyChanged
                // 必须回到 UI 线程，故这里也要经过调度。
                await _dispatcherQueue.EnqueueAsync(() =>
                {
                    IsLoading = false;
                    LoadMoreCommand.NotifyCanExecuteChanged();

                    // 兜底清除加载态：异常/取消路径若漏掉显式清除，会让空状态与回顶逻辑
                    // 错误地一直认为处于查询中；正常路径已在列表替换后立即清除，此处幂等。
                    if (IsQuerying)
                    {
                        IsQuerying = false;
                    }
                });
            }
        }
    }

    /// <summary>文件夹懒索引视图的单次加载（首屏/重排/重载/翻页）：先按正确比例显示清单页骨架屏，再推进窗口索引。</summary>
    /// <param name="reset">是否重置并加载第一页；false 表示追加下一页。</param>
    /// <param name="relist">重置时是否重新枚举磁盘目录（排序/搜索/筛选仅重排内存清单）。</param>
    /// <param name="sequence">本次加载代数。</param>
    /// <param name="token">取消令牌。</param>
    private async Task ExecuteFolderLoadAsync(bool reset, bool relist, int sequence, CancellationToken token)
    {
        var directory = _directoryPath!;
        List<MediaItem>? loadedFiles = null;
        List<MediaItem>? ordered = null;
        var preIndexed = new Dictionary<string, MediaItem>(StringComparer.OrdinalIgnoreCase);
        List<MediaItem>? pageFiles = null;
        var pageIndexed = new Dictionary<string, MediaItem>(StringComparer.OrdinalIgnoreCase);
        IReadOnlyDictionary<string, (int Width, int Height)>? pageDimensions = null;
        List<MediaItem>? headFiles = null;
        IReadOnlyDictionary<string, (int Width, int Height)>? headDimensions = null;
        var headCount = 0;
        var hasUnknownHeadDimensions = false;
        var expectedStart = 0;

        if (reset)
        {
            if (relist || _folderFiles.Count == 0)
            {
                loadedFiles = [.. await _folderLazyIndex.ListDirectoryAsync(directory, token)];
                if (sequence != _loadSequence)
                {
                    return;
                }

                ordered = FolderFileOrder.Apply(
                    loadedFiles, _kindFilter, _searchText, _sortKey, _sortDirection, _randomSeed);
            }
            else
            {
                ordered = FolderFileOrder.Apply(
                    _folderFiles, _kindFilter, _searchText, _sortKey, _sortDirection, _randomSeed);
            }

            // 首页显示前预筛已入库条目：已索引且文件未变化的直接复用真实条目（主键/指纹/宽高）。
            preIndexed = await PrefetchIndexedEntriesAsync(
                ordered.GetRange(0, Math.Min(PageSize, ordered.Count)), token);
            if (sequence != _loadSequence)
            {
                return;
            }

            // 首页先提交宽高已知的已索引条目：冷缓存下不再为缺尺寸的少数条目挡住整个内容区。
            headCount = Math.Min(PageSize, ordered.Count);
            headFiles = ordered.GetRange(0, headCount);
            var headProbeSource = headFiles
                .Select(file => preIndexed.TryGetValue(file.Path, out var indexed) ? indexed : file)
                .ToList();
            var knownFiles = new List<MediaItem>(headCount);

            for (var i = 0; i < headCount; i++)
            {
                if (headProbeSource[i].Width is > 0 && headProbeSource[i].Height is > 0)
                {
                    knownFiles.Add(headFiles[i]);
                }
            }

            hasUnknownHeadDimensions = knownFiles.Count < headCount;
            List<MediaItemViewModel> knownPending = [];

            await _dispatcherQueue.EnqueueAsync(() =>
            {
                if (sequence != _loadSequence)
                {
                    return;
                }

                if (loadedFiles is not null)
                {
                    _folderFiles = loadedFiles;
                    _folderIndexed.Clear();
                    _folderIndexedPaths.Clear();
                }

                _folderOrdered = ordered!;
                _folderLoadedCount = headCount;

                foreach (var (path, item) in preIndexed)
                {
                    _folderIndexed[path] = item;
                    _folderIndexedPaths.Add(path);
                }

                knownPending = ReplaceFolderPageCore(knownFiles);
                HasMore = _folderLoadedCount < _folderOrdered.Count;
                OnPropertyChanged(nameof(ItemCount));
                RefreshFolderStatisticsCore();
                StatusText = $"共 {_folderOrdered.Count} 项";

                // 首批为空时保持查询态：否则 ShowEmptyState 会在补探测期间闪出「没有照片或视频」。
                if (knownFiles.Count > 0)
                {
                    IsQuerying = false;
                    IsLoadFailed = false;
                }

                StartFolderWindowIndex(sequence);
            });

            if (sequence != _loadSequence)
            {
                return;
            }

            if (knownPending.Count > 0)
            {
                _ = RunBackgroundAsync(LoadThumbnailsForVisibleItemsAsync(knownPending, sequence));
            }

            if (!hasUnknownHeadDimensions)
            {
                return;
            }

            // 尺寸探测在首屏可见后继续：结果按原顺序补齐整页，并只回写已索引条目的宽高。
            headDimensions = await ProbeMissingDimensionsAsync(headProbeSource, token);
            if (sequence != _loadSequence)
            {
                return;
            }

            await PersistProbedDimensionsAsync(headProbeSource, headDimensions, token);
            if (sequence != _loadSequence)
            {
                return;
            }
        }
        else
        {
            expectedStart = _folderLoadedCount;

            if (expectedStart >= _folderOrdered.Count)
            {
                await _dispatcherQueue.EnqueueAsync(() =>
                {
                    if (sequence == _loadSequence)
                    {
                        HasMore = false;
                        LoadMoreCommand.NotifyCanExecuteChanged();
                    }
                });
                return;
            }

            var take = Math.Min(PageSize, _folderOrdered.Count - expectedStart);
            pageFiles = _folderOrdered.GetRange(expectedStart, take);
            pageIndexed = await PrefetchIndexedEntriesAsync(pageFiles, token);
            if (sequence != _loadSequence)
            {
                return;
            }

            // 追加前同样先补齐本页缺失尺寸，翻页追加的骨架也按正确等高比例呈现。
            var pageProbeSource = pageFiles
                .Select(file => pageIndexed.TryGetValue(file.Path, out var indexed) ? indexed : file)
                .ToList();
            pageDimensions = await ProbeMissingDimensionsAsync(pageProbeSource, token);
            if (sequence != _loadSequence)
            {
                return;
            }
        }

        List<MediaItemViewModel> pending = [];

        await _dispatcherQueue.EnqueueAsync(() =>
        {
            if (sequence != _loadSequence)
            {
                return;
            }

            if (reset)
            {
                ApplyDimensions(_folderOrdered, _folderIndexed, 0, headCount, headDimensions!);
                var existingByPath = Items.ToDictionary(
                    item => item.Item.Path, item => item, StringComparer.OrdinalIgnoreCase);

                // 必须从已补齐尺寸的权威清单取切片：headFiles 是探测前的副本，ApplyDimensions
                // 只替换 ordered 中的 record 实例，副本仍指向无宽高的旧对象；用它建 VM 会让
                // 未索引条目拿到 1:1 兜底比例，等高视图整行退化成方图。
                var fullPage = BuildFolderVms(_folderOrdered.GetRange(0, headCount), existingByPath);
                pending = [.. fullPage.Where(item => !existingByPath.ContainsKey(item.Item.Path))];
                ReplaceItemsCore(fullPage);
                IsQuerying = false;
                IsLoadFailed = false;
            }
            else
            {
                if (!CanAppendFolderPage(expectedStart, pageFiles!, sequence))
                {
                    // 探测期间列表发生变化（删除/重排）：放弃本次追加，等用户再次滚动触发。
                    return;
                }

                foreach (var (path, item) in pageIndexed)
                {
                    _folderIndexed[path] = item;
                    _folderIndexedPaths.Add(path);
                }

                ApplyDimensions(_folderOrdered, _folderIndexed, expectedStart, pageFiles!.Count, pageDimensions!);
                pending = AppendFolderPageCore();
            }

            HasMore = _folderLoadedCount < _folderOrdered.Count;
            OnPropertyChanged(nameof(ItemCount));
            LoadMoreCommand.NotifyCanExecuteChanged();
            RefreshFolderStatisticsCore();
            StatusText = $"共 {_folderOrdered.Count} 项";

            if (!reset)
            {
                // 首屏在已知尺寸提交时已启动；翻页仍在本页补齐后启动索引。
                StartFolderWindowIndex(sequence);
            }
        });

        if (sequence != _loadSequence)
        {
            return;
        }

        _ = RunBackgroundAsync(LoadThumbnailsForVisibleItemsAsync(pending, _loadSequence));
    }

    /// <summary>校验翻页追加前的清单状态未变（探测尺寸期间可能发生删除或重排）。</summary>
    private bool CanAppendFolderPage(int expectedStart, List<MediaItem> expectedFiles, int sequence) =>
        sequence == _loadSequence
        && _folderLoadedCount == expectedStart
        && _folderOrdered.Count >= expectedStart + expectedFiles.Count
        && string.Equals(_folderOrdered[expectedStart].Path, expectedFiles[0].Path, StringComparison.OrdinalIgnoreCase);

    /// <summary>把探测到的尺寸应用到清单切片与已索引条目缓存（已有宽高的条目保持原值）。</summary>
    private static void ApplyDimensions(
        List<MediaItem> ordered,
        Dictionary<string, MediaItem> indexedCache,
        int start,
        int count,
        IReadOnlyDictionary<string, (int Width, int Height)> dimensions)
    {
        if (dimensions.Count == 0)
        {
            return;
        }

        for (var i = 0; i < count; i++)
        {
            var file = ordered[start + i];

            if (!dimensions.TryGetValue(file.Path, out var size))
            {
                continue;
            }

            if (file.Width is null && file.Height is null)
            {
                file = file with { Width = size.Width, Height = size.Height };
                ordered[start + i] = file;
            }

            if (indexedCache.TryGetValue(file.Path, out var indexed)
                && (indexed.Width is null || indexed.Height is null))
            {
                indexedCache[file.Path] = indexed with
                {
                    Width = indexed.Width ?? size.Width,
                    Height = indexed.Height ?? size.Height
                };
            }
        }
    }

    /// <summary>把首屏补探测到的宽高只回写已有索引行，不触碰其他列，也不触发二次索引。</summary>
    /// <remarks>预筛只认带 quick_hash 的条目；库里已有但指纹未回填的行仍需按路径取其主键来写尺寸。</remarks>
    private async Task PersistProbedDimensionsAsync(
        IReadOnlyList<MediaItem> sources,
        IReadOnlyDictionary<string, (int Width, int Height)> dimensions,
        CancellationToken cancellationToken)
    {
        if (dimensions.Count == 0)
        {
            return;
        }

        var sourceByPath = new Dictionary<string, MediaItem>(StringComparer.OrdinalIgnoreCase);

        foreach (var source in sources)
        {
            if (dimensions.ContainsKey(source.Path))
            {
                sourceByPath[source.Path] = source;
            }
        }

        var unresolvedPaths = dimensions.Keys
            .Where(path => !sourceByPath.TryGetValue(path, out var source) || source.Id <= 0)
            .ToList();
        var storedByPath = new Dictionary<string, MediaItem>(StringComparer.OrdinalIgnoreCase);

        if (unresolvedPaths.Count > 0)
        {
            var storedItems = await _mediaItems
                .GetByPathsAsync(unresolvedPaths, cancellationToken)
                .ConfigureAwait(false);

            foreach (var stored in storedItems)
            {
                storedByPath[stored.Path] = stored;
            }
        }

        var updates = new List<MediaMetadataUpdate>(dimensions.Count);
        var dimensionOnly = new List<(long Id, int Width, int Height)>(dimensions.Count);

        foreach (var (path, size) in dimensions)
        {
            if (!sourceByPath.TryGetValue(path, out var source))
            {
                continue;
            }

            var stored = storedByPath.TryGetValue(path, out var existing) ? existing : null;

            if (stored is not null
                && (stored.FileSize != source.FileSize || stored.ModifiedUtc != source.ModifiedUtc))
            {
                continue;
            }

            var id = source.Id > 0 ? source.Id : stored?.Id ?? 0;

            if (id <= 0 || source.Width is > 0 || source.Height is > 0
                || stored?.Width is > 0 || stored?.Height is > 0)
            {
                continue;
            }

            var stateSource = stored ?? source;

            // 视频缺时长时不能走元数据批量回写：它会把 metadata_state 置为 Completed，
            // 挡住后台时长回填。但宽高属于独立管线，必须落库，否则下次冷启动又从 1:1 起步。
            if (stateSource.Kind == MediaKind.Video && stateSource.DurationMs is null)
            {
                dimensionOnly.Add((id, size.Width, size.Height));
                continue;
            }

            updates.Add(new MediaMetadataUpdate(
                id,
                new MediaMetadataProbeResult(size.Width, size.Height, stateSource.DurationMs),
                DateTimeOffset.UtcNow));
        }

        if (updates.Count == 0 && dimensionOnly.Count == 0)
        {
            return;
        }

        try
        {
            if (updates.Count > 0)
            {
                await _mediaItems.UpdateMetadataBatchAsync(updates, cancellationToken).ConfigureAwait(false);
            }

            if (dimensionOnly.Count > 0)
            {
                await _mediaItems.UpdateDimensionsOnlyAsync(dimensionOnly, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // 尺寸落库失败只影响下一次冷启动命中，当前首屏已经可见，不打断加载。
        }
    }

    /// <summary>查询指定切片中已入库且文件未变化的条目，供首屏/翻页直接复用并跳过二次索引。</summary>
    private async Task<Dictionary<string, MediaItem>> PrefetchIndexedEntriesAsync(
        List<MediaItem> files,
        CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, MediaItem>(StringComparer.OrdinalIgnoreCase);

        if (files.Count == 0)
        {
            return result;
        }

        var existingItems = await _mediaItems
            .GetByPathsAsync([.. files.Select(file => file.Path)], cancellationToken)
            .ConfigureAwait(false);
        var existingByPath = new Dictionary<string, MediaItem>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in existingItems)
        {
            existingByPath[item.Path] = item;
        }

        foreach (var file in files)
        {
            if (existingByPath.TryGetValue(file.Path, out var item)
                && !string.IsNullOrWhiteSpace(item.QuickHash)
                && item.FileSize == file.FileSize
                && item.ModifiedUtc == file.ModifiedUtc)
            {
                result[file.Path] = item;
            }
        }

        return result;
    }

    /// <summary>重置文件夹视图第一页（UI 线程调用）：提交指定清单，页预算仍为前 PageSize 项。</summary>
    private List<MediaItemViewModel> ReplaceFolderPageCore(List<MediaItem> files)
    {
        _folderLoadedCount = Math.Min(PageSize, _folderOrdered.Count);
        var page = BuildFolderVms(files);
        ReplaceItemsCore(page);
        return page;
    }

    /// <summary>追加文件夹视图下一页（UI 线程调用）：继续显示清单的下一段文件。</summary>
    private List<MediaItemViewModel> AppendFolderPageCore()
    {
        var start = _folderLoadedCount;
        var take = Math.Min(PageSize, Math.Max(0, _folderOrdered.Count - start));
        var page = BuildFolderVms(_folderOrdered.GetRange(start, take));

        foreach (var vm in page)
        {
            Items.Add(vm);
        }

        _folderLoadedCount += take;
        return page;
    }

    /// <summary>按清单切片构建条目：已入库（文件未变化）用完整条目，否则用唯一负主键的临时条目先显示；复用已显示条目避免重复解码。</summary>
    private List<MediaItemViewModel> BuildFolderVms(
        List<MediaItem> files,
        Dictionary<string, MediaItemViewModel>? reuse = null)
    {
        var result = new List<MediaItemViewModel>(files.Count);

        foreach (var file in files)
        {
            if (reuse is not null && reuse.TryGetValue(file.Path, out var existing))
            {
                result.Add(existing);
                continue;
            }

            MediaItem item;

            if (_folderIndexed.TryGetValue(file.Path, out var indexed)
                && indexed.FileSize == file.FileSize
                && indexed.ModifiedUtc == file.ModifiedUtc)
            {
                item = indexed;

                if ((item.Width is null || item.Height is null) && (file.Width is not null || file.Height is not null))
                {
                    item = item with
                    {
                        Width = item.Width ?? file.Width,
                        Height = item.Height ?? file.Height
                    };
                }
            }
            else
            {
                item = file with { Id = --_nextFolderTempId };
            }

            result.Add(new MediaItemViewModel(item, _thumbnails.LoadThumbnailAsyncCore));
        }

        return result;
    }

    /// <summary>文件夹视图页头统计：按当前过滤后的目录清单计算照片/视频总数。</summary>
    private void RefreshFolderStatisticsCore()
    {
        PhotoTotal = _kindFilter is MediaKind.Video
            ? 0
            : _folderOrdered.Count(item => item.Kind == MediaKind.Image);
        VideoTotal = _kindFilter is MediaKind.Image
            ? 0
            : _folderOrdered.Count(item => item.Kind == MediaKind.Video);
        OnPropertyChanged(nameof(StatisticsText));
    }

    /// <summary>启动当前浏览窗口的懒索引：只覆盖当前已加载列表（首页 50；翻页后逐页追加）。</summary>
    /// <param name="sequence">发起本次索引的加载代数。</param>
    private void StartFolderWindowIndex(int sequence)
    {
        _folderIndexCts?.Cancel();
        var cts = new CancellationTokenSource();
        _folderIndexCts = cts;
        var generation = ++_folderIndexGeneration;
        _ = RunFolderWindowIndexAsync(sequence, generation, cts.Token);
    }

    /// <summary>后台执行窗口索引：只索引当前已加载列表，已索引（跨会话或本次会话）文件跳过，不二次索引。</summary>
    private async Task RunFolderWindowIndexAsync(int sequence, int generation, CancellationToken token)
    {
        List<(string Path, long FileSize, DateTimeOffset ModifiedUtc)> toCheck = [];
        var windowTotal = 0;
        var windowAlreadyIndexed = 0;

        await _dispatcherQueue.EnqueueAsync(() =>
        {
            if (sequence != _loadSequence || generation != _folderIndexGeneration)
            {
                return;
            }

            // 窗口 = 当前已加载列表：打开目录只索引首页 50；翻页后只追加新页，不提前预取后两页。
            windowTotal = Math.Min(_folderOrdered.Count, _folderLoadedCount);

            for (var i = 0; i < windowTotal; i++)
            {
                var file = _folderOrdered[i];

                if (_folderIndexedPaths.Contains(file.Path))
                {
                    windowAlreadyIndexed++;
                }
                else
                {
                    toCheck.Add((file.Path, file.FileSize, file.ModifiedUtc));
                }
            }
        });

        if (token.IsCancellationRequested || toCheck.Count == 0)
        {
            return;
        }

        try
        {
            // 跨会话已索引文件跳过：先查库，文件大小与修改时间一致且已有采样指纹的条目直接回填，不二次索引。
            var existingItems = await _mediaItems
                .GetByPathsAsync([.. toCheck.Select(entry => entry.Path)], token)
                .ConfigureAwait(false);
            var existingByPath = new Dictionary<string, MediaItem>(StringComparer.OrdinalIgnoreCase);

            foreach (var item in existingItems)
            {
                existingByPath[item.Path] = item;
            }

            var preIndexed = new Dictionary<string, MediaItem>(StringComparer.OrdinalIgnoreCase);
            var pendingPaths = new List<string>();

            foreach (var (path, fileSize, modifiedUtc) in toCheck)
            {
                if (existingByPath.TryGetValue(path, out var item)
                    && !string.IsNullOrWhiteSpace(item.QuickHash)
                    && item.FileSize == fileSize
                    && item.ModifiedUtc == modifiedUtc)
                {
                    preIndexed[path] = item;
                }
                else
                {
                    pendingPaths.Add(path);
                }
            }

            if (token.IsCancellationRequested)
            {
                return;
            }

            if (preIndexed.Count > 0)
            {
                await BackfillFolderIndexedAsync(
                    sequence, generation, preIndexed, restoreStatus: pendingPaths.Count == 0);
            }

            if (pendingPaths.Count == 0 || token.IsCancellationRequested)
            {
                return;
            }

            var alreadyDone = windowAlreadyIndexed + preIndexed.Count;

            await _dispatcherQueue.EnqueueAsync(() =>
            {
                if (sequence == _loadSequence && generation == _folderIndexGeneration)
                {
                    StatusText = $"正在索引当前列表（{alreadyDone}/{windowTotal}）…";
                }
            });

            var progress = new InlineProgress<IndexingProgress>(p =>
            {
                var completed = alreadyDone + Math.Min(p.ProcessedCount, pendingPaths.Count);
                _dispatcherQueue.TryEnqueue(() =>
                {
                    if (sequence == _loadSequence && generation == _folderIndexGeneration)
                    {
                        StatusText = $"正在索引当前列表（{completed}/{windowTotal}）…";
                    }
                });
            });

            var result = await _folderLazyIndex
                .IndexPathsAsync(pendingPaths, progress, token)
                .ConfigureAwait(false);

            await BackfillFolderIndexedAsync(sequence, generation, result);
        }
        catch (OperationCanceledException)
        {
            // 切换视图或窗口推进：取消属于预期，旧任务静默退出。
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // 窗口索引是后台旁路任务：失败时列表仍可浏览（临时条目照常显示），下次浏览窗口重试。
        }
    }

    /// <summary>把已索引/入库结果写回缓存并回填当前显示的条目（UI 线程）。</summary>
    /// <param name="sequence">加载代数。</param>
    /// <param name="generation">窗口索引代次。</param>
    /// <param name="result">路径到已入库条目的映射。</param>
    /// <param name="restoreStatus">是否在回填后把状态文本恢复为条目总数；预筛后仍需继续索引时保持索引进度文案。</param>
    private async Task BackfillFolderIndexedAsync(
        int sequence,
        int generation,
        IReadOnlyDictionary<string, MediaItem> result,
        bool restoreStatus = true)
    {
        await _dispatcherQueue.EnqueueAsync(() =>
        {
            if (sequence != _loadSequence || generation != _folderIndexGeneration)
            {
                return;
            }

            foreach (var (path, item) in result)
            {
                _folderIndexed[path] = item;
                _folderIndexedPaths.Add(path);
            }

            foreach (var vm in Items)
            {
                if (!_folderIndexed.TryGetValue(vm.Item.Path, out var indexed))
                {
                    continue;
                }

                if (indexed.FileSize == vm.Item.FileSize && indexed.ModifiedUtc == vm.Item.ModifiedUtc)
                {
                    vm.SetIndexedItem(indexed);
                }
            }

            if (restoreStatus)
            {
                StatusText = $"共 {_folderOrdered.Count} 项";
            }
        });
    }

    /// <summary>删除/移除记录后从文件夹清单同步移除（UI 线程调用），并修正已加载计数与统计。</summary>
    /// <param name="removedPaths">已从界面移除的文件路径。</param>
    private void RemoveFolderEntriesCore(List<string> removedPaths)
    {
        if (removedPaths.Count == 0)
        {
            return;
        }

        var removed = new HashSet<string>(removedPaths, StringComparer.OrdinalIgnoreCase);
        _folderFiles.RemoveAll(item => removed.Contains(item.Path));
        _folderOrdered.RemoveAll(item => removed.Contains(item.Path));

        foreach (var path in removedPaths)
        {
            _folderIndexed.Remove(path);
            _folderIndexedPaths.Remove(path);
        }

        _folderLoadedCount = Math.Max(0, _folderLoadedCount - removedPaths.Count);
        HasMore = _folderLoadedCount < _folderOrdered.Count;
        RefreshFolderStatisticsCore();
    }

    /// <summary>同步执行回调的进度上报器，不依赖 SynchronizationContext。</summary>
    private sealed class InlineProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }

    /// <summary>等待后台旁路任务并吞掉取消/异常，避免首屏预取与缩略图任务的未观察异常。</summary>
    private static async Task RunBackgroundAsync(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 首屏尺寸预取/缩略图属旁路任务：切换视图取消、单条 IO 失败均不影响列表展示。
        }
    }

    /// <summary>由上一页末条目构造键集分页游标；按当前排序键只填对应字段。</summary>
    /// <param name="item">上一页末条目。</param>
    /// <remarks>
    /// 每种排序键只填游标的对应字段：字段与数据库列的类型一一对应，
    /// 仓储层据此绑定参数，避免「一个 object 装多型值」的装箱与隐式转换。
    /// </remarks>
    private KeysetCursor BuildKeysetCursor(MediaItem item) => _sortKey switch
    {
        MediaSortKey.FileSize => new KeysetCursor(item.Id, LastNumber: item.FileSize),
        MediaSortKey.FileName => new KeysetCursor(item.Id, LastText: item.FileName),
        _ => new KeysetCursor(item.Id, LastUtc: item.ModifiedUtc),
    };

    /// <summary>刷新页头统计：反映当前筛选结果（类型 / 收藏 / 搜索），而非全库。</summary>
    /// <remarks>
    /// 已指定 kind 时另一侧必然为 0，直接短路，省掉一次 COUNT；
    /// 两类计数并行执行（仓储每次调用独立连接），无需逐个串行等待。
    /// loadSequence 用于代数校验：统计在途期间用户切换视图 / 筛选时，过期结果不得回写。
    /// </remarks>
    private async Task RefreshStatisticsAsync(int sequence)
    {
        try
        {
            if (_directoryPath is not null && !_onlyFavorites)
            {
                await _dispatcherQueue.EnqueueAsync(() =>
                {
                    if (sequence == _loadSequence)
                    {
                        RefreshFolderStatisticsCore();
                    }
                });

                return;
            }

            var photoCountTask = _kindFilter is MediaKind.Video
                ? Task.FromResult(0)
                : CountAsyncForKind(MediaKind.Image);

            var videoCountTask = _kindFilter is MediaKind.Image
                ? Task.FromResult(0)
                : CountAsyncForKind(MediaKind.Video);

            await Task.WhenAll(photoCountTask, videoCountTask).ConfigureAwait(false);

            if (sequence != _loadSequence)
            {
                return;
            }

            await _dispatcherQueue.EnqueueAsync(() =>
            {
                PhotoTotal = photoCountTask.Result;
                VideoTotal = videoCountTask.Result;
                OnPropertyChanged(nameof(StatisticsText));
            });
        }
        catch (Exception)
        {
            // 统计为后台旁路任务：失败静默保留上次页头数字，但必须吞掉异常，
            // 否则 fire-and-forget 的未观察异常会在终结线程上炸进程。
        }
    }

    /// <summary>按当前视图口径统计指定类型的条目数：收藏视图走收藏仓储（含缺失条目），其余走索引仓储。</summary>
    private Task<int> CountAsyncForKind(MediaKind kind) =>
        _onlyFavorites
            ? _favorites.CountByQueryAsync(new FavoriteQuery
            {
                Kind = kind,
                FavoriteGroupId = _favoriteGroupId,
                OnlyUngrouped = _onlyUngrouped,
                SearchText = string.IsNullOrWhiteSpace(_searchText) ? null : _searchText
            })
            : _mediaItems.CountByQueryAsync(CurrentQuery with { Kind = kind });

    /// <inheritdoc />
    /// <remarks>仅释放删除用取消令牌与调度器；删除正常结束时已就地释放并置空，此处兜底应用退出场景。</remarks>
    public void Dispose()
    {
        _thumbnails.ThumbnailEvicted -= OnThumbnailEvicted;
        _folderIndexCts?.Cancel();
        _scheduler.Dispose();
        _deleteCts?.Dispose();
        _deleteCts = null;
    }
}
