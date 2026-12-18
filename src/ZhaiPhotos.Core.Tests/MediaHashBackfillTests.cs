/**
 * 两级指纹后台回填服务的集成测试。
 * 职责：验证后台回填只为普通条目补快速采样指纹、仅对收藏候选补算全量 SHA-256。
 * 复用约定：真实临时文件与真实 SQLite 仓储，避免桩实现掩盖指纹计算与候选判定。
 * 关键约束：非收藏条目回填后 content_hash 必须保持为空，避免再次出现整库全量读盘。
 */

using Microsoft.Data.Sqlite;
using ZhaiPhotos.Core.Models;
using ZhaiPhotos.Core.Services;
using ZhaiPhotos.Data.Repositories;
using ZhaiPhotos.Data.Sqlite;
using Xunit;

namespace ZhaiPhotos.Core.Tests;

/// <summary>MediaHashBackfillService 集成测试。</summary>
public sealed class MediaHashBackfillTests : IDisposable
{
    private readonly string _root;
    private readonly SqliteDatabaseInitializer _initializer;
    private readonly SqliteMediaItemRepository _mediaItems;
    private readonly SqliteFavoriteRepository _favorites;
    private readonly DateTimeOffset _fixedTime = new(2026, 9, 9, 12, 0, 0, TimeSpan.Zero);

    /// <summary>创建临时目录与数据库。</summary>
    public MediaHashBackfillTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "ZhaiPhotos.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);

        _initializer = new SqliteDatabaseInitializer(Path.Combine(_root, "index.db"));
        _initializer.Initialize();
        _mediaItems = new SqliteMediaItemRepository(_initializer.ConnectionString);
        _favorites = new SqliteFavoriteRepository(_initializer.ConnectionString);
    }

    /// <summary>清理临时目录与连接池。</summary>
    public void Dispose()
    {
        SqliteConnection.ClearAllPools();

        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task BackfillBatchAsync_普通条目_只补采样指纹不计算全量()
    {
        var path = Path.Combine(_root, "plain.jpg");
        await File.WriteAllTextAsync(path, "plain-content");
        await _mediaItems.UpsertBatchAsync([CreateItem(path)]);

        var processed = await new MediaHashBackfillService(_mediaItems, _favorites).BackfillBatchAsync();

        Assert.Equal(1, processed);
        var item = (await _mediaItems.QueryAsync(new MediaQuery())).Single();
        Assert.Equal(MediaContentHasher.TryComputeQuickHash(path), item.QuickHash);
        Assert.Null(item.ContentHash);
    }

    [Fact]
    public async Task BackfillBatchAsync_采样指纹命中收藏候选_补算全量指纹()
    {
        var path = Path.Combine(_root, "favorite.jpg");
        await File.WriteAllTextAsync(path, "favorite-content");
        var fullHash = MediaContentHasher.TryComputeHash(path);
        var quickHash = MediaContentHasher.TryComputeQuickHash(path);
        Assert.NotNull(fullHash);
        Assert.NotNull(quickHash);

        await _mediaItems.UpsertBatchAsync([CreateItem(path) with { ContentHash = fullHash, QuickHash = quickHash }]);
        var id = (await _mediaItems.QueryAsync(new MediaQuery())).Single().Id;
        await _favorites.SetFavoriteAsync([fullHash!], true);

        // 把索引条目的指纹清空，模拟缺少指纹的存量条目；收藏表仍保存采样指纹供候选预筛。
        await _mediaItems.UpdateHashBatchAsync([(id, null, null)]);

        var processed = await new MediaHashBackfillService(_mediaItems, _favorites).BackfillBatchAsync();

        Assert.Equal(1, processed);
        var item = (await _mediaItems.QueryAsync(new MediaQuery())).Single();
        Assert.Equal(quickHash, item.QuickHash);
        Assert.Equal(fullHash, item.ContentHash);
    }

    private MediaItem CreateItem(string path) => new()
    {
        Path = path,
        FileName = Path.GetFileName(path),
        Directory = Path.GetDirectoryName(path) ?? string.Empty,
        Kind = MediaKind.Image,
        FileSize = 1024,
        CreatedUtc = _fixedTime,
        ModifiedUtc = _fixedTime,
        IndexedUtc = _fixedTime
    };
}
