/**
 * 独立收藏仓储的集成测试。
 * 职责：验证按内容指纹的收藏增删、缺失收藏合成、同内容多副本去重、跨目录重新关联与旧模型迁移。
 * 复用约定：每个用例在临时目录创建独立数据库，需要文件指纹的用例写入真实临时文件并走 MediaContentHasher；
 *          媒体条目经 SqliteMediaItemRepository 写入，收藏经 SqliteFavoriteRepository 操作。
 * 关键约束：收藏身份为内容指纹，删除 media_items 不得删除收藏；
 *          收藏查询必须按内容指纹取最新索引行，缺失时以快照合成展示条目（主键 0）。
 */

using System.Globalization;
using Microsoft.Data.Sqlite;
using ZhaiPhotos.Core.Models;
using ZhaiPhotos.Core.Services;
using ZhaiPhotos.Data.Repositories;
using ZhaiPhotos.Data.Sqlite;
using Xunit;

namespace ZhaiPhotos.Core.Tests;

/// <summary>SqliteFavoriteRepository 集成测试。</summary>
public sealed class SqliteFavoriteRepositoryTests : IDisposable
{
    private readonly string _databasePath;
    private readonly SqliteDatabaseInitializer _initializer;
    private readonly SqliteMediaItemRepository _mediaItems;
    private readonly SqliteFavoriteRepository _favorites;
    private readonly DateTimeOffset _fixedTime = new(2026, 9, 9, 12, 0, 0, TimeSpan.Zero);

    /// <summary>创建临时数据库并完成迁移。</summary>
    public SqliteFavoriteRepositoryTests()
    {
        _databasePath = Path.Combine(
            Path.GetTempPath(),
            "ZhaiPhotos.Tests",
            $"{Guid.NewGuid():N}.db");

        _initializer = new SqliteDatabaseInitializer(_databasePath);
        _initializer.Initialize();
        _mediaItems = new SqliteMediaItemRepository(_initializer.ConnectionString);
        _favorites = new SqliteFavoriteRepository(_initializer.ConnectionString);
    }

    /// <summary>删除临时数据库及其 WAL 附属文件。</summary>
    public void Dispose()
    {
        SqliteConnection.ClearAllPools();

        foreach (var suffix in new[] { string.Empty, "-wal", "-shm" })
        {
            var file = _databasePath + suffix;
            if (File.Exists(file))
            {
                File.Delete(file);
            }
        }
    }

    [Fact]
    public async Task SetFavoriteAsync_收藏后条目查询带收藏态_取消后清除()    {
        await _mediaItems.UpsertBatchAsync([CreateItem("D:\\Lib\\a.jpg", "hash-a")]);

        await _favorites.SetFavoriteAsync(["hash-a"], true);
        Assert.True(await _favorites.IsFavoriteAsync("hash-a"));

        var favorited = await _mediaItems.QueryAsync(new MediaQuery { IsFavorite = true });
        Assert.Single(favorited);
        Assert.True(favorited[0].IsFavorite);

        await _favorites.SetFavoriteAsync(["hash-a"], false);
        Assert.False(await _favorites.IsFavoriteAsync("hash-a"));
        Assert.False((await _mediaItems.QueryAsync(new MediaQuery()))[0].IsFavorite);
    }

    [Fact]
    public async Task GetAllFavoriteHashesAsync_返回全部收藏指纹含缺失收藏()
    {
        await _mediaItems.UpsertBatchAsync([
            CreateItem("D:\\Lib\\a.jpg", "hash-a"),
            CreateItem("D:\\Lib\\b.jpg", "hash-b")
        ]);
        await _favorites.SetFavoriteAsync(["hash-a", "hash-b"], true);
        await _mediaItems.DeleteByPathsAsync(["D:\\Lib\\b.jpg"]);

        var hashes = await _favorites.GetAllFavoriteHashesAsync();

        Assert.Equal(["hash-a", "hash-b"], hashes.OrderBy(hash => hash).ToArray());
    }

    [Fact]
    public async Task 删除索引条目_收藏保留并查询为缺失条目()
    {
        await _mediaItems.UpsertBatchAsync([CreateItem("D:\\Lib\\a.jpg", "hash-a")]);
        await _favorites.SetFavoriteAsync(["hash-a"], true);

        var id = (await _mediaItems.QueryAsync(new MediaQuery())).Single().Id;
        await _mediaItems.DeleteByIdsAsync([id]);

        Assert.True(await _favorites.IsFavoriteAsync("hash-a"));

        var entries = await _favorites.QueryAsync(new FavoriteQuery { Take = 10 });
        var entry = Assert.Single(entries);
        Assert.True(entry.IsMissing);
        Assert.Equal(0, entry.Item.Id);
        Assert.Equal("a.jpg", entry.Item.FileName);
        Assert.Equal("D:\\Lib\\a.jpg", entry.Item.Path);
        Assert.Equal(MediaKind.Image, entry.Item.Kind);
        Assert.Equal("hash-a", entry.Item.ContentHash);
    }

    [Fact]
    public async Task 删除索引条目后_相同内容重新索引到新目录_自动重新关联()
    {
        await _mediaItems.UpsertBatchAsync([CreateItem("D:\\downloads\\a.jpg", "hash-a")]);
        await _favorites.SetFavoriteAsync(["hash-a"], true);

        var oldId = (await _mediaItems.QueryAsync(new MediaQuery())).Single().Id;
        await _mediaItems.DeleteByPathsAsync(["D:\\downloads\\a.jpg"]);
        Assert.True((await _favorites.QueryAsync(new FavoriteQuery { Take = 10 })).Single().IsMissing);

        // 相同内容迁移到新目录并重新索引：同一内容指纹与收藏表自动匹配。
        await _mediaItems.UpsertBatchAsync([CreateItem("E:\\photos\\20201010\\renamed.jpg", "hash-a")]);

        var entry = (await _favorites.QueryAsync(new FavoriteQuery { Take = 10 })).Single();
        Assert.False(entry.IsMissing);
        Assert.Equal("E:\\photos\\20201010\\renamed.jpg", entry.Item.Path);
        Assert.NotEqual(oldId, entry.Item.Id);
        Assert.True(entry.Item.IsFavorite);
    }

    [Fact]
    public async Task 同一内容多份拷贝_收藏视图只返回一条且取最新索引行()
    {
        await _mediaItems.UpsertBatchAsync([
            CreateItem("D:\\Lib\\a.jpg", "hash-a", modified: _fixedTime),
            CreateItem("E:\\Lib\\a-copy.jpg", "hash-a", modified: _fixedTime.AddHours(1))
        ]);

        await _favorites.SetFavoriteAsync(["hash-a"], true);

        var entries = await _favorites.QueryAsync(new FavoriteQuery { Take = 10 });
        var entry = Assert.Single(entries);
        Assert.False(entry.IsMissing);
        Assert.Equal("E:\\Lib\\a-copy.jpg", entry.Item.Path);
        Assert.Equal(1, await _favorites.CountByQueryAsync(new FavoriteQuery()));
    }

    [Fact]
    public async Task QueryAsync_索引行缺宽高时_回退收藏快照尺寸()
    {
        await _mediaItems.UpsertBatchAsync([
            CreateItem("D:\\Lib\\a.jpg", "hash-a") with { Width = 1600, Height = 900 }
        ]);
        await _favorites.SetFavoriteAsync(["hash-a"], true);

        using (var connection = new SqliteConnection(_initializer.ConnectionString))
        {
            await connection.OpenAsync();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE media_items SET width = NULL, height = NULL WHERE content_hash = 'hash-a';";
            await command.ExecuteNonQueryAsync();
        }

        var entry = Assert.Single(await _favorites.QueryAsync(new FavoriteQuery { Take = 10 }));

        Assert.False(entry.IsMissing);
        Assert.Equal(1600, entry.Item.Width);
        Assert.Equal(900, entry.Item.Height);
    }

    [Fact]
    public async Task 缺失收藏_按快照类型参与筛选与排序()
    {
        await _mediaItems.UpsertBatchAsync([
            CreateItem("D:\\Lib\\a.jpg", "hash-a", MediaKind.Image),
            CreateItem("D:\\Lib\\b.mp4", "hash-b", MediaKind.Video)
        ]);

        await _favorites.SetFavoriteAsync(["hash-a", "hash-b"], true);
        await _mediaItems.DeleteByPathsAsync(["D:\\Lib\\a.jpg", "D:\\Lib\\b.mp4"]);

        Assert.Equal(2, await _favorites.CountByQueryAsync(new FavoriteQuery()));
        Assert.Equal(1, await _favorites.CountByQueryAsync(new FavoriteQuery { Kind = MediaKind.Video }));

        var videos = await _favorites.QueryAsync(new FavoriteQuery { Kind = MediaKind.Video, Take = 10 });
        var video = Assert.Single(videos);
        Assert.True(video.IsMissing);
        Assert.Equal("b.mp4", video.Item.FileName);
    }

    [Fact]
    public async Task 收藏视图_按分组与未分组筛选()
    {
        var groups = new SqliteFavoriteGroupRepository(_initializer.ConnectionString);
        await _mediaItems.UpsertBatchAsync([
            CreateItem("D:\\Lib\\a.jpg", "hash-a"),
            CreateItem("D:\\Lib\\b.jpg", "hash-b")
        ]);
        await _favorites.SetFavoriteAsync(["hash-a", "hash-b"], true);

        var group = await groups.AddAsync("旅行");
        await groups.SetMembershipAsync(group.Id, ["hash-a"], isMember: true);

        Assert.Single(await _favorites.QueryAsync(new FavoriteQuery { FavoriteGroupId = group.Id }));
        var ungrouped = await _favorites.QueryAsync(new FavoriteQuery { OnlyUngrouped = true });
        Assert.Single(ungrouped);
        Assert.Equal("b.jpg", ungrouped[0].Item.FileName);
    }

    [Fact]
    public async Task GetContentHashesByQuickHashesAsync_按采样指纹返回收藏全量指纹()
    {
        await _mediaItems.UpsertBatchAsync([
            CreateItem("D:\\Lib\\a.jpg", "hash-a") with { QuickHash = "quick-a" },
            CreateItem("D:\\Lib\\b.jpg", "hash-b") with { QuickHash = "quick-b" }
        ]);
        await _favorites.SetFavoriteAsync(["hash-a"], true);

        var candidates = await _favorites.GetContentHashesByQuickHashesAsync(["quick-a", "quick-b"]);

        var candidate = Assert.Single(candidates);
        Assert.Equal("quick-a", candidate.QuickHash);
        Assert.Equal("hash-a", candidate.ContentHash);
    }

    [Fact]
    public async Task FillMissingQuickHashesAsync_缺失收藏按最后路径补采样指纹()
    {
        var directory = Path.Combine(Path.GetTempPath(), "ZhaiPhotos.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "a.jpg");
        await File.WriteAllTextAsync(path, "quick-fill-content");

        try
        {
            await _mediaItems.UpsertBatchAsync([CreateItem(path, "hash-a")]);
            await _favorites.SetFavoriteAsync(["hash-a"], true);

            // 清空索引记录，模拟收藏缺少采样指纹且关联条目已缺失的场景。
            var id = (await _mediaItems.QueryAsync(new MediaQuery { Take = 10 })).Single().Id;
            await _mediaItems.DeleteByIdsAsync([id]);

            var filled = await _favorites.FillMissingQuickHashesAsync(MediaContentHasher.TryComputeQuickHash);

            Assert.Equal(1, filled);
            var expectedQuick = MediaContentHasher.TryComputeQuickHash(path);
            Assert.NotNull(expectedQuick);
            var candidate = Assert.Single(
                await _favorites.GetContentHashesByQuickHashesAsync([expectedQuick!]));
            Assert.Equal("hash-a", candidate.ContentHash);

            // 幂等：再次调用无缺失项可补。
            Assert.Equal(0, await _favorites.FillMissingQuickHashesAsync(MediaContentHasher.TryComputeQuickHash));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task MigrateLegacyFavoritesAsync_迁移旧收藏与分组并删除旧表()
    {
        var directory = Path.Combine(Path.GetTempPath(), "ZhaiPhotos.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);

        var pathA = Path.Combine(directory, "a.jpg");
        var pathB = Path.Combine(directory, "b.jpg");
        await File.WriteAllTextAsync(pathA, "content-a");
        await File.WriteAllTextAsync(pathB, "content-b");

        try
        {
            await _mediaItems.UpsertBatchAsync([CreateItem(pathA), CreateItem(pathB)]);

            var ids = (await _mediaItems.QueryAsync(new MediaQuery { Take = 10 }))
                .ToDictionary(item => item.Path, item => item.Id);

            const string groupName = "旅行";

            using (var connection = new SqliteConnection(_initializer.ConnectionString))
            {
                await connection.OpenAsync();

                using var markLegacy = connection.CreateCommand();
                markLegacy.CommandText =
                    "UPDATE media_items SET is_favorite = 1 WHERE id = @a OR id = @b;";
                markLegacy.Parameters.AddWithValue("@a", ids[pathA]);
                markLegacy.Parameters.AddWithValue("@b", ids[pathB]);
                await markLegacy.ExecuteNonQueryAsync();

                using var insertGroup = connection.CreateCommand();
                insertGroup.CommandText =
                    "INSERT INTO favorite_groups (name, sort_order, created_utc) VALUES (@name, 1, @now) RETURNING id;";
                insertGroup.Parameters.AddWithValue("@name", groupName);
                insertGroup.Parameters.AddWithValue("@now", _fixedTime.ToString("O", CultureInfo.InvariantCulture));
                var groupId = Convert.ToInt64(await insertGroup.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
                var addedUtc = _fixedTime.ToString("O", CultureInfo.InvariantCulture);

                using var insertLegacy = connection.CreateCommand();
                insertLegacy.CommandText =
                    "INSERT INTO legacy_favorite_group_items (media_id, group_id, added_utc) VALUES (@media, @group, @added);";
                insertLegacy.Parameters.AddWithValue("@media", ids[pathA]);
                insertLegacy.Parameters.AddWithValue("@group", groupId);
                insertLegacy.Parameters.AddWithValue("@added", addedUtc);
                await insertLegacy.ExecuteNonQueryAsync();
            }

            var migrated = await _favorites.MigrateLegacyFavoritesAsync(MediaContentHasher.TryComputeHash);

            Assert.Equal(2, migrated);

        var entries = await _favorites.QueryAsync(new FavoriteQuery { Take = 10 });
        Assert.Collection(
            entries,
            entry => Assert.False(entry.IsMissing),
            entry => Assert.False(entry.IsMissing));
        Assert.All(entries, entry => Assert.False(string.IsNullOrWhiteSpace(entry.Item.ContentHash)));
            var expectedHashA = MediaContentHasher.TryComputeHash(pathA);
            Assert.NotNull(expectedHashA);
            Assert.True(await _favorites.IsFavoriteAsync(expectedHashA!));

            var groups = new SqliteFavoriteGroupRepository(_initializer.ConnectionString);
            var groupByHash = await groups.GetGroupIdsByHashesAsync([expectedHashA!]);
            Assert.Single(groupByHash[expectedHashA!]);

            using (var connection = new SqliteConnection(_initializer.ConnectionString))
            {
                await connection.OpenAsync();

                using var check = connection.CreateCommand();
                check.CommandText =
                    "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'legacy_favorite_group_items';";
                Assert.Equal(0L, Convert.ToInt64(await check.ExecuteScalarAsync(), CultureInfo.InvariantCulture));

                using var favoriteFlag = connection.CreateCommand();
                favoriteFlag.CommandText = "SELECT COUNT(*) FROM media_items WHERE is_favorite = 1;";
                Assert.Equal(0L, Convert.ToInt64(await favoriteFlag.ExecuteScalarAsync(), CultureInfo.InvariantCulture));
            }

            // 幂等：旧表已删除，再次调用不再迁移。
            Assert.Equal(0, await _favorites.MigrateLegacyFavoritesAsync(MediaContentHasher.TryComputeHash));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    private MediaItem CreateItem(
        string path,
        string? contentHash = null,
        MediaKind kind = MediaKind.Image,
        DateTimeOffset? modified = null)
    {
        var fileName = Path.GetFileName(path);

        return new MediaItem
        {
            Path = path,
            FileName = fileName,
            Directory = Path.GetDirectoryName(path) ?? string.Empty,
            Kind = kind,
            FileSize = 1024,
            CreatedUtc = _fixedTime,
            ModifiedUtc = modified ?? _fixedTime,
            IndexedUtc = _fixedTime,
            TakenUtc = _fixedTime,
            ContentHash = contentHash
        };
    }
}
