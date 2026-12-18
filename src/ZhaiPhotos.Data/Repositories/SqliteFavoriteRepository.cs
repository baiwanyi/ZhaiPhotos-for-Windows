/**
 * 独立收藏的 SQLite 仓储实现。
 * 职责：实现按内容指纹的收藏增删、收藏视图查询（含无法关联到索引行的缺失条目）与旧收藏数据迁移。
 * 复用约定：全部使用参数化查询与序号生成的 IN 参数名；时间以 ISO8601 往返格式文本存取；
 *          收藏身份为 media_items.content_hash，条目展示快照取自收藏时的索引行；
 *          收藏视图通过 LEFT JOIN 取同指纹最新索引行，关联不到即标记缺失。
 * 关键约束：同一内容多副本在查询中只取最新一行，避免收藏视图重复；
 *          取消收藏必须显式清除分组关联（不依赖连接级外键开关）；
 *          收藏行与分组关联不随索引行删除而清理，索引删除只影响查询能否关联到展示信息。
 */

using System.Globalization;
using System.IO;
using Microsoft.Data.Sqlite;
using ZhaiPhotos.Core.Abstractions;
using ZhaiPhotos.Core.Models;
using ZhaiPhotos.Core.Services;
using ZhaiPhotos.Core.Utilities;
using ZhaiPhotos.Data.Sqlite;

namespace ZhaiPhotos.Data.Repositories;

/// <summary>独立收藏的 SQLite 仓储。</summary>
public sealed class SqliteFavoriteRepository : IFavoriteRepository
{
    private const int MaxItemsPerBatch = 400;

    private const string FromClause = """
        FROM favorites AS f
        LEFT JOIN media_items AS m ON m.id = (
            SELECT m2.id FROM media_items AS m2
            WHERE m2.content_hash = f.content_hash AND m2.deleted_utc IS NULL
            ORDER BY m2.modified_utc DESC, m2.id DESC
            LIMIT 1)
        """;

    private const string SelectColumns = """
        SELECT f.content_hash, f.created_utc, f.file_name, f.last_path, f.kind, f.file_size,
               f.width, f.height, f.taken_utc,
               m.id, m.path, m.file_name, m.directory, m.kind, m.file_size,
               m.created_utc, m.modified_utc, m.indexed_utc, m.taken_utc,
               m.width, m.height, m.duration_ms, m.rating, m.random_rank
        """;

    private readonly string _connectionString;
    private readonly TimeProvider _timeProvider;

    /// <summary>初始化仓储。</summary>
    /// <param name="connectionString">数据库连接字符串。</param>
    /// <param name="timeProvider">时间提供器；为空时使用系统时间。</param>
    public SqliteFavoriteRepository(string connectionString, TimeProvider? timeProvider = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

        _connectionString = connectionString;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public async Task SetFavoriteAsync(
        IReadOnlyList<string> contentHashes,
        bool isFavorite,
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

        if (isFavorite)
        {
            var nowUtc = FormatUtc(_timeProvider.GetUtcNow());

            // 收藏即刷新展示快照：缺失条目不参与再次收藏，冲突时只更新已有收藏的快照。
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO favorites (
                    content_hash, created_utc, file_name, last_path, kind, file_size,
                    width, height, taken_utc, quick_hash)
                SELECT @hash, @now, m.file_name, m.path, m.kind, m.file_size,
                       m.width, m.height, m.taken_utc, m.quick_hash
                FROM media_items AS m
                WHERE m.id = (
                    SELECT m2.id FROM media_items AS m2
                    WHERE m2.content_hash = @hash AND m2.deleted_utc IS NULL
                    ORDER BY m2.modified_utc DESC, m2.id DESC
                    LIMIT 1)
                ON CONFLICT(content_hash) DO UPDATE SET
                    file_name  = excluded.file_name,
                    last_path  = excluded.last_path,
                    kind       = excluded.kind,
                    file_size  = excluded.file_size,
                    width      = excluded.width,
                    height     = excluded.height,
                    taken_utc  = excluded.taken_utc,
                    quick_hash = COALESCE(excluded.quick_hash, favorites.quick_hash);
                """;

            var hashParam = command.Parameters.Add("@hash", SqliteType.Text);
            command.Parameters.AddWithValue("@now", nowUtc);

            foreach (var hash in hashes)
            {
                hashParam.Value = hash;
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        else
        {
            foreach (var chunk in hashes.Chunk(MaxItemsPerBatch))
            {
                var names = SqliteInClause.Build(chunk.Length);

                using var linkCommand = connection.CreateCommand();
                linkCommand.Transaction = transaction;
                linkCommand.CommandText =
                    $"DELETE FROM favorite_group_items WHERE content_hash IN ({names});";
                SqliteInClause.Bind(linkCommand.Parameters, chunk);
                await linkCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = $"DELETE FROM favorites WHERE content_hash IN ({names});";
                SqliteInClause.Bind(command.Parameters, chunk);
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<bool> IsFavoriteAsync(string contentHash, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(contentHash))
        {
            return false;
        }

        using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM favorites WHERE content_hash = @hash LIMIT 1;";
        command.Parameters.AddWithValue("@hash", contentHash);

        var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return result is not null;
    }

    /// <inheritdoc />
    public async Task<IReadOnlySet<string>> GetFavoriteHashesAsync(
        IReadOnlyList<string> contentHashes,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(contentHashes);

        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var hashes = NormalizeHashes(contentHashes);

        if (hashes.Count == 0)
        {
            return result;
        }

        using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        foreach (var chunk in hashes.Chunk(MaxItemsPerBatch))
        {
            var names = SqliteInClause.Build(chunk.Length);

            using var command = connection.CreateCommand();
            command.CommandText = $"SELECT content_hash FROM favorites WHERE content_hash IN ({names});";
            SqliteInClause.Bind(command.Parameters, chunk);

            using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                result.Add(reader.GetString(0));
            }
        }

        return result;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> GetAllFavoriteHashesAsync(
        CancellationToken cancellationToken = default)
    {
        using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        using var command = connection.CreateCommand();
        command.CommandText = "SELECT content_hash FROM favorites;";

        var result = new List<string>();
        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            result.Add(reader.GetString(0));
        }

        return result;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<(string QuickHash, string ContentHash)>> GetContentHashesByQuickHashesAsync(
        IReadOnlyList<string> quickHashes,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(quickHashes);

        var normalized = NormalizeHashes(quickHashes);
        var result = new List<(string QuickHash, string ContentHash)>();

        if (normalized.Count == 0)
        {
            return result;
        }

        using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        foreach (var chunk in normalized.Chunk(MaxItemsPerBatch))
        {
            var names = SqliteInClause.Build(chunk.Length);

            using var command = connection.CreateCommand();
            command.CommandText =
                $"SELECT DISTINCT quick_hash, content_hash FROM favorites WHERE quick_hash IN ({names});";
            SqliteInClause.Bind(command.Parameters, chunk);

            using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                result.Add((reader.GetString(0), reader.GetString(1)));
            }
        }

        return result;
    }

    /// <inheritdoc />
    public async Task<int> FillMissingQuickHashesAsync(
        Func<string, string?> quickHasher,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(quickHasher);

        using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        List<(string ContentHash, string LastPath)> missing = [];

        using (var select = connection.CreateCommand())
        {
            select.CommandText = "SELECT content_hash, last_path FROM favorites WHERE quick_hash IS NULL;";

            using var reader = await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                missing.Add((reader.GetString(0), reader.GetString(1)));
            }
        }

        if (missing.Count == 0)
        {
            return 0;
        }

        // 优先从关联的索引条目取采样指纹，避免无谓读文件；缺失收藏才回退读取最后已知路径。
        var indexedQuickHashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var chunk in missing
                     .Select(item => item.ContentHash)
                     .Distinct(StringComparer.OrdinalIgnoreCase)
                     .Chunk(MaxItemsPerBatch))
        {
            var names = SqliteInClause.Build(chunk.Length);

            using var command = connection.CreateCommand();
            command.CommandText =
                $"SELECT content_hash, quick_hash FROM media_items "
                + $"WHERE content_hash IN ({names}) AND quick_hash IS NOT NULL AND quick_hash <> '';";
            SqliteInClause.Bind(command.Parameters, chunk);

            using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                indexedQuickHashes.TryAdd(reader.GetString(0), reader.GetString(1));
            }
        }

        var resolved = new List<(string ContentHash, string QuickHash)>();

        foreach (var favorite in missing)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (indexedQuickHashes.TryGetValue(favorite.ContentHash, out var quickHash)
                && !string.IsNullOrWhiteSpace(quickHash))
            {
                resolved.Add((favorite.ContentHash, quickHash));
                continue;
            }

            var computed = await Task.Run(() => quickHasher(favorite.LastPath), cancellationToken)
                .ConfigureAwait(false);

            if (!string.IsNullOrWhiteSpace(computed))
            {
                resolved.Add((favorite.ContentHash, computed));
            }
        }

        if (resolved.Count == 0)
        {
            return 0;
        }

        using var transaction = (SqliteTransaction)await connection
            .BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);

        using var update = connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText =
            "UPDATE favorites SET quick_hash = @quick_hash WHERE content_hash = @content_hash AND quick_hash IS NULL;";
        var quickParam = update.Parameters.Add("@quick_hash", SqliteType.Text);
        var hashParam = update.Parameters.Add("@content_hash", SqliteType.Text);
        var updated = 0;

        foreach (var (contentHash, quickHash) in resolved)
        {
            quickParam.Value = quickHash;
            hashParam.Value = contentHash;
            updated += await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return updated;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<FavoriteEntry>> QueryAsync(
        FavoriteQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);

        var searchPattern = string.IsNullOrWhiteSpace(query.SearchText)
            ? null
            : $"%{EscapeLikePattern(query.SearchText.Trim())}%";

        using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        using var command = connection.CreateCommand();
        var where = BuildFilter(command.Parameters, query, searchPattern);
        var (orderColumn, orderDirection) = ResolveOrderClause(query);

        command.CommandText = $$"""
            {{SelectColumns}}
            {{FromClause}}
            WHERE {{where}}
            ORDER BY {{orderColumn}} {{orderDirection}}, f.content_hash {{orderDirection}}
            LIMIT @take OFFSET @skip;
            """;
        command.Parameters.AddWithValue("@take", query.Take);
        command.Parameters.AddWithValue("@skip", query.Skip);

        if (query.SortKey == MediaSortKey.Random)
        {
            command.Parameters.AddWithValue("@seed", Math.Abs(query.RandomSeed));
        }

        var entries = new List<FavoriteEntry>();
        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            entries.Add(MapEntry(reader));
        }

        return entries;
    }

    /// <inheritdoc />
    public async Task<int> CountByQueryAsync(
        FavoriteQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);

        var searchPattern = string.IsNullOrWhiteSpace(query.SearchText)
            ? null
            : $"%{EscapeLikePattern(query.SearchText.Trim())}%";

        using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        using var command = connection.CreateCommand();
        var where = BuildFilter(command.Parameters, query, searchPattern);
        command.CommandText = $"SELECT COUNT(*) {FromClause} WHERE {where};";

        var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return Convert.ToInt32(result, CultureInfo.InvariantCulture);
    }

    /// <inheritdoc />
    public async Task<int> MigrateLegacyFavoritesAsync(
        Func<string, string?> contentHasher,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(contentHasher);

        using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        if (!await TableExistsAsync(connection, "legacy_favorite_group_items", cancellationToken)
                .ConfigureAwait(false))
        {
            return 0;
        }

        var nowUtc = FormatUtc(_timeProvider.GetUtcNow());
        var hashByMediaId = new Dictionary<long, string>();
        var migrated = 0;

        // 读取旧收藏条目：先补算内容指纹，再写入独立收藏表（多副本同指纹以先到者快照为准）。
        List<(long Id, string Path, string? ContentHash, string FileName, MediaKind Kind,
            long FileSize, int? Width, int? Height, DateTimeOffset? TakenUtc)> legacyItems = [];

        using (var select = connection.CreateCommand())
        {
            select.CommandText = """
                SELECT id, path, content_hash, file_name, kind, file_size, width, height, taken_utc
                FROM media_items
                WHERE is_favorite = 1
                ORDER BY modified_utc DESC, id DESC;
                """;

            using var reader = await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                legacyItems.Add((
                    reader.GetInt64(0),
                    reader.GetString(1),
                    reader.IsDBNull(2) ? null : reader.GetString(2),
                    reader.GetString(3),
                    (MediaKind)reader.GetInt32(4),
                    reader.GetInt64(5),
                    reader.IsDBNull(6) ? null : reader.GetInt32(6),
                    reader.IsDBNull(7) ? null : reader.GetInt32(7),
                    reader.IsDBNull(8) ? null : ParseUtc(reader.GetString(8))));
            }
        }

        using var transaction = (SqliteTransaction)await connection
            .BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);

        foreach (var item in legacyItems)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var hash = string.IsNullOrWhiteSpace(item.ContentHash)
                ? await Task.Run(() => contentHasher(item.Path), cancellationToken).ConfigureAwait(false)
                : item.ContentHash;

            if (string.IsNullOrWhiteSpace(hash))
            {
                continue;
            }

            hashByMediaId[item.Id] = hash;
            var quickHash = await Task.Run(() => MediaContentHasher.TryComputeQuickHash(item.Path), cancellationToken)
                .ConfigureAwait(false);

            using var updateHash = connection.CreateCommand();
            updateHash.Transaction = transaction;
            updateHash.CommandText =
                "UPDATE media_items SET content_hash = @hash, "
                + "quick_hash = COALESCE(@quick_hash, quick_hash) WHERE id = @id;";
            updateHash.Parameters.AddWithValue("@hash", hash);
            updateHash.Parameters.AddWithValue(
                "@quick_hash",
                string.IsNullOrWhiteSpace(quickHash) ? DBNull.Value : quickHash);
            updateHash.Parameters.AddWithValue("@id", item.Id);
            await updateHash.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

            using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = """
                INSERT OR IGNORE INTO favorites (
                    content_hash, created_utc, file_name, last_path, kind, file_size,
                    width, height, taken_utc, quick_hash)
                VALUES (@hash, @now, @file_name, @path, @kind, @file_size, @width, @height, @taken_utc, @quick_hash);
                """;
            insert.Parameters.AddWithValue("@hash", hash);
            insert.Parameters.AddWithValue("@now", nowUtc);
            insert.Parameters.AddWithValue("@file_name", item.FileName);
            insert.Parameters.AddWithValue("@path", item.Path);
            insert.Parameters.AddWithValue("@kind", (int)item.Kind);
            insert.Parameters.AddWithValue("@file_size", item.FileSize);
            insert.Parameters.AddWithValue("@width", (object?)item.Width ?? DBNull.Value);
            insert.Parameters.AddWithValue("@height", (object?)item.Height ?? DBNull.Value);
            insert.Parameters.AddWithValue(
                "@taken_utc",
                item.TakenUtc.HasValue ? FormatUtc(item.TakenUtc.Value) : DBNull.Value);
            insert.Parameters.AddWithValue(
                "@quick_hash",
                string.IsNullOrWhiteSpace(quickHash) ? DBNull.Value : quickHash);

            migrated += await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        // 迁移旧分组归属：只保留能映射到内容指纹的成员，映射不到的旧关联随旧表一并废弃。
        using (var legacyGroups = connection.CreateCommand())
        {
            legacyGroups.Transaction = transaction;
            legacyGroups.CommandText = """
                SELECT media_id, group_id, added_utc FROM legacy_favorite_group_items;
                """;

            List<(long MediaId, long GroupId, string AddedUtc)> links = [];

            using (var reader = await legacyGroups.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            {
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    links.Add((reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2)));
                }
            }

            using var insertLink = connection.CreateCommand();
            insertLink.Transaction = transaction;
            insertLink.CommandText = """
                INSERT OR IGNORE INTO favorite_group_items (content_hash, group_id, added_utc)
                VALUES (@hash, @group_id, @added_utc);
                """;
            var hashParam = insertLink.Parameters.Add("@hash", SqliteType.Text);
            var groupParam = insertLink.Parameters.Add("@group_id", SqliteType.Integer);
            var addedParam = insertLink.Parameters.Add("@added_utc", SqliteType.Text);

            foreach (var link in links)
            {
                if (!hashByMediaId.TryGetValue(link.MediaId, out var hash))
                {
                    continue;
                }

                hashParam.Value = hash;
                groupParam.Value = link.GroupId;
                addedParam.Value = link.AddedUtc;
                await insertLink.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        using (var cleanup = connection.CreateCommand())
        {
            cleanup.Transaction = transaction;
            cleanup.CommandText = """
                DROP TABLE legacy_favorite_group_items;
                UPDATE media_items SET is_favorite = 0 WHERE is_favorite = 1;
                """;
            await cleanup.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return migrated;
    }

    private static async Task<bool> TableExistsAsync(
        SqliteConnection connection,
        string tableName,
        CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = @name LIMIT 1;";
        command.Parameters.AddWithValue("@name", tableName);

        var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return result is not null;
    }

    private static List<string> NormalizeHashes(IReadOnlyList<string> contentHashes) =>
        contentHashes
            .Where(hash => !string.IsNullOrWhiteSpace(hash))
            .Select(hash => hash.Trim().ToLowerInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static string BuildFilter(
        SqliteParameterCollection parameters,
        FavoriteQuery query,
        string? searchPattern)
    {
        List<string> conditions = [];

        if (query.Kind.HasValue)
        {
            conditions.Add("COALESCE(m.kind, f.kind) = @kind");
            parameters.AddWithValue("@kind", (int)query.Kind.Value);
        }

        if (query.FavoriteGroupId.HasValue)
        {
            conditions.Add("""
                EXISTS (SELECT 1 FROM favorite_group_items AS fgi
                         WHERE fgi.content_hash = f.content_hash AND fgi.group_id = @favGroup)
                """);
            parameters.AddWithValue("@favGroup", query.FavoriteGroupId.Value);
        }

        if (query.OnlyUngrouped)
        {
            conditions.Add(
                "NOT EXISTS (SELECT 1 FROM favorite_group_items AS fgi WHERE fgi.content_hash = f.content_hash)");
        }

        if (searchPattern is not null)
        {
            conditions.Add("COALESCE(m.file_name, f.file_name) LIKE @search ESCAPE '\\'");
            parameters.AddWithValue("@search", searchPattern);
        }

        return conditions.Count == 0 ? "1 = 1" : string.Join(" AND ", conditions);
    }

    private static (string Column, string Direction) ResolveOrderClause(FavoriteQuery query)
    {
        if (query.SortKey == MediaSortKey.Random)
        {
            // 收藏视图无固定主键序列：按指纹循环移位得到稳定且随种子变化的顺序，分页不重不漏。
            return ("substr(f.content_hash, (@seed % 64) + 1) || f.content_hash", "ASC");
        }

        var column = query.SortKey switch
        {
            MediaSortKey.ModifiedDate => "COALESCE(m.modified_utc, f.created_utc)",
            MediaSortKey.FileSize => "COALESCE(m.file_size, f.file_size)",
            MediaSortKey.FileName => "COALESCE(m.file_name, f.file_name)",
            _ => throw new ArgumentOutOfRangeException(nameof(query), "未知的排序键。")
        };

        var direction = query.SortDirection == SortDirection.Descending ? "DESC" : "ASC";
        return (column, direction);
    }

    private static FavoriteEntry MapEntry(SqliteDataReader reader)
    {
        var contentHash = reader.GetString(0);
        var createdUtc = ParseUtc(reader.GetString(1));

        if (reader.IsDBNull(9))
        {
            var lastPath = reader.GetString(3);

            return new FavoriteEntry
            {
                IsMissing = true,
                Item = new MediaItem
                {
                    Id = 0,
                    Path = lastPath,
                    FileName = reader.GetString(2),
                    Directory = GetDirectoryOf(lastPath),
                    Kind = (MediaKind)reader.GetInt32(4),
                    FileSize = reader.GetInt64(5),
                    CreatedUtc = createdUtc,
                    ModifiedUtc = createdUtc,
                    IndexedUtc = createdUtc,
                    TakenUtc = reader.IsDBNull(8) ? null : ParseUtc(reader.GetString(8)),
                    Width = reader.IsDBNull(6) ? null : reader.GetInt32(6),
                    Height = reader.IsDBNull(7) ? null : reader.GetInt32(7),
                    IsFavorite = true,
                    ContentHash = contentHash
                }
            };
        }

        return new FavoriteEntry
        {
            IsMissing = false,
            Item = new MediaItem
            {
                Id = reader.GetInt64(9),
                Path = reader.GetString(10),
                FileName = reader.GetString(11),
                Directory = reader.GetString(12),
                Kind = (MediaKind)reader.GetInt32(13),
                FileSize = reader.GetInt64(14),
                CreatedUtc = ParseUtc(reader.GetString(15)),
                ModifiedUtc = ParseUtc(reader.GetString(16)),
                IndexedUtc = ParseUtc(reader.GetString(17)),
                TakenUtc = reader.IsDBNull(18) ? null : ParseUtc(reader.GetString(18)),
                // 索引行缺宽高时退回收藏快照，避免老库里未回填元数据的收藏项一律显示为正方形。
                Width = reader.IsDBNull(19)
                    ? (reader.IsDBNull(6) ? null : reader.GetInt32(6))
                    : reader.GetInt32(19),
                Height = reader.IsDBNull(20)
                    ? (reader.IsDBNull(7) ? null : reader.GetInt32(7))
                    : reader.GetInt32(20),
                DurationMs = reader.IsDBNull(21) ? null : reader.GetInt64(21),
                Rating = reader.GetInt32(22),
                RandomRank = reader.IsDBNull(23) ? null : reader.GetInt64(23),
                IsFavorite = true,
                ContentHash = contentHash
            }
        };
    }

    private static string GetDirectoryOf(string path)
    {
        try
        {
            return Path.GetDirectoryName(path) ?? string.Empty;
        }
        catch (ArgumentException)
        {
            return string.Empty;
        }
    }

    private static string EscapeLikePattern(string value) =>
        value
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal);

    private static string FormatUtc(DateTimeOffset value) => IsoUtc.Format(value);

    private static DateTimeOffset ParseUtc(string value) => IsoUtc.Parse(value);
}
