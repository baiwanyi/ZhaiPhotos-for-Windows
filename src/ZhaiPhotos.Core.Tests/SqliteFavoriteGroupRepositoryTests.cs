/**
 * 收藏分组仓储的集成测试。
 * 职责：针对真实 SQLite 文件验证分组的增删改名、按内容指纹的成员关系写入与「未分组」查询语义。
 * 复用约定：每个用例在临时目录创建独立数据库并在结束时清理；
 *          媒体条目一律经 SqliteMediaItemRepository 写入，收藏经 SqliteFavoriteRepository 写入。
 * 关键约束：必须保留「入组即置收藏」「取消收藏后不再出现在分组查询里」
 *          「删索引条目后收藏与分组归属保留为缺失」三条用例——它们守护的是收藏与索引解耦的契约。
 */

using Microsoft.Data.Sqlite;
using ZhaiPhotos.Core.Models;
using ZhaiPhotos.Data.Repositories;
using ZhaiPhotos.Data.Sqlite;
using Xunit;

namespace ZhaiPhotos.Core.Tests;

/// <summary>SqliteFavoriteGroupRepository 集成测试。</summary>
public sealed class SqliteFavoriteGroupRepositoryTests : IDisposable
{
    private readonly string _databasePath;
    private readonly SqliteDatabaseInitializer _initializer;
    private readonly SqliteMediaItemRepository _mediaItems;
    private readonly SqliteFavoriteRepository _favorites;
    private readonly SqliteFavoriteGroupRepository _groups;
    private readonly DateTimeOffset _fixedTime = new(2026, 9, 9, 12, 0, 0, TimeSpan.Zero);

    /// <summary>创建临时数据库并完成迁移。</summary>
    public SqliteFavoriteGroupRepositoryTests()
    {
        _databasePath = Path.Combine(
            Path.GetTempPath(),
            "ZhaiPhotos.Tests",
            $"{Guid.NewGuid():N}.db");

        _initializer = new SqliteDatabaseInitializer(_databasePath);
        _initializer.Initialize();
        _mediaItems = new SqliteMediaItemRepository(_initializer.ConnectionString);
        _favorites = new SqliteFavoriteRepository(_initializer.ConnectionString);
        _groups = new SqliteFavoriteGroupRepository(_initializer.ConnectionString);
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
    public async Task AddAsync_新建分组_名称与排序写入()
    {
        var group = await _groups.AddAsync("旅行");

        Assert.True(group.Id > 0);
        Assert.Equal("旅行", group.Name);
        Assert.Equal(0, group.ItemCount);

        var all = await _groups.GetAllAsync();
        Assert.Single(all);
    }

    [Fact]
    public async Task AddAsync_重名_返回既有分组而非新建()
    {
        var first = await _groups.AddAsync("家人");
        var second = await _groups.AddAsync("家人");

        Assert.Equal(first.Id, second.Id);
        Assert.Single(await _groups.GetAllAsync());
    }

    [Fact]
    public async Task RenameAsync_改名_名称更新()
    {
        var group = await _groups.AddAsync("旧名");

        await _groups.RenameAsync(group.Id, "新名");

        var renamed = (await _groups.GetAllAsync()).Single();
        Assert.Equal("新名", renamed.Name);
    }

    [Fact]
    public async Task SetMembershipAsync_加入分组_同时置为收藏()
    {
        var hashes = await SeedItemsAsync(2);
        var group = await _groups.AddAsync("旅行");

        await _groups.SetMembershipAsync(group.Id, hashes, isMember: true);

        // 入组隐含收藏：收藏表按内容指纹写入后分组查询才能命中。
        var inGroup = await _mediaItems.QueryAsync(new MediaQuery
        {
            FavoriteGroupId = group.Id,
            Take = 10
        });

        Assert.Equal(2, inGroup.Count);
        Assert.All(inGroup, item => Assert.True(item.IsFavorite));
    }

    [Fact]
    public async Task SetMembershipAsync_重复入组_幂等不报错()
    {
        var hashes = await SeedItemsAsync(1);
        var group = await _groups.AddAsync("旅行");

        await _groups.SetMembershipAsync(group.Id, hashes, isMember: true);
        await _groups.SetMembershipAsync(group.Id, hashes, isMember: true);

        Assert.Equal(1, (await _groups.GetAllAsync()).Single().ItemCount);
    }

    [Fact]
    public async Task SetMembershipAsync_移出分组_保留收藏状态()
    {
        var hashes = await SeedItemsAsync(1);
        var group = await _groups.AddAsync("旅行");

        await _groups.SetMembershipAsync(group.Id, hashes, isMember: true);
        await _groups.SetMembershipAsync(group.Id, hashes, isMember: false);

        Assert.True(await _favorites.IsFavoriteAsync(hashes[0]));

        Assert.Empty(await _mediaItems.QueryAsync(new MediaQuery
        {
            FavoriteGroupId = group.Id,
            Take = 10
        }));
    }

    [Fact]
    public async Task QueryAsync_未分组_只取已收藏且无归属的条目()
    {
        var hashes = await SeedItemsAsync(3);
        var group = await _groups.AddAsync("旅行");

        await _groups.SetMembershipAsync(group.Id, [hashes[0]], isMember: true);

        var ungrouped = await _mediaItems.QueryAsync(new MediaQuery
        {
            IsFavorite = true,
            OnlyUngrouped = true,
            Take = 10
        });

        // 只有已加入分组的那条属于「已分组」，其余两条未收藏，故未分组查询应为空。
        Assert.Empty(ungrouped);

        await _favorites.SetFavoriteAsync([hashes[1]], true);

        var afterSecondFavorite = await _mediaItems.QueryAsync(new MediaQuery
        {
            IsFavorite = true,
            OnlyUngrouped = true,
            Take = 10
        });

        Assert.Single(afterSecondFavorite);
        Assert.Equal(hashes[1], afterSecondFavorite[0].ContentHash);
    }

    [Fact]
    public async Task ClearMembershipAsync_清除归属_条目回到未分组()
    {
        var hashes = await SeedItemsAsync(2);
        var group = await _groups.AddAsync("旅行");

        await _groups.SetMembershipAsync(group.Id, hashes, isMember: true);
        await _groups.ClearMembershipAsync(hashes);

        Assert.Empty(await _mediaItems.QueryAsync(new MediaQuery
        {
            FavoriteGroupId = group.Id,
            Take = 10
        }));
    }

    [Fact]
    public async Task DeleteAsync_删除分组_条目保留收藏并回到未分组()
    {
        var hashes = await SeedItemsAsync(1);
        var group = await _groups.AddAsync("旅行");

        await _groups.SetMembershipAsync(group.Id, hashes, isMember: true);
        await _groups.DeleteAsync(group.Id);

        Assert.Empty(await _groups.GetAllAsync());

        var ungrouped = await _mediaItems.QueryAsync(new MediaQuery
        {
            IsFavorite = true,
            OnlyUngrouped = true,
            Take = 10
        });

        Assert.Single(ungrouped);
        Assert.Equal(hashes[0], ungrouped[0].ContentHash);
    }

    [Fact]
    public async Task DeleteByIdsAsync_删除条目_收藏与分组关联保留为缺失收藏()
    {
        var hashes = await SeedItemsAsync(1);
        var group = await _groups.AddAsync("旅行");

        await _groups.SetMembershipAsync(group.Id, hashes, isMember: true);

        var ids = (await _mediaItems.QueryAsync(new MediaQuery { Take = 10 })).Select(item => item.Id).ToList();
        await _mediaItems.DeleteByIdsAsync(ids);

        // 收藏与分组归属按内容指纹独立存在，索引行删除后分组关联保留，收藏视图显示为缺失条目。
        Assert.Equal(1, await CountLinksAsync());

        var entries = await _favorites.QueryAsync(new FavoriteQuery
        {
            FavoriteGroupId = group.Id,
            Take = 10
        });

        Assert.Single(entries);
        Assert.True(entries[0].IsMissing);
        Assert.Equal(hashes[0], entries[0].Item.ContentHash);
    }

    [Fact]
    public async Task GetGroupIdsByHashesAsync_按内容指纹反查_返回所属分组()
    {
        var hashes = await SeedItemsAsync(2);
        var first = await _groups.AddAsync("旅行");
        var second = await _groups.AddAsync("家人");

        await _groups.SetMembershipAsync(first.Id, [hashes[0]], isMember: true);
        await _groups.SetMembershipAsync(second.Id, [hashes[0]], isMember: true);

        var byHash = await _groups.GetGroupIdsByHashesAsync(hashes);

        Assert.Equal(2, byHash[hashes[0]].Count);
        Assert.Contains(first.Id, byHash[hashes[0]]);
        Assert.Contains(second.Id, byHash[hashes[0]]);
        Assert.False(byHash.ContainsKey(hashes[1]));
    }

    [Fact]
    public async Task GetAllAsync_成员计数_不含已取消收藏的条目()
    {
        var hashes = await SeedItemsAsync(2);
        var group = await _groups.AddAsync("旅行");

        await _groups.SetMembershipAsync(group.Id, hashes, isMember: true);
        Assert.Equal(2, (await _groups.GetAllAsync()).Single().ItemCount);

        await _favorites.SetFavoriteAsync([hashes[0]], false);

        Assert.Equal(1, (await _groups.GetAllAsync()).Single().ItemCount);
    }

    /// <summary>写入若干媒体条目并返回其内容指纹集合。</summary>
    /// <param name="count">条数。</param>
    private async Task<List<string>> SeedItemsAsync(int count)
    {
        List<MediaItem> items = [];
        List<string> hashes = [];

        for (var i = 0; i < count; i++)
        {
            var path = $"D:\\Lib\\favorite-{i}.jpg";
            var hash = $"hash-{i}";
            hashes.Add(hash);

            items.Add(new MediaItem
            {
                Path = path,
                FileName = Path.GetFileName(path),
                Directory = Path.GetDirectoryName(path) ?? string.Empty,
                Kind = MediaKind.Image,
                FileSize = 1024,
                CreatedUtc = _fixedTime,
                ModifiedUtc = _fixedTime,
                IndexedUtc = _fixedTime,
                TakenUtc = _fixedTime,
                ContentHash = hash
            });
        }

        await _mediaItems.UpsertBatchAsync(items);
        return hashes;
    }

    /// <summary>统计分组关联表行数。</summary>
    private async Task<int> CountLinksAsync()
    {
        using var connection = new SqliteConnection(_initializer.ConnectionString);
        await connection.OpenAsync();

        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM favorite_group_items;";

        return Convert.ToInt32(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }
}
