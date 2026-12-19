/**
 * 图库视图模型删除聚合链路的离线单元测试（审计 7.9 遗留闭环）。
 * 职责：锁定「回收站成功 → 集合移除 → 索引清理 → 统计收缩 → 通知条结果」全链路语义，
 *      以及部分失败、全部失败与选中项清理等分支。
 * 复用约定：回收站经注入的 IRecycleBinService 桩控制成败（绝不触碰真实回收站）；
 *          仓储用内存桩记录 DeleteByPathsAsync 的实际入参；调度队列同步内联执行。
 * 关键约束：断言「界面移除」与「索引清理」两条线必须同时成立——只删界面留幽灵条目，
 *          或只清索引界面残留，都是缺陷。
 */

using ZhaiPhotos.Core.Abstractions;
using ZhaiPhotos.Core.Models;
using ZhaiPhotos.Services;
using ZhaiPhotos.ViewModels;
using Xunit;

namespace ZhaiPhotos.UI.Tests.ViewModels;

/// <summary>GalleryViewModel 删除聚合链路测试。</summary>
public sealed class GalleryViewModelDeleteTests
{
    /// <summary>媒体条目内存仓储：记录索引清理入参（测试数据恒小于页大小，忽略分页）。</summary>
    private sealed class InMemoryMediaItemRepository : IMediaItemRepository
    {
        public List<MediaItem> Items { get; } = [];

        /// <summary>DeleteByPathsAsync 实际收到的路径批次记录。</summary>
        public List<IReadOnlyList<string>> DeletedPathBatches { get; } = [];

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
            DeletedPathBatches.Add(paths);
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
            var matched = Items
                .Where(i => query.Kind is null || i.Kind == query.Kind)
                .ToList();
            return Task.FromResult<IReadOnlyList<MediaItem>>(matched);
        }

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

        public Task UpdateMetadataBatchAsync(
            IReadOnlyList<MediaMetadataUpdate> updates,
            CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task UpdateDimensionsOnlyAsync(
            IReadOnlyList<(long Id, int Width, int Height)> updates,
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

        public Task<IReadOnlyList<MediaItem>> GetByPathsAsync(
            IReadOnlyList<string> paths, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<MediaItem>>([.. Items.Where(i => paths.Contains(i.Path))]);
    }

    /// <summary>独立收藏仓储桩：删除链路只查询保留收藏的指纹，默认无收藏。</summary>
    private sealed class StubFavoriteRepository : IFavoriteRepository
    {
        public Task SetFavoriteAsync(
            IReadOnlyList<string> contentHashes, bool isFavorite, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task<bool> IsFavoriteAsync(string contentHash, CancellationToken cancellationToken = default) =>
            Task.FromResult(false);

        public Task<IReadOnlySet<string>> GetFavoriteHashesAsync(
            IReadOnlyList<string> contentHashes, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlySet<string>>(new HashSet<string>(StringComparer.OrdinalIgnoreCase));

        public Task<IReadOnlyList<string>> GetAllFavoriteHashesAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>([]);

        public Task<IReadOnlyList<(string QuickHash, string ContentHash)>> GetContentHashesByQuickHashesAsync(
            IReadOnlyList<string> quickHashes, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<(string QuickHash, string ContentHash)>>([]);

        public Task<int> FillMissingQuickHashesAsync(
            Func<string, string?> quickHasher, CancellationToken cancellationToken = default) =>
            Task.FromResult(0);

        public Task<IReadOnlyList<FavoriteEntry>> QueryAsync(
            FavoriteQuery query, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<FavoriteEntry>>([]);

        public Task<int> CountByQueryAsync(FavoriteQuery query, CancellationToken cancellationToken = default) =>
            Task.FromResult(0);

        public Task<int> MigrateLegacyFavoritesAsync(
            Func<string, string?> contentHasher, CancellationToken cancellationToken = default) =>
            Task.FromResult(0);
    }

    /// <summary>回收站服务桩：按预置队列逐个返回成败，记录发送路径。</summary>
    private sealed class ScriptedRecycleBin : IRecycleBinService
    {
        private readonly Queue<bool> _results;

        public ScriptedRecycleBin(params bool[] results) => _results = new Queue<bool>(results);

        public List<string> SentPaths { get; } = [];

        public bool SendToRecycleBin(string path)
        {
            SentPaths.Add(path);
            return _results.Count > 0 && _results.Dequeue();
        }
    }

    /// <summary>收藏分组仓储桩：删除链路不触达，空实现。</summary>
    private sealed class StubFavoriteGroupRepository : IFavoriteGroupRepository
    {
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
            IReadOnlyList<string> contentHashes, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task<IReadOnlyDictionary<string, IReadOnlyList<long>>> GetGroupIdsByHashesAsync(
            IReadOnlyList<string> contentHashes, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<string, IReadOnlyList<long>>>(
                new Dictionary<string, IReadOnlyList<long>>(StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>缩略图服务桩：无位图产物，记录被清理的缓存路径。</summary>
    private sealed class StubThumbnailService : IThumbnailService
    {
        // 本文件不含淘汰链路用例：显式空访问器避免 CS0067 未使用事件告警。
        public event Action<string>? ThumbnailEvicted { add { } remove { } }

        public List<(long Id, string? ContentHash, string Path)> InvalidatedPaths { get; } = [];

        public double RasterizationScale { get; set; } = 1.0;

        public Task<Microsoft.UI.Xaml.Media.Imaging.BitmapImage?> GetThumbnailAsync(
            long mediaId, string? contentHash, string path, int size, bool highPriority = false,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<Microsoft.UI.Xaml.Media.Imaging.BitmapImage?>(null);

        public void Release(string path) { }

        public void Invalidate(long mediaId, string? contentHash, string path) =>
            InvalidatedPaths.Add((mediaId, contentHash, path));

        public void NotifyFavoritesChanged() { }

        public Task<(int Width, int Height)?> GetDimensionsAsync(
            string path, CancellationToken cancellationToken = default) =>
            Task.FromResult<(int, int)?>(null);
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

    private static MediaItem CreateMedia(int id) => new()
    {
        Id = id,
        Path = $"D:\\Lib\\{id}.jpg",
        FileName = $"{id}.jpg",
        Kind = MediaKind.Image,
        ContentHash = "hash:" + id
    };

    private static GalleryViewModel CreateViewModel(
        InMemoryMediaItemRepository repository,
        ScriptedRecycleBin recycleBin,
        StubThumbnailService? thumbnails = null)
    {
        repository.Items.AddRange(Enumerable.Range(1, 5).Select(CreateMedia));
        return new GalleryViewModel(
            repository,
            new StubFavoriteRepository(),
            new StubFavoriteGroupRepository(),
            new StubFolderLazyIndexService(),
            thumbnails ?? new StubThumbnailService(),
            recycleBin,
            new InlineDispatcherQueue());
    }

    [Fact]
    public async Task DeleteFilesAsync_全部成功_集合移除且索引清理与统计同步()
    {
        var repository = new InMemoryMediaItemRepository();
        var recycleBin = new ScriptedRecycleBin(true, true);
        var viewModel = CreateViewModel(repository, recycleBin);
        await viewModel.ReloadAsync();

        var targets = viewModel.Items.Take(2).ToList();

        var (deleted, failed) = await viewModel.DeleteFilesAsync(targets);

        Assert.Equal(2, deleted);
        Assert.Equal(0, failed);

        // 界面与索引两条线同时成立：集合收缩且索引按实际路径清理。
        Assert.Equal(3, viewModel.Items.Count);
        Assert.DoesNotContain(viewModel.Items, i => targets.Contains(i));
        Assert.Single(repository.DeletedPathBatches);
        Assert.Equal(
            targets.Select(i => i.Item.Path).OrderBy(p => p),
            repository.DeletedPathBatches[0].OrderBy(p => p));

        // 页头统计同步收缩（不重载列表）。
        Assert.Equal(3, viewModel.PhotoTotal);

        // 进度推进到终值。
        Assert.Equal(2, viewModel.DeleteProgressValue);
    }

    [Fact]
    public async Task DeleteFilesAsync_部分失败_仅成功条目出集合且通知含失败计数()
    {
        var repository = new InMemoryMediaItemRepository();
        var recycleBin = new ScriptedRecycleBin(true, false, false);
        var viewModel = CreateViewModel(repository, recycleBin);
        await viewModel.ReloadAsync();

        var targets = viewModel.Items.Take(3).ToList();

        var (deleted, failed) = await viewModel.DeleteFilesAsync(targets);

        Assert.Equal(1, deleted);
        Assert.Equal(2, failed);

        // 只有成功条目离开集合；失败的条目原地保留。
        Assert.Equal(4, viewModel.Items.Count);
        Assert.Single(repository.DeletedPathBatches);
        Assert.Single(repository.DeletedPathBatches[0]);

        // 通知条展示部分失败结果。
        Assert.True(viewModel.IsDeleteResultVisible);
        Assert.Contains("1 项", viewModel.DeleteResultText);
        Assert.Contains("2 项无法删除", viewModel.DeleteResultText);
    }

    [Fact]
    public async Task DeleteFilesAsync_全部失败_集合与索引保持原状()
    {
        var repository = new InMemoryMediaItemRepository();
        var recycleBin = new ScriptedRecycleBin(false, false);
        var viewModel = CreateViewModel(repository, recycleBin);
        await viewModel.ReloadAsync();

        var targets = viewModel.Items.Take(2).ToList();

        var (deleted, failed) = await viewModel.DeleteFilesAsync(targets);

        Assert.Equal(0, deleted);
        Assert.Equal(2, failed);

        // 无一成功：不触碰索引，集合原状。
        Assert.Empty(repository.DeletedPathBatches);
        Assert.Equal(5, viewModel.Items.Count);

        // 通知条展示失败原因（首个失败路径）。
        Assert.True(viewModel.IsDeleteResultVisible);
        Assert.Contains("删除失败", viewModel.DeleteResultText);
    }

    [Fact]
    public async Task DeleteFilesAsync_选中项被删除_当前选中置空()
    {
        var repository = new InMemoryMediaItemRepository();
        var recycleBin = new ScriptedRecycleBin(true);
        var viewModel = CreateViewModel(repository, recycleBin);
        await viewModel.ReloadAsync();

        viewModel.SelectedItem = viewModel.Items[0];
        await viewModel.DeleteFilesAsync([viewModel.Items[0]]);

        Assert.Null(viewModel.SelectedItem);
    }

    [Fact]
    public async Task DeleteFilesAsync_成功删除_清理对应缩略图缓存()
    {
        var repository = new InMemoryMediaItemRepository();
        var thumbnails = new StubThumbnailService();
        var viewModel = CreateViewModel(repository, new ScriptedRecycleBin(true, true), thumbnails);

        await viewModel.ReloadAsync();

        var targets = viewModel.Items.Take(2).ToList();
        var expected = targets
            .Select(i => (i.Item.Id, i.Item.ContentHash, i.Item.Path))
            .OrderBy(entry => entry.Path)
            .ToList();

        await viewModel.DeleteFilesAsync(targets);

        Assert.Equal(expected, thumbnails.InvalidatedPaths.OrderBy(pair => pair.Path));
    }
}
