/**
 * 分类的 SQLite 仓储实现。
 * 职责：实现分类实体的增删改查与启停切换；分类规则仓储见同目录 SqliteCategoryRuleRepository.cs。
 * 复用约定：全部使用参数化查询；每次操作独立连接并依赖连接池；新增走原子 ON CONFLICT 消除并发 UNIQUE 竞态。
 * 关键约束：名称写入前必须 Trim 并利用 UNIQUE 约束做幂等，避免两次并发添加产生重复分类；
 *          分类删除显式清理条目分类关联（不依赖外键级联开关），其下规则由外键级联删除。
 */

using Microsoft.Data.Sqlite;
using ZhaiPhotos.Core.Abstractions;
using ZhaiPhotos.Core.Models;

namespace ZhaiPhotos.Data.Repositories;

/// <summary>分类的 SQLite 仓储。</summary>
public sealed class SqliteCategoryRepository : ICategoryRepository
{
    private const string SelectColumns = "SELECT id, name, color, sort_order, is_enabled FROM categories";

    private readonly string _connectionString;

    /// <summary>初始化仓储。</summary>
    /// <param name="connectionString">数据库连接字符串。</param>
    public SqliteCategoryRepository(string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        _connectionString = connectionString;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<Category>> GetAllAsync(
        CancellationToken cancellationToken = default)
    {
        using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        using var command = connection.CreateCommand();
        command.CommandText = $"{SelectColumns} ORDER BY sort_order, name;";

        var categories = new List<Category>();
        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            categories.Add(MapCategory(reader));
        }

        return categories;
    }

    /// <inheritdoc />
    public async Task<Category> AddAsync(
        string name,
        string? color = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        using var command = connection.CreateCommand();

        // 原子幂等写入：先查后插在并发下会让两次调用都通过检查、第二次 INSERT 撞 UNIQUE 异常。
        // ON CONFLICT DO UPDATE SET name=name 保留既有行不变并返回它，消除 TOCTOU 竞态。
        command.CommandText = """
            INSERT INTO categories (name, color, sort_order)
            VALUES (@name, @color, (SELECT COALESCE(MAX(sort_order), 0) + 1 FROM categories))
            ON CONFLICT(name) DO UPDATE SET name = excluded.name
            RETURNING id, name, color, sort_order, is_enabled;
            """;

        command.Parameters.AddWithValue("@name", name.Trim());
        command.Parameters.AddWithValue("@color", (object?)color ?? DBNull.Value);

        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException($"分类写入失败：{name}");
        }

        return MapCategory(reader);
    }

    /// <inheritdoc />
    public async Task UpdateAsync(Category category, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(category);

        using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE categories SET name = @name, color = @color WHERE id = @id;";

        command.Parameters.AddWithValue("@name", category.Name.Trim());
        command.Parameters.AddWithValue("@color", (object?)category.Color ?? DBNull.Value);
        command.Parameters.AddWithValue("@id", category.Id);

        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task SetEnabledAsync(
        long id,
        bool isEnabled,
        CancellationToken cancellationToken = default)
    {
        using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE categories SET is_enabled = @is_enabled WHERE id = @id;";
        command.Parameters.AddWithValue("@is_enabled", isEnabled ? 1 : 0);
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

        using (var linkCommand = connection.CreateCommand())
        {
            linkCommand.Transaction = transaction;
            linkCommand.CommandText = "DELETE FROM media_item_categories WHERE category_id = @id;";
            linkCommand.Parameters.AddWithValue("@id", id);

            await linkCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "DELETE FROM categories WHERE id = @id;";
        command.Parameters.AddWithValue("@id", id);

        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<Category?> FindByNameAsync(
        SqliteConnection connection,
        string name,
        CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"{SelectColumns} WHERE name = @name;";
        command.Parameters.AddWithValue("@name", name.Trim());

        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? MapCategory(reader)
            : null;
    }

    private static Category MapCategory(SqliteDataReader reader) => new()
    {
        Id = reader.GetInt64(0),
        Name = reader.GetString(1),
        Color = reader.IsDBNull(2) ? null : reader.GetString(2),
        SortOrder = reader.GetInt32(3),
        IsEnabled = reader.GetInt32(4) != 0
    };
}
