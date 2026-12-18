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
            LastQuery = query;
            var matched = Items
                .Where(i => query.Kind is null || i.Kind == query.Kind)
                .ToList();
            return Task.FromResult<IReadOnlyList<MediaItem>>(matched);
        }

        public Task UpdateMetadataBatchAsync(
            IReadOnlyList<MediaMetadataUpdate> updates,
            CancellationToken cancellationToken = default) => Task.CompletedTask;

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
            FavoriteQuery query, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<FavoriteEntry>>(
                [.. Entries
                    .Where(entry => query.Kind is null || entry.Item.Kind == query.Kind)
                    .Skip(query.Skip)
                    .Take(query.Take)]);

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

    /// <summary>缩略图服务桩：无位图产物，仅承载淘汰事件订阅。</summary>
    private sealed class StubThumbnailService : IThumbnailService
    {
        public event Action<string>? ThumbnailEvicted;

        public double RasterizationScale { get; set; } = 1.0;

        public Task<BitmapImage?> GetThumbnailAsync(
            long mediaId, string? contentHash, string path, int size, bool highPriority = false,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<BitmapImage?>(null);

        public void Release(string path) { }

        public void Invalidate(long mediaId, string? contentHash, string path) { }

        public Task<(int Width, int Height)?> GetDimensionsAsync(
            string path, CancellationToken cancellationToken = default) => Task.FromResult<(int, int)?>(null);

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
        InMemoryFavoriteGroupRepository? favoriteGroups = null) => new(
        repository,
        favorites ?? new InMemoryFavoriteRepository(),
        favoriteGroups ?? new InMemoryFavoriteGroupRepository(),
        new StubThumbnailService(),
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
