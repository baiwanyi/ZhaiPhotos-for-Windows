/**
 * 媒体条目的 SQLite 仓储实现。
 * 职责：实现批量 Upsert、分页与随机游标查询、目录前缀对账、按路径与主键删除、
 *      收藏批量更新、计数与元数据回填队列的读写。
 * 复用约定：全部使用参数化查询；时间以 ISO8601 往返格式文本存取；每次操作独立连接并依赖连接池。
 * 关键约束：Upsert 的冲突更新子句必须排除 rating，否则用户评分会被扫描覆盖；
 *          content_hash 为全文件内容指纹，收藏状态由 favorites 表按指纹派生，删除索引行不清理收藏；
 *          分类归属存于 media_item_categories 关联表，筛选走 EXISTS 避免多分类导致重复条目，
 *          条目删除须显式清理关联行（不依赖外键级联开关）；
 *          目录前缀查询使用 LIKE + ESCAPE，目录名中的 %、_、\ 必须先转义，否则会误命中并导致对账误删；
 *          IN 子句的参数名由索引序号生成（@p0、@p1…），不含任何外部数据，拼接是安全的。
 */

using System.Globalization;
using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;
using ZhaiPhotos.Core.Abstractions;
using ZhaiPhotos.Core.Models;
using ZhaiPhotos.Core.Utilities;
using ZhaiPhotos.Data.Sqlite;

namespace ZhaiPhotos.Data.Repositories;

/// <summary>媒体条目的 SQLite 仓储。</summary>
public sealed class SqliteMediaItemRepository : IMediaItemRepository
{
    private const int MaxItemsPerBatch = 400;

    private const string UpsertSql = """
        INSERT INTO media_items (
            path, file_name, directory, kind, file_size,
            created_utc, modified_utc, indexed_utc, taken_utc,
            width, height, duration_ms, content_hash, quick_hash)
        VALUES (
            @path, @file_name, @directory, @kind, @file_size,
            @created_utc, @modified_utc, @indexed_utc, @taken_utc,
            @width, @height, @duration_ms, @content_hash, @quick_hash)
        ON CONFLICT(path) DO UPDATE SET
            file_name    = excluded.file_name,
            directory    = excluded.directory,
            kind         = excluded.kind,
            file_size    = excluded.file_size,
            created_utc  = excluded.created_utc,
            modified_utc = excluded.modified_utc,
            indexed_utc  = excluded.indexed_utc,
            taken_utc    = COALESCE(media_items.taken_utc, excluded.taken_utc),
            width        = COALESCE(excluded.width, media_items.width),
            height       = COALESCE(excluded.height, media_items.height),
            duration_ms  = COALESCE(excluded.duration_ms, media_items.duration_ms),
            content_hash = COALESCE(excluded.content_hash, media_items.content_hash),
            quick_hash   = COALESCE(excluded.quick_hash, media_items.quick_hash);
        """;

    private const string SelectColumns = """
        SELECT id, path, file_name, directory, kind, file_size,
               created_utc, modified_utc, indexed_utc, taken_utc,
               width, height, duration_ms,
               EXISTS (SELECT 1 FROM favorites AS fav WHERE fav.content_hash = media_items.content_hash),
               rating, random_rank,
               (SELECT GROUP_CONCAT(mc.category_id)
                  FROM media_item_categories AS mc
                 WHERE mc.media_id = media_items.id),
               content_hash, quick_hash
        FROM media_items
        """;

    private readonly string _connectionString;

    /// <summary>初始化仓储。</summary>
    /// <param name="connectionString">数据库连接字符串。</param>
    public SqliteMediaItemRepository(string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        _connectionString = connectionString;
    }

    /// <inheritdoc />
    public async Task UpsertBatchAsync(
        IReadOnlyList<MediaItem> items,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(items);

        if (items.Count == 0)
        {
            return;
        }

        using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        using var transaction = (SqliteTransaction)await connection
            .BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);

        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = UpsertSql;

        // 语句是单条 INSERT，故逐条执行、复用预编译语句与参数对象；
        // 若一次性为所有条目添加同名参数，后者会覆盖前者，导致仅最后一条生效。
        var pathParam = command.Parameters.Add("@path", SqliteType.Text);
        var fileNameParam = command.Parameters.Add("@file_name", SqliteType.Text);
        var directoryParam = command.Parameters.Add("@directory", SqliteType.Text);
        var kindParam = command.Parameters.Add("@kind", SqliteType.Integer);
        var fileSizeParam = command.Parameters.Add("@file_size", SqliteType.Integer);
        var createdUtcParam = command.Parameters.Add("@created_utc", SqliteType.Text);
        var modifiedUtcParam = command.Parameters.Add("@modified_utc", SqliteType.Text);
        var indexedUtcParam = command.Parameters.Add("@indexed_utc", SqliteType.Text);
        var takenUtcParam = command.Parameters.Add("@taken_utc", SqliteType.Text);
        var widthParam = command.Parameters.Add("@width", SqliteType.Integer);
        var heightParam = command.Parameters.Add("@height", SqliteType.Integer);
        var durationMsParam = command.Parameters.Add("@duration_ms", SqliteType.Integer);
        var contentHashParam = command.Parameters.Add("@content_hash", SqliteType.Text);
        var quickHashParam = command.Parameters.Add("@quick_hash", SqliteType.Text);

        foreach (var item in items)
        {
            pathParam.Value = item.Path;
            fileNameParam.Value = item.FileName;
            directoryParam.Value = item.Directory;
            kindParam.Value = (int)item.Kind;
            fileSizeParam.Value = item.FileSize;
            createdUtcParam.Value = FormatUtc(item.CreatedUtc);
            modifiedUtcParam.Value = FormatUtc(item.ModifiedUtc);
            indexedUtcParam.Value = FormatUtc(item.IndexedUtc);
            takenUtcParam.Value = FormatNullableUtc(item.TakenUtc);
            widthParam.Value = (object?)item.Width ?? DBNull.Value;
            heightParam.Value = (object?)item.Height ?? DBNull.Value;
            durationMsParam.Value = (object?)item.DurationMs ?? DBNull.Value;
            contentHashParam.Value = string.IsNullOrWhiteSpace(item.ContentHash)
                ? DBNull.Value
                : item.ContentHash;
            quickHashParam.Value = string.IsNullOrWhiteSpace(item.QuickHash)
                ? DBNull.Value
                : item.QuickHash;

            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> GetPathsUnderDirectoryAsync(
        string directory,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);

        var paths = new List<string>();

        await foreach (var path in EnumeratePathsUnderDirectoryAsync(directory, cancellationToken)
                           .ConfigureAwait(false))
        {
            paths.Add(path);
        }

        return paths;
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<string> EnumeratePathsUnderDirectoryAsync(
        string directory,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);

        var normalized = directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        // 子树归属用「前缀区间」而非 LIKE 前缀：LIKE 默认大小写不敏感，与列的 BINARY 排序规则不兼容，
        // SQLite 无法把它转成索引范围扫描，前导通配必然退化为全表扫。
        // 上界哨兵取 Unicode 最大码点：任何真正的路径字符其 UTF-8 编码都小于它，
        // 故 [前缀, 前缀 + 哨兵) 恰好等价于「以该前缀开头的全部字符串」。
        var prefixLow = normalized + Path.DirectorySeparatorChar;
        var prefixHigh = prefixLow + char.ConvertFromUtf32(0x10FFFF);

        using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        using var command = connection.CreateCommand();

        // 只取 path：与 (directory, path) 索引构成覆盖扫描，不必回表读取全部列。
        command.CommandText = """
            SELECT path
            FROM media_items
            WHERE directory = @directory
               OR (directory >= @prefixLow AND directory < @prefixHigh);
            """;

        command.Parameters.AddWithValue("@directory", normalized);
        command.Parameters.AddWithValue("@prefixLow", prefixLow);
        command.Parameters.AddWithValue("@prefixHigh", prefixHigh);

        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            yield return reader.GetString(0);
        }
    }

    /// <inheritdoc />
    public async Task DeleteByPathsAsync(
        IReadOnlyList<string> paths,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(paths);

        if (paths.Count == 0)
        {
            return;
        }

        using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        using var transaction = (SqliteTransaction)await connection
            .BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);

        foreach (var chunk in paths.Chunk(MaxItemsPerBatch))
        {
            // 参数名由序号生成，不含外部数据；实际值全部通过参数绑定传入。
            var names = SqliteInClause.Build(chunk.Length);

            // 先按路径反查主键清分类关联：外键级联依赖连接级的 PRAGMA foreign_keys，
            // 显式删除不依赖该开关，与级联构成双保险。收藏与分组按内容指纹独立存在，不随索引删除清理。
            using var categoryLinkCommand = connection.CreateCommand();
            categoryLinkCommand.Transaction = transaction;
            categoryLinkCommand.CommandText =
                $"DELETE FROM media_item_categories WHERE media_id IN "
                + $"(SELECT id FROM media_items WHERE path IN ({names}));";
            SqliteInClause.Bind(categoryLinkCommand.Parameters, chunk);

            await categoryLinkCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = $"DELETE FROM media_items WHERE path IN ({names});";
            SqliteInClause.Bind(command.Parameters, chunk);

            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<(long Id, string Path, string? ContentHash)>> GetIdPathHashesByPathsAsync(
        IReadOnlyList<string> paths,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(paths);

        if (paths.Count == 0)
        {
            return [];
        }

        using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        var pairs = new List<(long Id, string Path, string? ContentHash)>(paths.Count);

        foreach (var chunk in paths.Chunk(MaxItemsPerBatch))
        {
            var names = SqliteInClause.Build(chunk.Length);

            using var command = connection.CreateCommand();
            command.CommandText = $"SELECT id, path, content_hash FROM media_items WHERE path IN ({names});";
            SqliteInClause.Bind(command.Parameters, chunk);

            using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                pairs.Add((
                    reader.GetInt64(0),
                    reader.GetString(1),
                    reader.IsDBNull(2) || string.IsNullOrEmpty(reader.GetString(2))
                        ? null
                        : reader.GetString(2)));
            }
        }

        return pairs;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<MediaItem>> QueryAsync(
        MediaQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);

        var searchPattern = string.IsNullOrWhiteSpace(query.SearchText)
            ? null
            : $"%{EscapeLikePattern(query.SearchText.Trim())}%";

        var directoryFilter = BuildDirectoryFilter(query.DirectoryPath);

        using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        using var command = connection.CreateCommand();

        // 随机排序游标路径：random_rank 入库时生成一次、永久不变，排序走索引扫描，
        // 分页以「rank >= 上一页末条」为游标，无 OFFSET 深翻（数十万条后的关键差异）。
        // 游标为 null 时保持既有 OFFSET 行为，兼容旧调用方与测试。
        if (query.SortKey == MediaSortKey.Random && query.RandomCursor.HasValue)
        {
            // 上界只由服务端根据客户端传回的初始起点生成，不取自用户输入；
            // 拼接的是固定 SQL 片段，区间值一律经参数绑定。
            var upperBound = query.RandomCursorEnd is { } end && end > query.RandomCursor.Value
                ? "AND random_rank < @cursorEnd"
                : string.Empty;

            command.CommandText = $$"""
                {{SelectColumns}}
                WHERE {{BuildFilter(command.Parameters, query, searchPattern, directoryFilter)}}
                  AND random_rank >= @cursor
                  {{upperBound}}
                ORDER BY random_rank, id
                LIMIT @take;
                """;

            command.Parameters.AddWithValue("@cursor", query.RandomCursor.Value);
            if (upperBound.Length > 0)
            {
                command.Parameters.AddWithValue("@cursorEnd", query.RandomCursorEnd!.Value);
            }

            command.Parameters.AddWithValue("@take", query.Take);
        }
        else if (query.Keyset is { } keyset)
        {
            // 键集分页：以「上一页末条的排序值 + 主键」为界继续取，代价与页深无关；
            // OFFSET 深翻则每页都要扫过并丢弃前 N 行，翻到深处后线性变慢。
            // 拼接的只有 ResolveKeysetCursor 返回的内部列名常量，排序值经参数绑定传入。
            var (column, cursorValue) = ResolveKeysetCursor(query, keyset);
            var comparison = query.SortDirection == SortDirection.Descending ? "<" : ">";
            var order = query.SortDirection == SortDirection.Descending ? "DESC" : "ASC";

            command.CommandText = $$"""
                {{SelectColumns}}
                WHERE {{BuildFilter(command.Parameters, query, searchPattern, directoryFilter)}}
                  AND ({{column}} {{comparison}} @cursorValue
                       OR ({{column}} = @cursorValue AND id {{comparison}} @cursorId))
                ORDER BY {{column}} {{order}}, id {{order}}
                LIMIT @take;
                """;

            command.Parameters.AddWithValue("@cursorValue", cursorValue);
            command.Parameters.AddWithValue("@cursorId", keyset.LastId);
            command.Parameters.AddWithValue("@take", query.Take);
        }
        else
        {
            // 排序按内部常量列名拼接。不能写成 ORDER BY CASE WHEN @sortKey = ... 的表达式形式：
            // 表达式排序无法使用索引，一百万行规模下首屏实测 331 ms，而同语义的原生列排序为 0 ms。
            // 拼接的只有 ResolveOrderClause 返回的列名与方向词，取值不来自用户输入。
            var (orderColumn, orderDirection) = ResolveOrderClause(query);

            command.CommandText = $$"""
                {{SelectColumns}}
                WHERE {{BuildFilter(command.Parameters, query, searchPattern, directoryFilter)}}
                ORDER BY {{orderColumn}} {{orderDirection}}, id {{orderDirection}}
                LIMIT @take OFFSET @skip;
                """;

            command.Parameters.AddWithValue("@take", query.Take);
            command.Parameters.AddWithValue("@skip", query.Skip);
        }

        var items = new List<MediaItem>();
        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            items.Add(MapItem(reader));
        }

        return items;
    }

    /// <inheritdoc />
    public async Task<MediaItem?> GetAtOffsetAsync(
        MediaKind? kind,
        int offset,
        CancellationToken cancellationToken = default)
    {
        if (offset < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(offset), "偏移量不能为负数。");
        }

        using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        using var command = connection.CreateCommand();

        // 按主键定位，避免在 SQL 层使用 ORDER BY RANDOM() —— 后者会对全表排序，
        // 数据量上万后开销无法接受。随机性由应用层生成的偏移量提供。
        command.CommandText = $$"""
            {{SelectColumns}}
            WHERE deleted_utc IS NULL
              AND (@kind IS NULL OR kind = @kind)
            ORDER BY id
            LIMIT 1 OFFSET @offset;
            """;

        command.Parameters.AddWithValue("@kind", kind.HasValue ? (object)(int)kind.Value : DBNull.Value);
        command.Parameters.AddWithValue("@offset", offset);

        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? MapItem(reader) : null;
    }

    /// <inheritdoc />
    public async Task<MediaItem?> GetByIdAsync(
        long id,
        CancellationToken cancellationToken = default)
    {
        using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        using var command = connection.CreateCommand();
        command.CommandText = $"{SelectColumns} WHERE id = @id;";
        command.Parameters.AddWithValue("@id", id);

        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? MapItem(reader) : null;
    }

    /// <inheritdoc />
    public async Task DeleteByIdsAsync(
        IReadOnlyList<long> ids,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ids);

        if (ids.Count == 0)
        {
            return;
        }

        using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        using var transaction = (SqliteTransaction)await connection
            .BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);

        foreach (var chunk in ids.Chunk(MaxItemsPerBatch))
        {
            // 参数名由序号生成，不含外部数据；实际值全部通过参数绑定传入。
            var names = SqliteInClause.Build(chunk.Length);

            // 先清分类关联再删条目：外键级联依赖连接级的 PRAGMA foreign_keys，
            // 显式删除不依赖该开关，与级联构成双保险。收藏与分组按内容指纹独立存在，不随索引删除清理。
            using var categoryLinkCommand = connection.CreateCommand();
            categoryLinkCommand.Transaction = transaction;
            categoryLinkCommand.CommandText =
                $"DELETE FROM media_item_categories WHERE media_id IN ({names});";
            SqliteInClause.Bind(categoryLinkCommand.Parameters, chunk);

            await categoryLinkCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = $"DELETE FROM media_items WHERE id IN ({names});";
            SqliteInClause.Bind(command.Parameters, chunk);

            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static MediaItem MapItem(SqliteDataReader reader) => new()
    {
        Id = reader.GetInt64(0),
        Path = reader.GetString(1),
        FileName = reader.GetString(2),
        Directory = reader.GetString(3),
        Kind = (MediaKind)reader.GetInt32(4),
        FileSize = reader.GetInt64(5),
        CreatedUtc = ParseUtc(reader.GetString(6)),
        ModifiedUtc = ParseUtc(reader.GetString(7)),
        IndexedUtc = ParseUtc(reader.GetString(8)),
        TakenUtc = reader.IsDBNull(9) ? null : ParseUtc(reader.GetString(9)),
        Width = reader.IsDBNull(10) ? null : reader.GetInt32(10),
        Height = reader.IsDBNull(11) ? null : reader.GetInt32(11),
        DurationMs = reader.IsDBNull(12) ? null : reader.GetInt64(12),
        IsFavorite = reader.GetInt32(13) != 0,
        Rating = reader.GetInt32(14),
        RandomRank = reader.IsDBNull(15) ? null : reader.GetInt64(15),
        CategoryIds = ParseCategoryIds(reader.IsDBNull(16) ? null : reader.GetString(16)),
        ContentHash = reader.IsDBNull(17) || string.IsNullOrEmpty(reader.GetString(17))
            ? null
            : reader.GetString(17),
        QuickHash = reader.IsDBNull(18) || string.IsNullOrEmpty(reader.GetString(18))
            ? null
            : reader.GetString(18)
    };

    private static long[] ParseCategoryIds(string? joined)
    {
        if (string.IsNullOrEmpty(joined))
        {
            return [];
        }

        var parts = joined.Split(',', StringSplitOptions.RemoveEmptyEntries);
        var ids = new long[parts.Length];

        for (var index = 0; index < parts.Length; index++)
        {
            ids[index] = long.Parse(parts[index], CultureInfo.InvariantCulture);
        }

        Array.Sort(ids);
        return ids;
    }

    private static DateTimeOffset ParseUtc(string value) => IsoUtc.Parse(value);

    /// <inheritdoc />
    public async Task<int> CountAsync(
        MediaKind? kind,
        CancellationToken cancellationToken = default)
    {
        using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT COUNT(*) FROM media_items WHERE deleted_utc IS NULL AND (@kind IS NULL OR kind = @kind);";

        command.Parameters.AddWithValue("@kind", kind.HasValue ? (object)(int)kind.Value : DBNull.Value);

        var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return Convert.ToInt32(result, CultureInfo.InvariantCulture);
    }

    /// <inheritdoc />
    public async Task<int> CountByQueryAsync(
        MediaQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);

        var searchPattern = string.IsNullOrWhiteSpace(query.SearchText)
            ? null
            : $"%{EscapeLikePattern(query.SearchText.Trim())}%";

        var directoryFilter = BuildDirectoryFilter(query.DirectoryPath);

        using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        using var command = connection.CreateCommand();

        // 谓词与 QueryAsync 同源构建：两处条件必须一致，否则页头统计与列表内容会对不上。
        command.CommandText = $"SELECT COUNT(*) FROM media_items WHERE "
            + BuildFilter(command.Parameters, query, searchPattern, directoryFilter) + ";";

        var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return Convert.ToInt32(result, CultureInfo.InvariantCulture);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<MediaItem>> GetMetadataPendingAsync(
        int limit,
        CancellationToken cancellationToken = default)
    {
        if (limit <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(limit), "批次条数必须为正数。");
        }

        using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        using var command = connection.CreateCommand();

        // 列序与 SelectColumns 完全一致，故可直接复用 MapItem；
        // 按主键顺序推进，配合待处理部分索引使每批查询的代价与已回填量成反比。
        command.CommandText = $"{SelectColumns} WHERE metadata_state = 0 ORDER BY id LIMIT @limit;";
        command.Parameters.AddWithValue("@limit", limit);

        var items = new List<MediaItem>();
        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            items.Add(MapItem(reader));
        }

        return items;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<MediaItem>> GetHashPendingAsync(
        int limit,
        CancellationToken cancellationToken = default)
    {
        if (limit <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(limit), "批次条数必须为正数。");
        }

        using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        using var command = connection.CreateCommand();
        command.CommandText = $"{SelectColumns} WHERE quick_hash IS NULL "
            + "OR (content_hash IS NULL AND quick_hash IN ("
            + "SELECT quick_hash FROM favorites WHERE quick_hash IS NOT NULL AND quick_hash <> '')) "
            + "ORDER BY id LIMIT @limit;";
        command.Parameters.AddWithValue("@limit", limit);

        var items = new List<MediaItem>();
        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            items.Add(MapItem(reader));
        }

        return items;
    }

    /// <inheritdoc />
    public async Task UpdateHashBatchAsync(
        IReadOnlyList<(long Id, string? ContentHash, string? QuickHash)> updates,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(updates);

        if (updates.Count == 0)
        {
            return;
        }

        using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        using var transaction = (SqliteTransaction)await connection
            .BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);

        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            "UPDATE media_items SET content_hash = @content_hash, quick_hash = @quick_hash WHERE id = @id;";

        var contentHashParam = command.Parameters.Add("@content_hash", SqliteType.Text);
        var quickHashParam = command.Parameters.Add("@quick_hash", SqliteType.Text);
        var idParam = command.Parameters.Add("@id", SqliteType.Integer);

        foreach (var (id, contentHash, quickHash) in updates)
        {
            idParam.Value = id;
            contentHashParam.Value = (object?)contentHash ?? DBNull.Value;
            quickHashParam.Value = (object?)quickHash ?? DBNull.Value;
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<(string Path, long FileSize, DateTimeOffset ModifiedUtc, string? ContentHash, string? QuickHash)>>
        GetHashStatesByPathsAsync(
            IReadOnlyList<string> paths,
            CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(paths);

        if (paths.Count == 0)
        {
            return [];
        }

        using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        var states = new List<(string Path, long FileSize, DateTimeOffset ModifiedUtc, string? ContentHash, string? QuickHash)>();

        foreach (var chunk in paths.Chunk(MaxItemsPerBatch))
        {
            var names = SqliteInClause.Build(chunk.Length);

            using var command = connection.CreateCommand();
            command.CommandText =
                $"SELECT path, file_size, modified_utc, content_hash, quick_hash "
                + $"FROM media_items WHERE path IN ({names});";
            SqliteInClause.Bind(command.Parameters, chunk);

            using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                states.Add((
                    reader.GetString(0),
                    reader.GetInt64(1),
                    ParseUtc(reader.GetString(2)),
                    reader.IsDBNull(3) || string.IsNullOrEmpty(reader.GetString(3))
                        ? null
                        : reader.GetString(3),
                    reader.IsDBNull(4) || string.IsNullOrEmpty(reader.GetString(4))
                        ? null
                        : reader.GetString(4)));
            }
        }

        return states;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<MediaItem>> GetByPathsAsync(
        IReadOnlyList<string> paths,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(paths);

        if (paths.Count == 0)
        {
            return [];
        }

        using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        var items = new List<MediaItem>(paths.Count);

        foreach (var chunk in paths.Chunk(MaxItemsPerBatch))
        {
            var names = SqliteInClause.Build(chunk.Length);

            using var command = connection.CreateCommand();
            command.CommandText = $"{SelectColumns} WHERE path IN ({names});";
            SqliteInClause.Bind(command.Parameters, chunk);

            using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                items.Add(MapItem(reader));
            }
        }

        return items;
    }

    /// <inheritdoc />
    public async Task UpdateMetadataBatchAsync(
        IReadOnlyList<MediaMetadataUpdate> updates,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(updates);

        if (updates.Count == 0)
        {
            return;
        }

        using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        using var transaction = (SqliteTransaction)await connection
            .BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);

        using var command = connection.CreateCommand();
        command.Transaction = transaction;

        // COALESCE 保留既有值：探测失败时结果为 null，绝不能把先前已探测到的宽高清空。
        // 状态无论成败都要写入，否则该条目会停留在待处理集合里被每轮重复捞取。
        // 语句是单条 UPDATE，故逐条执行、复用预编译语句与参数对象。
        command.CommandText = """
            UPDATE media_items
            SET width          = COALESCE(@width, width),
                height         = COALESCE(@height, height),
                duration_ms    = COALESCE(@duration_ms, duration_ms),
                metadata_state = @state,
                metadata_utc   = @probed_utc
            WHERE id = @id;
            """;

        var idParam = command.Parameters.Add("@id", SqliteType.Integer);
        var widthParam = command.Parameters.Add("@width", SqliteType.Integer);
        var heightParam = command.Parameters.Add("@height", SqliteType.Integer);
        var durationMsParam = command.Parameters.Add("@duration_ms", SqliteType.Integer);
        var stateParam = command.Parameters.Add("@state", SqliteType.Integer);
        var probedUtcParam = command.Parameters.Add("@probed_utc", SqliteType.Text);

        foreach (var update in updates)
        {
            idParam.Value = update.Id;
            widthParam.Value = (object?)update.Result?.Width ?? DBNull.Value;
            heightParam.Value = (object?)update.Result?.Height ?? DBNull.Value;
            durationMsParam.Value = (object?)update.Result?.DurationMs ?? DBNull.Value;
            stateParam.Value = (int)(update.Result is null
                ? MediaMetadataState.Failed
                : MediaMetadataState.Completed);
            probedUtcParam.Value = FormatUtc(update.ProbedUtc);

            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task UpdateDimensionsOnlyAsync(
        IReadOnlyList<(long Id, int Width, int Height)> updates,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(updates);

        if (updates.Count == 0)
        {
            return;
        }

        using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        using var transaction = (SqliteTransaction)await connection
            .BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);

        using var command = connection.CreateCommand();
        command.Transaction = transaction;

        // 只更新宽高两列：metadata_state 与 duration_ms 由后台回填管线独占，
        // 显示前探测若置 Completed，缺时长的视频将永久不再进入回填队列。
        command.CommandText = """
            UPDATE media_items
            SET width  = @width,
                height = @height
            WHERE id = @id;
            """;

        var idParam = command.Parameters.Add("@id", SqliteType.Integer);
        var widthParam = command.Parameters.Add("@width", SqliteType.Integer);
        var heightParam = command.Parameters.Add("@height", SqliteType.Integer);

        foreach (var (id, width, height) in updates)
        {
            idParam.Value = id;
            widthParam.Value = width;
            heightParam.Value = height;
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 按需构建查询谓词并绑定对应参数；供列表查询与计数共用。
    /// </summary>
    /// <remarks>
    /// 条件子句按需出现而非「@参数 IS NULL OR ...」恒挂全条件：参数化判空写法会让 SQLite
    /// 在计划期无法消去 OR 分支，kind 与 directory 上的索引全部失效、退化为全表扫描。
    /// 值仍全部经参数绑定传入，拼接的只有不含外部数据的子句文本。
    /// </remarks>
    private static string BuildFilter(
        SqliteParameterCollection parameters,
        MediaQuery query,
        string? searchPattern,
        (string Directory, string Prefix)? directoryFilter)
    {
        List<string> conditions = ["deleted_utc IS NULL"];

        if (query.Kind.HasValue)
        {
            conditions.Add("kind = @kind");
            parameters.AddWithValue("@kind", (int)query.Kind.Value);
        }

        if (query.CategoryId.HasValue)
        {
            // 关联表筛选走 EXISTS，避免条目属于多个分类时因 JOIN 在结果中重复出现。
            conditions.Add("""
                EXISTS (SELECT 1 FROM media_item_categories AS mic
                         WHERE mic.media_id = media_items.id AND mic.category_id = @category)
                """);
            parameters.AddWithValue("@category", query.CategoryId.Value);
        }

        if (query.IsFavorite.HasValue)
        {
            var favoriteClause =
                "EXISTS (SELECT 1 FROM favorites AS fav WHERE fav.content_hash = media_items.content_hash)";
            conditions.Add(query.IsFavorite.Value ? favoriteClause : $"NOT {favoriteClause}");
        }

        // 分组归属按内容指纹走 EXISTS 子查询而非 JOIN：同一条目可归入多个分组，JOIN 会让一条目
        // 在结果中重复出现，分页与计数随之失真。
        if (query.FavoriteGroupId.HasValue)
        {
            conditions.Add("""
                EXISTS (SELECT 1 FROM favorite_group_items AS fgi
                         WHERE fgi.content_hash = media_items.content_hash AND fgi.group_id = @favGroup)
                """);
            parameters.AddWithValue("@favGroup", query.FavoriteGroupId.Value);
        }

        // 「未分组」是查询语义：已收藏且无任何分组关联。不为其建立分组记录，
        // 否则分组被删后条目会掉进一条永远删不掉的「未分组」行里。
        if (query.OnlyUngrouped)
        {
            conditions.Add(
                "EXISTS (SELECT 1 FROM favorites AS fav WHERE fav.content_hash = media_items.content_hash)");
            conditions.Add(
                "NOT EXISTS (SELECT 1 FROM favorite_group_items AS fgi"
                + " WHERE fgi.content_hash = media_items.content_hash)");
        }

        if (searchPattern is not null)
        {
            conditions.Add("file_name LIKE @search ESCAPE '\\'");
            parameters.AddWithValue("@search", searchPattern);
        }

        if (directoryFilter is not null)
        {
            conditions.Add("(directory = @dir OR directory LIKE @dirPrefix ESCAPE '\\')");
            parameters.AddWithValue("@dir", directoryFilter.Value.Directory);
            parameters.AddWithValue("@dirPrefix", directoryFilter.Value.Prefix);
        }

        return string.Join(" AND ", conditions);
    }

    /// <summary>把目录过滤条件规范化并构造转义后的 LIKE 前缀；为空白时返回 null 表示不参与筛选。</summary>
    /// <param name="directoryPath">目录完整路径。</param>
    /// <returns>规范化目录与其转义前缀；不参与筛选时为 null。</returns>
    private static (string Directory, string Prefix)? BuildDirectoryFilter(string? directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath))
        {
            return null;
        }

        // 语义与 GetPathsUnderDirectoryAsync 一致：命中目录自身与其全部子目录。
        // 前缀必须先转义再参与 LIKE，否则目录名中的 %、_ 会误命中同级目录。
        var normalized = directoryPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var prefix = EscapeLikePattern(normalized + Path.DirectorySeparatorChar) + "%";

        return (normalized, prefix);
    }

    private static string FormatUtc(DateTimeOffset value) => IsoUtc.Format(value);

    /// <summary>按排序键解析键集游标的比较列与绑定值；随机排序不支持键集分页。</summary>
    /// <param name="query">查询（提供排序键）。</param>
    /// <param name="keyset">键集游标；对应字段缺失时抛出参数异常。</param>
    /// <returns>列名与已格式化的绑定值。</returns>
    /// <remarks>
    /// modified_utc 以 ISO8601 往返格式存 UTC 文本，字典序与时间序一致，文本比较即时间比较；
    /// 统一在此格式化（复用 FormatUtc），游标值与库内存储格式不会漂移；
    /// 比较与 ORDER BY 同用 SQLite 默认 BINARY 规则，键集边界与排序顺序天然一致。
    /// </remarks>
    private static (string Column, object Value) ResolveKeysetCursor(
        MediaQuery query,
        KeysetCursor keyset) => query.SortKey switch
    {
        MediaSortKey.ModifiedDate => ("modified_utc", FormatUtc(keyset.LastUtc
            ?? throw new ArgumentException("ModifiedDate 键集游标缺少 LastUtc。", nameof(keyset)))),

        MediaSortKey.FileSize => ("file_size", keyset.LastNumber
            ?? throw new ArgumentException("FileSize 键集游标缺少 LastNumber。", nameof(keyset))),

        MediaSortKey.FileName => ("file_name", keyset.LastText
            ?? throw new ArgumentException("FileName 键集游标缺少 LastText。", nameof(keyset))),

        _ => throw new ArgumentOutOfRangeException(nameof(query), "随机排序不支持键集分页。"),
    };

    /// <summary>解析排序键与方向对应的列名与方向词。</summary>
    /// <param name="query">查询条件。</param>
    /// <returns>内部常量列名与 SQL 方向词；两者都不来自用户输入。</returns>
    /// <remarks>
    /// 随机排序必须与游标分支同样按 random_rank 升序：早先首屏按「主键乘种子取模」的表达式排序，
    /// 而后续页以 random_rank 为游标，两者是不同的序列，随机浏览翻页会重复或遗漏条目。
    /// 副排序键统一取主键，与键集分支保持一致，避免相同排序值下首屏与后续页的顺序不同。
    /// </remarks>
    private static (string Column, string Direction) ResolveOrderClause(MediaQuery query)
    {
        // random_rank 是入库时生成、此后不变的固定序列，方向恒为升序。
        if (query.SortKey == MediaSortKey.Random)
        {
            return ("random_rank", "ASC");
        }

        var column = query.SortKey switch
        {
            MediaSortKey.ModifiedDate => "modified_utc",
            MediaSortKey.FileSize => "file_size",
            MediaSortKey.FileName => "file_name",
            _ => throw new ArgumentOutOfRangeException(nameof(query), "未知的排序键。")
        };

        var direction = query.SortDirection == SortDirection.Descending ? "DESC" : "ASC";

        return (column, direction);
    }

    private static object FormatNullableUtc(DateTimeOffset? value) =>
        value.HasValue ? FormatUtc(value.Value) : DBNull.Value;

    /// <summary>转义 LIKE 通配符，避免目录名中的 %、_、\ 被当作模式字符。</summary>
    private static string EscapeLikePattern(string value) =>
        value
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal);
}
