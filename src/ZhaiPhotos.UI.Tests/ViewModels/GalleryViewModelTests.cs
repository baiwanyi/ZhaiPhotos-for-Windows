/**
 * 图库视图模型（GalleryViewModel）的离线单元测试。
 * 职责：锁定筛选 reload 流、收藏切换的条目与仓储同步等核心集合语义，
 *      为后续巨型文件拆分与数据层虚拟化提供行为基线。
 * 复用约定：经 IDispatcherQueue 假实现同步内联执行投递（无 UI 线程依赖）；
 *          仓储用内存桩（QueryAsync 忽略分页返回全部匹配条目，测试数据量恒小于页大小）。
 * 关键约束：收藏切换断言「仓储调用 + 条目原位更新」两条线都必须成立——
 *          只改界面不落库或只落库不刷界面都是缺陷。
 */

using Microsoft.UI.Xaml.Media.Imaging;
using ZhaiPhotos.Core.Abstractions;
using ZhaiPhotos.Core.Models;
using ZhaiPhotos.Core.Services;
using ZhaiPhotos.Services;
using ZhaiPhotos.ViewModels;
using Xunit;

namespace ZhaiPhotos.UI.Tests.ViewModels;

/// <summary>GalleryViewModel 离线测试。</summary>
public sealed class GalleryViewModelTests
{
    /// <summary>媒体条目内存仓储：QueryAsync 仅按 Kind 过滤（测试数据恒小于页大小，忽略分页）。</summary>
    private sealed class InMemoryMediaItemRepository : IMediaItemRepository
    {
        public List<MediaItem> Items { get; } = [];

        public MediaQuery? LastQuery { get; private set; }

        /// <summary>QueryAsync 调用次数，用于断言幂等守卫不重复查询。</summary>
        public int QueryCallCount { get; private set; }

        public Task UpsertBatchAsync(IReadOnlyList<MediaItem> items, CancellationToken cancellationToken = default)
        {
            Items.AddRange(items);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<string>> GetPathsUnderDirectoryAsync(
            string directory, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>(
                [.. Items.Select(i => i.Path).Where(p => p.StartsWith(directory, StringComparison.Ordinal))]);

        public async IAsyncEnumerable<string> EnumeratePathsUnderDirectoryAsync(
            string directory,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;

            foreach (var path in Items
                         .Select(i => i.Path)
                         .Where(p => p.StartsWith(directory, StringComparison.Ordinal)))
            {
                yield return path;
            }
        }

        public Task DeleteByPathsAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken = default)
        {
            Items.RemoveAll(i => paths.Contains(i.Path));
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<(long Id, string Path, string? ContentHash)>> GetIdPathHashesByPathsAsync(
            IReadOnlyList<string> paths, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<(long Id, string Path, string? ContentHash)>>(
                [.. Items.Where(i => paths.Contains(i.Path)).Select(i => (i.Id, i.Path, i.ContentHash))]);

        public Task DeleteByIdsAsync(IReadOnlyList<long> ids, CancellationToken cancellationToken = default)
        {
            Items.RemoveAll(i => ids.Contains(i.Id));
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<MediaItem>> QueryAsync(
            MediaQuery query, CancellationToken cancellationToken = default)
        {
            QueryCallCount++;
            LastQuery = query;
            var matched = Items
                .Where(i => query.Kind is null || i.Kind == query.Kind)
                .ToList();
            return Task.FromResult<IReadOnlyList<MediaItem>>(matched);
        }

        /// <summary>元数据批量回写记录，供首屏尺寸补写断言。</summary>
        public List<MediaMetadataUpdate> MetadataUpdates { get; } = [];

        /// <summary>只更新宽高的调用记录，供缺时长视频尺寸落库断言。</summary>
        public List<(long Id, int Width, int Height)> DimensionOnlyUpdates { get; } = [];

        public Task UpdateDimensionsOnlyAsync(
            IReadOnlyList<(long Id, int Width, int Height)> updates,
            CancellationToken cancellationToken = default)
        {
            DimensionOnlyUpdates.AddRange(updates);

            foreach (var (id, width, height) in updates)
            {
                var index = Items.FindIndex(item => item.Id == id);

                if (index >= 0)
                {
                    Items[index] = Items[index] with { Width = width, Height = height };
                }
            }

            return Task.CompletedTask;
        }

        public Task UpdateMetadataBatchAsync(
            IReadOnlyList<MediaMetadataUpdate> updates,
            CancellationToken cancellationToken = default)
        {
            MetadataUpdates.AddRange(updates);

            foreach (var update in updates)
            {
                if (update.Result is not { Width: > 0, Height: > 0 })
                {
                    continue;
                }

                var index = Items.FindIndex(item => item.Id == update.Id);

                if (index >= 0)
                {
                    Items[index] = Items[index] with
                    {
                        Width = update.Result.Width,
                        Height = update.Result.Height
                    };
                }
            }

            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<MediaItem>> GetHashPendingAsync(
            int limit, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<MediaItem>>([]);

        public Task UpdateHashBatchAsync(
            IReadOnlyList<(long Id, string? ContentHash, string? QuickHash)> updates,
            CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<IReadOnlyList<(string Path, long FileSize, DateTimeOffset ModifiedUtc, string? ContentHash, string? QuickHash)>>
            GetHashStatesByPathsAsync(
                IReadOnlyList<string> paths, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<(string Path, long FileSize, DateTimeOffset ModifiedUtc, string? ContentHash, string? QuickHash)>>(
                [.. Items.Where(i => paths.Contains(i.Path)).Select(i => (i.Path, i.FileSize, i.ModifiedUtc, i.ContentHash, i.QuickHash))]);

        public Task<IReadOnlyList<MediaItem>> GetByPathsAsync(
            IReadOnlyList<string> paths, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<MediaItem>>([.. Items.Where(i => paths.Contains(i.Path))]);

        public Task<MediaItem?> GetAtOffsetAsync(
            MediaKind? kind, int offset, CancellationToken cancellationToken = default) =>
            Task.FromResult<MediaItem?>(null);

        public Task<MediaItem?> GetByIdAsync(long id, CancellationToken cancellationToken = default) =>
            Task.FromResult(Items.FirstOrDefault(i => i.Id == id));

        public Task<int> CountAsync(MediaKind? kind, CancellationToken cancellationToken = default) =>
            Task.FromResult(Items.Count(i => kind is null || i.Kind == kind));

        public Task<int> CountByQueryAsync(MediaQuery query, CancellationToken cancellationToken = default) =>
            Task.FromResult(Items.Count);

        public Task<IReadOnlyList<MediaItem>> GetMetadataPendingAsync(
            int limit, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<MediaItem>>([]);
    }

    /// <summary>独立收藏内存仓储：仅记录收藏切换调用。</summary>
    private sealed class InMemoryFavoriteRepository : IFavoriteRepository
    {
        public HashSet<string> FavoriteHashes { get; } = new(StringComparer.OrdinalIgnoreCase);

        public List<(IReadOnlyList<string> Hashes, bool IsFavorite)> Calls { get; } = [];

        public List<FavoriteEntry> Entries { get; } = [];

        /// <summary>QueryAsync 调用次数，用于断言幂等守卫不重复查询。</summary>
        public int QueryCallCount { get; private set; }

        public Task SetFavoriteAsync(
            IReadOnlyList<string> contentHashes, bool isFavorite, CancellationToken cancellationToken = default)
        {
            Calls.Add((contentHashes, isFavorite));

            foreach (var hash in contentHashes)
            {
                if (isFavorite)
                {
                    FavoriteHashes.Add(hash);
                }
                else
                {
                    FavoriteHashes.Remove(hash);
                }
            }

            return Task.CompletedTask;
        }

        public Task<bool> IsFavoriteAsync(string contentHash, CancellationToken cancellationToken = default) =>
            Task.FromResult(FavoriteHashes.Contains(contentHash));

        public Task<IReadOnlySet<string>> GetFavoriteHashesAsync(
            IReadOnlyList<string> contentHashes, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlySet<string>>(
                FavoriteHashes.Where(contentHashes.Contains).ToHashSet(StringComparer.OrdinalIgnoreCase));

        public Task<IReadOnlyList<string>> GetAllFavoriteHashesAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>([.. FavoriteHashes]);

        public Task<IReadOnlyList<(string QuickHash, string ContentHash)>> GetContentHashesByQuickHashesAsync(
            IReadOnlyList<string> quickHashes, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<(string QuickHash, string ContentHash)>>([]);

        public Task<int> FillMissingQuickHashesAsync(
            Func<string, string?> quickHasher, CancellationToken cancellationToken = default) =>
            Task.FromResult(0);

        public Task<IReadOnlyList<FavoriteEntry>> QueryAsync(
            FavoriteQuery query, CancellationToken cancellationToken = default)
        {
            QueryCallCount++;
            return Task.FromResult<IReadOnlyList<FavoriteEntry>>(
                [.. Entries
                    .Where(entry => query.Kind is null || entry.Item.Kind == query.Kind)
                    .Skip(query.Skip)
                    .Take(query.Take)]);
        }

        public Task<int> CountByQueryAsync(FavoriteQuery query, CancellationToken cancellationToken = default) =>
            Task.FromResult(Entries.Count(entry => query.Kind is null || entry.Item.Kind == query.Kind));

        public Task<int> MigrateLegacyFavoritesAsync(
            Func<string, string?> contentHasher, CancellationToken cancellationToken = default) =>
            Task.FromResult(0);
    }

    /// <summary>收藏分组内存仓储：仅记录清空成员关系的调用。</summary>
    private sealed class InMemoryFavoriteGroupRepository : IFavoriteGroupRepository
    {
        public List<IReadOnlyList<string>> ClearedMemberships { get; } = [];

        public Task<IReadOnlyList<FavoriteGroup>> GetAllAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<FavoriteGroup>>([]);

        public Task<FavoriteGroup> AddAsync(string name, CancellationToken cancellationToken = default) =>
            Task.FromResult(new FavoriteGroup { Id = 1, Name = name });

        public Task RenameAsync(long id, string name, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task DeleteAsync(long id, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SetMembershipAsync(
            long groupId, IReadOnlyList<string> contentHashes, bool isMember,
            CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task ClearMembershipAsync(
            IReadOnlyList<string> contentHashes, CancellationToken cancellationToken = default)
        {
            ClearedMemberships.Add(contentHashes);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyDictionary<string, IReadOnlyList<long>>> GetGroupIdsByHashesAsync(
            IReadOnlyList<string> contentHashes, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<string, IReadOnlyList<long>>>(
                new Dictionary<string, IReadOnlyList<long>>(StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>回收站服务桩：默认全部成功，记录发送路径。</summary>
    private sealed class StubRecycleBin : IRecycleBinService
    {
        public List<string> SentPaths { get; } = [];

        public bool SendToRecycleBin(string path)
        {
            SentPaths.Add(path);
            return true;
        }
    }

    /// <summary>缩略图服务桩：无位图产物，仅承载用户设置的显示尺寸探测结果。</summary>
    private sealed class StubThumbnailService : IThumbnailService
    {
        private readonly object _dimensionGate = new();

        public event Action<string>? ThumbnailEvicted;

        public double RasterizationScale { get; set; } = 1.0;

        public Dictionary<string, (int Width, int Height)> Dimensions { get; } =
            new(StringComparer.OrdinalIgnoreCase);

        public List<string> DimensionRequests { get; } = [];

        /// <summary>可选的探测处理器：为空时按 Dimensions 字典同步返回。</summary>
        public Func<string, CancellationToken, Task<(int Width, int Height)?>>? DimensionHandler { get; set; }

        public Task<BitmapImage?> GetThumbnailAsync(
            long mediaId, string? contentHash, string path, int size, bool highPriority = false,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<BitmapImage?>(null);

        public void Release(string path) { }

        public void Invalidate(long mediaId, string? contentHash, string path) { }

        public void NotifyFavoritesChanged() { }

        public async Task<(int Width, int Height)?> GetDimensionsAsync(
            string path, CancellationToken cancellationToken = default)
        {
            lock (_dimensionGate)
            {
                DimensionRequests.Add(path);
            }

            if (DimensionHandler is { } handler)
            {
                return await handler(path, cancellationToken).ConfigureAwait(false);
            }

            return Dimensions.TryGetValue(path, out var size)
                ? ((int Width, int Height)?)size
                : null;
        }

        /// <summary>线程安全地查询是否已探测过指定路径。</summary>
        public bool HasDimensionRequest(string path)
        {
            lock (_dimensionGate)
            {
                return DimensionRequests.Contains(path);
            }
        }

        public void RaiseEvicted(string path) => ThumbnailEvicted?.Invoke(path);
    }

    /// <summary>同步内联调度队列：投递立即执行（测试无 UI 线程约束）。</summary>
    private sealed class InlineDispatcherQueue : IUiDispatcher
    {
        public bool TryEnqueue(Action action)
        {
            action();
            return true;
        }

        public Task EnqueueAsync(Action action)
        {
            action();
            return Task.CompletedTask;
        }

        public IUiDispatcherTimer CreateTimer() => new InlineTimer();

        public void Dispose() { }
    }

    private sealed class InlineTimer : IUiDispatcherTimer
    {
        public TimeSpan Interval { get; set; }

        public bool IsRunning { get; private set; }

        // 假计时器不驱动真实节拍：显式空访问器避免 CS0067 未使用事件告警。
        public event EventHandler? Tick { add { } remove { } }

        public void Start() => IsRunning = true;

        public void Stop() => IsRunning = false;

        public void Dispose() { }
    }

    private static MediaItem CreateMedia(long id, MediaKind kind, bool isFavorite = false) => new()
    {
        Id = id,
        Path = $"D:\\Lib\\{id}.jpg",
        FileName = $"{id}.jpg",
        Kind = kind,
        IsFavorite = isFavorite,
        ContentHash = "hash:" + id
    };

    private static GalleryViewModel CreateViewModel(
        InMemoryMediaItemRepository repository,
        InMemoryFavoriteRepository? favorites = null,
        InMemoryFavoriteGroupRepository? favoriteGroups = null,
        StubFolderLazyIndexService? folderLazyIndex = null,
        StubThumbnailService? thumbnails = null) => new(
        repository,
        favorites ?? new InMemoryFavoriteRepository(),
        favoriteGroups ?? new InMemoryFavoriteGroupRepository(),
        folderLazyIndex ?? new StubFolderLazyIndexService(),
        thumbnails ?? new StubThumbnailService(),
        new StubRecycleBin(),
        new InlineDispatcherQueue());

    [Fact]
    public async Task ReloadAsync_加载首页_集合按仓储内容填充()
    {
        var repository = new InMemoryMediaItemRepository();
        repository.Items.AddRange(
        [
            CreateMedia(1, MediaKind.Image),
            CreateMedia(2, MediaKind.Image),
            CreateMedia(3, MediaKind.Video)
        ]);
        var viewModel = CreateViewModel(repository);

        await viewModel.ReloadAsync();

        Assert.Equal(3, viewModel.Items.Count);
    }

    [Fact]
    public async Task ApplyNavigationFilterAsync_首次全图根筛选_即使初始状态相同也必须加载()
    {
        var repository = new InMemoryMediaItemRepository();
        repository.Items.Add(CreateMedia(1, MediaKind.Image));
        var viewModel = CreateViewModel(repository);

        await viewModel.ApplyNavigationFilterAsync(null, onlyFavorites: false);

        Assert.Equal(1, repository.QueryCallCount);
    }

    [Fact]
    public async Task ApplyNavigationFilterAsync_相同根筛选重复调用_只加载一次()
    {
        var repository = new InMemoryMediaItemRepository();
        repository.Items.Add(CreateMedia(1, MediaKind.Image));
        var favorites = new InMemoryFavoriteRepository();
        favorites.Entries.Add(new FavoriteEntry
        {
            Item = CreateMedia(1, MediaKind.Image, isFavorite: true)
        });
        var viewModel = CreateViewModel(repository, favorites);

        await viewModel.ApplyNavigationFilterAsync(null, onlyFavorites: true);
        await viewModel.ApplyNavigationFilterAsync(null, onlyFavorites: true);

        Assert.Equal(1, favorites.QueryCallCount);
        Assert.Equal(0, repository.QueryCallCount);
    }

    [Fact]
    public async Task ApplyNavigationFilterAsync_收藏与图库来回切换_各自重新加载()
    {
        var repository = new InMemoryMediaItemRepository();
        repository.Items.Add(CreateMedia(1, MediaKind.Image));
        var favorites = new InMemoryFavoriteRepository();
        favorites.Entries.Add(new FavoriteEntry
        {
            Item = CreateMedia(1, MediaKind.Image, isFavorite: true)
        });
        var viewModel = CreateViewModel(repository, favorites);

        await viewModel.ApplyNavigationFilterAsync(null, onlyFavorites: true);
        await viewModel.ApplyNavigationFilterAsync(null, onlyFavorites: false);
        await viewModel.ApplyNavigationFilterAsync(null, onlyFavorites: true);

        Assert.Equal(2, favorites.QueryCallCount);
        Assert.Equal(1, repository.QueryCallCount);
    }

    [Fact]
    public async Task ApplyKindFilterAsync_视频筛选_查询条件携带类型()
    {
        var repository = new InMemoryMediaItemRepository();
        repository.Items.AddRange(
        [
            CreateMedia(1, MediaKind.Image),
            CreateMedia(2, MediaKind.Video)
        ]);
        var viewModel = CreateViewModel(repository);

        await viewModel.ApplyKindFilterAsync(MediaKind.Video);

        Assert.Equal(MediaKind.Video, repository.LastQuery?.Kind);
        Assert.Single(viewModel.Items);
        Assert.Equal(2, viewModel.Items[0].Id);
    }

    [Fact]
    public async Task ToggleFavoriteAsync_收藏切换_条目原位更新且仓储同步()
    {
        var repository = new InMemoryMediaItemRepository();
        repository.Items.Add(CreateMedia(7, MediaKind.Image));
        var favorites = new InMemoryFavoriteRepository();
        var favoriteGroups = new InMemoryFavoriteGroupRepository();
        var viewModel = CreateViewModel(repository, favorites, favoriteGroups);
        await viewModel.ReloadAsync();
        var item = viewModel.Items[0];

        await viewModel.ToggleFavoriteAsync(item);

        Assert.True(item.Item.IsFavorite);
        Assert.True(item.IsFavorite);
        Assert.Contains("hash:7", favorites.FavoriteHashes);

        // 取消收藏须解除全部分组归属（分组是收藏之下的再分类）。
        await viewModel.ToggleFavoriteAsync(item);
        Assert.False(item.Item.IsFavorite);
        Assert.Single(favoriteGroups.ClearedMemberships);
        Assert.DoesNotContain("hash:7", favorites.FavoriteHashes);
    }

    [Fact]
    public async Task ToggleFavoriteAsync_无内容指纹条目_现场计算全量指纹后收藏()
    {
        var path = Path.Combine(Path.GetTempPath(), $"zhaiphotos-fav-{Guid.NewGuid():N}.jpg");
        await File.WriteAllTextAsync(path, "favorite-content");

        try
        {
            var repository = new InMemoryMediaItemRepository();
            repository.Items.Add(new MediaItem
            {
                Id = 9,
                Path = path,
                FileName = Path.GetFileName(path),
                Kind = MediaKind.Image
            });
            var favorites = new InMemoryFavoriteRepository();
            var viewModel = CreateViewModel(repository, favorites);
            await viewModel.ReloadAsync();
            var item = viewModel.Items[0];
            Assert.Null(item.ContentHash);

            await viewModel.ToggleFavoriteAsync(item);

            var expected = MediaContentHasher.TryComputeHash(path);
            Assert.NotNull(expected);
            Assert.True(item.IsFavorite);
            Assert.Equal(expected, item.ContentHash);
            Assert.Contains(expected!, favorites.FavoriteHashes);
            Assert.Contains(repository.Items, stored => stored.Id == 9 && stored.ContentHash == expected);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static MediaItem CreateFolderFile(int index, MediaKind kind = MediaKind.Image, string? fileName = null)
    {
        var name = fileName ?? $"file-{index:D4}.jpg";
        var timestamp = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).AddMinutes(index);

        return new MediaItem
        {
            Path = $"D:\\Lib\\{name}",
            FileName = name,
            Directory = "D:\\Lib",
            Kind = kind,
            FileSize = 1024 + index,
            CreatedUtc = timestamp,
            ModifiedUtc = timestamp,
            IndexedUtc = timestamp,
            TakenUtc = timestamp
        };
    }

    [Fact]
    public async Task ApplyMediaFolderFilterAsync_文件夹视图_显示首页并只索引首页()
    {
        var lazyIndex = new StubFolderLazyIndexService();
        lazyIndex.DirectoryFiles.AddRange(Enumerable.Range(1, 500).Select(i => CreateFolderFile(i)));
        var viewModel = CreateViewModel(new InMemoryMediaItemRepository(), folderLazyIndex: lazyIndex);

        await viewModel.ApplyMediaFolderFilterAsync("D:\\Lib", "Lib");

        Assert.Equal(50, viewModel.Items.Count);
        Assert.Equal(500, viewModel.PhotoTotal);
        Assert.Equal(0, viewModel.VideoTotal);
        Assert.True(viewModel.HasMore);

        // 打开目录只索引首页 50 项，不再提前预取后两页。
        Assert.Single(lazyIndex.IndexedPathBatches);
        Assert.Equal(50, lazyIndex.IndexedPathBatches[0].Count);
        Assert.All(viewModel.Items, item => Assert.True(item.Id > 0));
        Assert.Equal("共 500 项", viewModel.StatusText);
    }

    [Fact]
    public async Task ApplyMediaFolderFilterAsync_首屏骨架按探测到的真实比例呈现()
    {
        var lazyIndex = new StubFolderLazyIndexService();
        var wide = CreateFolderFile(1, fileName: "wide.jpg");
        var tall = CreateFolderFile(2, fileName: "tall.jpg");
        lazyIndex.DirectoryFiles.AddRange([wide, tall]);

        var thumbnails = new StubThumbnailService();
        thumbnails.Dimensions[wide.Path] = (1600, 900);
        thumbnails.Dimensions[tall.Path] = (900, 1600);

        var viewModel = CreateViewModel(
            new InMemoryMediaItemRepository(), folderLazyIndex: lazyIndex, thumbnails: thumbnails);

        await viewModel.ApplyMediaFolderFilterAsync("D:\\Lib", "Lib");

        var wideVm = viewModel.Items.Single(item => item.FileName == "wide.jpg");
        var tallVm = viewModel.Items.Single(item => item.FileName == "tall.jpg");
        Assert.Equal(1600.0 / 900.0, wideVm.AspectRatio, precision: 4);
        Assert.Equal(900.0 / 1600.0, tallVm.AspectRatio, precision: 4);
        Assert.Equal(1600, wideVm.Item.Width);
        Assert.Equal(900, wideVm.Item.Height);
        Assert.Contains(wide.Path, thumbnails.DimensionRequests);
        Assert.Contains(tall.Path, thumbnails.DimensionRequests);
    }

    [Fact]
    public async Task ApplyMediaFolderFilterAsync_已索引条目先于尺寸探测显示()
    {
        var lazyIndex = new StubFolderLazyIndexService();
        var repository = new InMemoryMediaItemRepository();
        var indexed = CreateFolderFile(1) with { Width = 1600, Height = 900 };
        var unindexed = CreateFolderFile(2);
        lazyIndex.DirectoryFiles.AddRange([indexed, unindexed]);
        repository.Items.Add(indexed with { Id = 100, QuickHash = "quick-1" });

        var thumbnails = new StubThumbnailService();
        var probeGate = new TaskCompletionSource<(int Width, int Height)?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        thumbnails.DimensionHandler = (path, _) =>
            path == unindexed.Path ? probeGate.Task : Task.FromResult<(int Width, int Height)?>(null);

        var viewModel = CreateViewModel(repository, folderLazyIndex: lazyIndex, thumbnails: thumbnails);
        var load = viewModel.ApplyMediaFolderFilterAsync("D:\\Lib", "Lib");
        var start = DateTimeOffset.UtcNow;

        while (!thumbnails.HasDimensionRequest(unindexed.Path)
               && DateTimeOffset.UtcNow - start < TimeSpan.FromSeconds(2))
        {
            await Task.Delay(5);
        }

        Assert.True(thumbnails.HasDimensionRequest(unindexed.Path));
        Assert.Single(viewModel.Items);
        Assert.Equal(indexed.Path, viewModel.Items[0].Item.Path);
        Assert.False(viewModel.IsQuerying);

        probeGate.SetResult((1200, 800));
        await load;

        Assert.Equal(2, viewModel.Items.Count);
    }

    [Fact]
    public async Task ApplyMediaFolderFilterAsync_首批无已知尺寸_探测期间不撤查询态()
    {
        var lazyIndex = new StubFolderLazyIndexService();
        var first = CreateFolderFile(1);
        var second = CreateFolderFile(2);
        lazyIndex.DirectoryFiles.AddRange([first, second]);

        var thumbnails = new StubThumbnailService();
        var probeGate = new TaskCompletionSource<(int Width, int Height)?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        thumbnails.DimensionHandler = (_, _) => probeGate.Task;

        var viewModel = CreateViewModel(
            new InMemoryMediaItemRepository(), folderLazyIndex: lazyIndex, thumbnails: thumbnails);
        var load = viewModel.ApplyMediaFolderFilterAsync("D:\\Lib", "Lib");
        var start = DateTimeOffset.UtcNow;

        while (!thumbnails.HasDimensionRequest(first.Path)
               && DateTimeOffset.UtcNow - start < TimeSpan.FromSeconds(2))
        {
            await Task.Delay(5);
        }

        Assert.True(thumbnails.HasDimensionRequest(first.Path));
        Assert.Empty(viewModel.Items);
        Assert.True(viewModel.IsQuerying);

        probeGate.SetResult((1600, 900));
        await load;

        Assert.Equal(2, viewModel.Items.Count);
        Assert.False(viewModel.IsQuerying);
    }

    [Fact]
    public async Task ApplyMediaFolderFilterAsync_已索引缺尺寸条目_补探测后只更新宽高不二次索引()
    {
        var lazyIndex = new StubFolderLazyIndexService();
        var repository = new InMemoryMediaItemRepository();
        var file = CreateFolderFile(1);
        lazyIndex.DirectoryFiles.Add(file);
        repository.Items.Add(file with { Id = 101, QuickHash = "quick-1" });

        var thumbnails = new StubThumbnailService();
        thumbnails.Dimensions[file.Path] = (1920, 1080);

        var viewModel = CreateViewModel(repository, folderLazyIndex: lazyIndex, thumbnails: thumbnails);

        await viewModel.ApplyMediaFolderFilterAsync("D:\\Lib", "Lib");

        var stored = Assert.Single(repository.Items);
        var update = Assert.Single(repository.MetadataUpdates);
        Assert.Equal(101, update.Id);
        Assert.Equal(1920, stored.Width);
        Assert.Equal(1080, stored.Height);
        Assert.Equal(1920.0 / 1080.0, Assert.Single(viewModel.Items).AspectRatio, precision: 4);
        Assert.Empty(lazyIndex.IndexedPathBatches);
    }

    [Fact]
    public async Task ApplyMediaFolderFilterAsync_库内缺快速指纹_仍按路径回写宽高()
    {
        var lazyIndex = new StubFolderLazyIndexService();
        var repository = new InMemoryMediaItemRepository();
        var file = CreateFolderFile(7);
        lazyIndex.DirectoryFiles.Add(file);
        repository.Items.Add(file with { Id = 103 });

        var thumbnails = new StubThumbnailService();
        thumbnails.Dimensions[file.Path] = (1365, 768);

        var viewModel = CreateViewModel(repository, folderLazyIndex: lazyIndex, thumbnails: thumbnails);

        await viewModel.ApplyMediaFolderFilterAsync("D:\\Lib", "Lib");

        var stored = Assert.Single(repository.Items);
        var update = Assert.Single(repository.MetadataUpdates);
        Assert.Equal(103, update.Id);
        Assert.Equal(1365, stored.Width);
        Assert.Equal(768, stored.Height);
        Assert.Equal(1365.0 / 768.0, Assert.Single(viewModel.Items).AspectRatio, precision: 4);
    }

    [Fact]
    public async Task ApplyMediaFolderFilterAsync_缺时长视频_宽高单独落库且不写已完成元数据()
    {
        var lazyIndex = new StubFolderLazyIndexService();
        var repository = new InMemoryMediaItemRepository();
        var video = CreateFolderFile(1, MediaKind.Video, "clip-0001.mp4");
        lazyIndex.DirectoryFiles.Add(video);
        repository.Items.Add(video with { Id = 102, QuickHash = "quick-video" });

        var thumbnails = new StubThumbnailService();
        thumbnails.Dimensions[video.Path] = (1280, 720);

        var viewModel = CreateViewModel(repository, folderLazyIndex: lazyIndex, thumbnails: thumbnails);

        await viewModel.ApplyMediaFolderFilterAsync("D:\\Lib", "Lib");

        Assert.Equal(1280.0 / 720.0, Assert.Single(viewModel.Items).AspectRatio, precision: 4);
        Assert.Empty(repository.MetadataUpdates);
        Assert.Equal([(102L, 1280, 720)], repository.DimensionOnlyUpdates);
        Assert.Null(Assert.Single(repository.Items).DurationMs);

        // 宽高必须落库：下次冷启动直接命中索引比例，不再从 1:1 方图起步。
        Assert.Equal(1280, Assert.Single(repository.Items).Width);
        Assert.Equal(720, Assert.Single(repository.Items).Height);
    }

    [Fact]
    public async Task ApplyMediaFolderFilterAsync_已索引文件跳过_不二次索引()
    {
        var lazyIndex = new StubFolderLazyIndexService();
        var repository = new InMemoryMediaItemRepository();

        for (var i = 1; i <= 300; i++)
        {
            var file = CreateFolderFile(i);
            lazyIndex.DirectoryFiles.Add(file);
            repository.Items.Add(file with { Id = 1000 + i, QuickHash = $"quick-{i}" });
        }

        var viewModel = CreateViewModel(repository, folderLazyIndex: lazyIndex);

        await viewModel.ApplyMediaFolderFilterAsync("D:\\Lib", "Lib");

        Assert.Equal(50, viewModel.Items.Count);

        // 首页 50 项均已入库且文件未变化：直接复用库中条目，不发起二次索引。
        Assert.Empty(lazyIndex.IndexedPathBatches);
        Assert.All(viewModel.Items, item =>
        {
            Assert.True(item.Id > 0);
            Assert.NotNull(item.Item.QuickHash);
        });
        Assert.Equal("共 300 项", viewModel.StatusText);
    }

    [Fact]
    public async Task LoadMoreAsync_文件夹视图_追加下一页并只索引新页()
    {
        var lazyIndex = new StubFolderLazyIndexService();
        lazyIndex.DirectoryFiles.AddRange(Enumerable.Range(1, 1000).Select(i => CreateFolderFile(i)));
        var viewModel = CreateViewModel(new InMemoryMediaItemRepository(), folderLazyIndex: lazyIndex);

        await viewModel.ApplyMediaFolderFilterAsync("D:\\Lib", "Lib");
        Assert.Equal(50, viewModel.Items.Count);
        Assert.Single(lazyIndex.IndexedPathBatches);
        Assert.Equal(50, lazyIndex.IndexedPathBatches[0].Count);
        Assert.True(viewModel.HasMore);

        await viewModel.LoadMoreAsync();

        Assert.Equal(100, viewModel.Items.Count);
        Assert.Equal(2, lazyIndex.IndexedPathBatches.Count);
        Assert.Equal(50, lazyIndex.IndexedPathBatches[1].Count);

        // 翻页只索引新加载页，已索引的首页路径不重复写入。
        var firstBatch = lazyIndex.IndexedPathBatches[0].ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.All(lazyIndex.IndexedPathBatches[1], path => Assert.DoesNotContain(path, firstBatch));
    }

    [Fact]
    public async Task 文件夹视图_筛选与排序_在内存清单上重排且重置分页()
    {
        var lazyIndex = new StubFolderLazyIndexService();

        for (var i = 1; i <= 250; i++)
        {
            lazyIndex.DirectoryFiles.Add(CreateFolderFile(i));
        }

        for (var i = 1; i <= 50; i++)
        {
            lazyIndex.DirectoryFiles.Add(CreateFolderFile(i, MediaKind.Video, $"video-{i:D3}.mp4"));
        }

        var viewModel = CreateViewModel(new InMemoryMediaItemRepository(), folderLazyIndex: lazyIndex);

        await viewModel.ApplyMediaFolderFilterAsync("D:\\Lib", "Lib");
        Assert.Equal(250, viewModel.PhotoTotal);
        Assert.Equal(50, viewModel.VideoTotal);

        await viewModel.ApplyKindFilterAsync(MediaKind.Video);
        Assert.Equal(50, viewModel.Items.Count);
        Assert.Equal(0, viewModel.PhotoTotal);
        Assert.Equal(50, viewModel.VideoTotal);
        Assert.False(viewModel.HasMore);

        await viewModel.ApplyKindFilterAsync(null);
        await viewModel.ApplySearchAsync("video-01");
        Assert.Equal(10, viewModel.Items.Count);
        Assert.All(viewModel.Items, item => Assert.StartsWith("video-01", item.FileName));

        await viewModel.ApplySearchAsync(string.Empty);
        await viewModel.ApplySortOrderAsync(MediaSortKey.FileName, SortDirection.Ascending);
        Assert.Equal("file-0001.jpg", viewModel.Items[0].FileName);
        Assert.True(viewModel.HasMore);
    }

    [Fact]
    public async Task ApplyFavoritesOnlyAsync_已有尺寸的收藏条目_跳过尺寸探测()
    {
        var repository = new InMemoryMediaItemRepository();
        var favorites = new InMemoryFavoriteRepository();
        favorites.Entries.Add(new FavoriteEntry
        {
            Item = CreateMedia(7, MediaKind.Image) with
            {
                ContentHash = "hash-7",
                Width = 1600,
                Height = 900
            }
        });
        var thumbnails = new StubThumbnailService();

        var viewModel = CreateViewModel(repository, favorites, thumbnails: thumbnails);

        await viewModel.ApplyFavoritesOnlyAsync(true);

        Assert.Single(viewModel.Items);
        Assert.Empty(thumbnails.DimensionRequests);
    }

    [Fact]
    public async Task ApplyFavoritesOnlyAsync_缺尺寸的本地收藏条目_按需探测真实比例()
    {
        var repository = new InMemoryMediaItemRepository();
        var favorites = new InMemoryFavoriteRepository();
        var item = CreateMedia(8, MediaKind.Image) with { ContentHash = "hash-8" };
        favorites.Entries.Add(new FavoriteEntry { Item = item });

        var thumbnails = new StubThumbnailService();
        thumbnails.Dimensions[item.Path] = (900, 1600);

        var viewModel = CreateViewModel(repository, favorites, thumbnails: thumbnails);

        await viewModel.ApplyFavoritesOnlyAsync(true);

        var vm = Assert.Single(viewModel.Items);
        var start = DateTimeOffset.UtcNow;

        while (Math.Abs(vm.AspectRatio - 900.0 / 1600.0) > 0.0001
               && DateTimeOffset.UtcNow - start < TimeSpan.FromSeconds(2))
        {
            await Task.Delay(5);
        }

        Assert.Equal(900.0 / 1600.0, vm.AspectRatio, precision: 4);
        Assert.Contains(item.Path, thumbnails.DimensionRequests);
    }

    [Fact]
    public async Task ApplyFavoritesOnlyAsync_缺尺寸收藏条目_首屏先呈现再后台回填宽高并写回索引()
    {
        var repository = new InMemoryMediaItemRepository();
        var favorites = new InMemoryFavoriteRepository();
        var item = CreateMedia(8, MediaKind.Image) with { ContentHash = "hash-8" };
        favorites.Entries.Add(new FavoriteEntry { Item = item });

        var thumbnails = new StubThumbnailService();
        var probeGate = new TaskCompletionSource<(int Width, int Height)?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        thumbnails.DimensionHandler = (_, _) => probeGate.Task;

        var viewModel = CreateViewModel(repository, favorites, thumbnails: thumbnails);

        // 探测尚未完成时加载就返回：首屏已按库内尺寸（缺失则方图占位）呈现，不等待文件头探测。
        await viewModel.ApplyFavoritesOnlyAsync(true);
        var vm = Assert.Single(viewModel.Items);
        Assert.False(viewModel.IsQuerying);
        Assert.Equal(1.0, vm.AspectRatio, precision: 4);
        Assert.Empty(repository.MetadataUpdates);

        var start = DateTimeOffset.UtcNow;

        while (!thumbnails.HasDimensionRequest(item.Path)
               && DateTimeOffset.UtcNow - start < TimeSpan.FromSeconds(2))
        {
            await Task.Delay(5);
        }

        Assert.True(thumbnails.HasDimensionRequest(item.Path));
        probeGate.SetResult((900, 1600));

        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(2);

        while ((Math.Abs(vm.AspectRatio - 900.0 / 1600.0) > 0.0001 || repository.MetadataUpdates.Count == 0)
               && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(5);
        }

        // 探测结果回填当前页比例与条目宽高，并只回写已有索引行的宽高列。
        Assert.Equal(900.0 / 1600.0, vm.AspectRatio, precision: 4);
        Assert.Equal(900, vm.Item.Width);
        Assert.Equal(1600, vm.Item.Height);
        var update = Assert.Single(repository.MetadataUpdates);
        Assert.Equal(8, update.Id);
        Assert.Equal(900, update.Result?.Width);
        Assert.Equal(1600, update.Result?.Height);
    }

    [Fact]
    public async Task ApplyFavoritesOnlyAsync_收藏视图_缺失收藏条目标记为本地缺失()
    {
        var repository = new InMemoryMediaItemRepository();
        var favorites = new InMemoryFavoriteRepository();
        favorites.Entries.Add(new FavoriteEntry
        {
            IsMissing = true,
            Item = new MediaItem
            {
                Id = 0,
                Path = "D:\\Lib\\gone.jpg",
                FileName = "gone.jpg",
                Kind = MediaKind.Image,
                ContentHash = "hash-gone",
                IsFavorite = true
            }
        });
        favorites.Entries.Add(new FavoriteEntry
        {
            IsMissing = false,
            Item = CreateMedia(7, MediaKind.Image)
        });

        var viewModel = CreateViewModel(repository, favorites);

        await viewModel.ApplyFavoritesOnlyAsync(true);

        Assert.Equal(2, viewModel.Items.Count);
        var missing = viewModel.Items.Single(i => i.FileName == "gone.jpg");
        Assert.True(missing.IsLocalMissing);
        Assert.True(missing.IsFavorite);
        Assert.Contains(viewModel.Items, i => !i.IsLocalMissing);
        Assert.Equal(2, viewModel.PhotoTotal);
    }
}
