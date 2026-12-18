/**
 * 收藏分组的 SQLite 仓储实现。
 * 职责：实现分组的增删改名、收藏与分组归属的批量写入与清理，以及按内容指纹反查所属分组。
 * 复用约定：全部使用参数化查询，IN 子句的参数名由序号生成、不含外部数据；
 *          每次操作独立连接并依赖连接池，批量写落在单个事务内；
 *          时间以 ISO8601 往返格式文本存取，时间源可注入以便测试。
 * 关键约束：加入分组必须确保该内容指纹已在收藏表中（同事务从索引行快照写入），否则分组查询查不到成员；
 *          移出分组不动收藏状态，收藏语义与分组语义相互独立；
 *          关联行只以内容指纹为键，删除媒体索引行不影响分组归属；
 *          关联行清理不依赖数据库级联（外键开关是连接级的），由本仓储与收藏仓储各自显式删除。
 */

using Microsoft.Data.Sqlite;
using ZhaiPhotos.Core.Abstractions;
using ZhaiPhotos.Core.Models;
using ZhaiPhotos.Core.Utilities;
using ZhaiPhotos.Data.Sqlite;

namespace ZhaiPhotos.Data.Repositories;

/// <summary>收藏分组的 SQLite 仓储。</summary>
public sealed class SqliteFavoriteGroupRepository : IFavoriteGroupRepository
{
    private const int MaxItemsPerBatch = 400;

    private const string SelectColumns = """
        SELECT g.id,
               g.name,
               g.sort_order,
               (SELECT COUNT(*)
                  FROM favorite_group_items AS i
                 WHERE i.group_id = g.id) AS item_count
        FROM favorite_groups AS g
        """;

    private readonly string _connectionString;
    private readonly TimeProvider _timeProvider;

    /// <summary>初始化仓储。</summary>
    /// <param name="connectionString">数据库连接字符串。</param>
    /// <param name="timeProvider">时间提供器；为空时使用系统时间。</param>
    public SqliteFavoriteGroupRepository(string connectionString, TimeProvider? timeProvider = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

        _connectionString = connectionString;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<FavoriteGroup>> GetAllAsync(
        CancellationToken cancellationToken = default)
    {
        using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        using var command = connection.CreateCommand();
        command.CommandText = $"{SelectColumns} ORDER BY g.sort_order, g.name;";

        var groups = new List<FavoriteGroup>();
        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            groups.Add(MapGroup(reader));
        }

        return groups;
    }

    /// <inheritdoc />
    public async Task<FavoriteGroup> AddAsync(
        string name,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        using var command = connection.CreateCommand();

        // 原子幂等写入：ON CONFLICT 保留既有行并返回，消除「先查后插」的并发 UNIQUE 异常。
        command.CommandText = """
            INSERT INTO favorite_groups (name, sort_order, created_utc)
            VALUES (@name, (SELECT COALESCE(MAX(sort_order), 0) + 1 FROM favorite_groups), @created_utc)
            ON CONFLICT(name) DO UPDATE SET name = excluded.name
            RETURNING id, name, sort_order, 0;
            """;

        command.Parameters.AddWithValue("@name", name.Trim());
        command.Parameters.AddWithValue("@created_utc", FormatUtc(_timeProvider.GetUtcNow()));

        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException($"收藏分组写入失败：{name}");
        }

        return MapGroup(reader);
    }

    /// <inheritdoc />
    public async Task RenameAsync(
        long id,
        string name,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE favorite_groups SET name = @name WHERE id = @id;";
        command.Parameters.AddWithValue("@name", name.Trim());
        command.Parameters.AddWithValue("@id", id);

        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task DeleteAsync(long id, CancellationToken cancellationToken = default)
    {
        using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        using var transaction = (SqliteTransaction)await connection
            .BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);

        // 显式删除分组关联，不依赖连接级外键开关；收藏记录本身保持不变。
        using var linkCommand = connection.CreateCommand();
        linkCommand.Transaction = transaction;
        linkCommand.CommandText = "DELETE FROM favorite_group_items WHERE group_id = @id;";
        linkCommand.Parameters.AddWithValue("@id", id);
        await linkCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "DELETE FROM favorite_groups WHERE id = @id;";
        command.Parameters.AddWithValue("@id", id);

        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task SetMembershipAsync(
        long groupId,
        IReadOnlyList<string> contentHashes,
        bool isMember,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(contentHashes);

        var hashes = NormalizeHashes(contentHashes);

        if (hashes.Count == 0)
        {
            return;
        }

        using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        using var transaction = (SqliteTransaction)await connection
            .BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);

        var nowUtc = FormatUtc(_timeProvider.GetUtcNow());

        // 入组隐含收藏：先从索引行按指纹快照写入收藏表，再建立归属，否则分组查询会查不到成员。
        if (isMember)
        {
            using var ensureFavorite = connection.CreateCommand();
            ensureFavorite.Transaction = transaction;
            ensureFavorite.CommandText = """
                INSERT OR IGNORE INTO favorites (
                    content_hash, created_utc, file_name, last_path, kind, file_size,
                    width, height, taken_utc)
                SELECT m.content_hash, @now, m.file_name, m.path, m.kind, m.file_size,
                       m.width, m.height, m.taken_utc
                FROM media_items AS m
                WHERE m.id = (
                    SELECT m2.id FROM media_items AS m2
                    WHERE m2.content_hash = @hash AND m2.deleted_utc IS NULL
                    ORDER BY m2.modified_utc DESC, m2.id DESC
                    LIMIT 1);
                """;
            var hashParam = ensureFavorite.Parameters.Add("@hash", SqliteType.Text);
            ensureFavorite.Parameters.AddWithValue("@now", nowUtc);

            foreach (var hash in hashes)
            {
                hashParam.Value = hash;
                await ensureFavorite.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        foreach (var chunk in hashes.Chunk(MaxItemsPerBatch))
        {
            var names = SqliteInClause.Build(chunk.Length);

            using var command = connection.CreateCommand();
            command.Transaction = transaction;

            if (isMember)
            {
                // OR IGNORE：重复入组是幂等操作，主键冲突不是错误，无需先查后写。
                command.CommandText =
                    $"INSERT OR IGNORE INTO favorite_group_items (content_hash, group_id, added_utc) "
                    + $"SELECT content_hash, @group_id, @added_utc FROM favorites WHERE content_hash IN ({names});";
            }
            else
            {
                command.CommandText =
                    $"DELETE FROM favorite_group_items WHERE group_id = @group_id AND content_hash IN ({names});";
            }

            command.Parameters.AddWithValue("@group_id", groupId);
            command.Parameters.AddWithValue("@added_utc", nowUtc);
            SqliteInClause.Bind(command.Parameters, chunk);

            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task ClearMembershipAsync(
        IReadOnlyList<string> contentHashes,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(contentHashes);

        var hashes = NormalizeHashes(contentHashes);

        if (hashes.Count == 0)
        {
            return;
        }

        using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        using var transaction = (SqliteTransaction)await connection
            .BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);

        foreach (var chunk in hashes.Chunk(MaxItemsPerBatch))
        {
            var names = SqliteInClause.Build(chunk.Length);

            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = $"DELETE FROM favorite_group_items WHERE content_hash IN ({names});";
            SqliteInClause.Bind(command.Parameters, chunk);

            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<string, IReadOnlyList<long>>> GetGroupIdsByHashesAsync(
        IReadOnlyList<string> contentHashes,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(contentHashes);

        var accumulator = new Dictionary<string, List<long>>(StringComparer.OrdinalIgnoreCase);
        var hashes = NormalizeHashes(contentHashes);

        if (hashes.Count == 0)
        {
            return new Dictionary<string, IReadOnlyList<long>>();
        }

        using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        foreach (var chunk in hashes.Chunk(MaxItemsPerBatch))
        {
            var names = SqliteInClause.Build(chunk.Length);

            using var command = connection.CreateCommand();
            command.CommandText =
                $"SELECT content_hash, group_id FROM favorite_group_items WHERE content_hash IN ({names});";
            SqliteInClause.Bind(command.Parameters, chunk);

            using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var contentHash = reader.GetString(0);
                var groupId = reader.GetInt64(1);

                if (!accumulator.TryGetValue(contentHash, out var list))
                {
                    list = [];
                    accumulator[contentHash] = list;
                }

                list.Add(groupId);
            }
        }

        // 调用方按 TryGetValue 判空即可得到「无归属」语义，未登记的指纹不必补空集合。
        return accumulator.ToDictionary(
            pair => pair.Key,
            pair => (IReadOnlyList<long>)pair.Value,
            StringComparer.OrdinalIgnoreCase);
    }

    private static List<string> NormalizeHashes(IReadOnlyList<string> contentHashes) =>
        contentHashes
            .Where(hash => !string.IsNullOrWhiteSpace(hash))
            .Select(hash => hash.Trim().ToLowerInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static FavoriteGroup MapGroup(SqliteDataReader reader) => new()
    {
        Id = reader.GetInt64(0),
        Name = reader.GetString(1),
        SortOrder = reader.GetInt32(2),
        ItemCount = reader.GetInt32(3)
    };

    private static string FormatUtc(DateTimeOffset value) => IsoUtc.Format(value);
}
