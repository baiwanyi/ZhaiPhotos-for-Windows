/**
 * 分类规则的 SQLite 仓储实现。
 * 职责：实现规则增删改查、启停切换、优先级重排与匹配结果批量写回。
 * 复用约定：全部使用参数化查询；时间以 ISO8601 往返格式存取；IN 子句参数名由序号生成，不含外部数据。
 * 关键约束：ApplyMatches 必须替换条目的全部分类关联，未命中的条目显式清空，否则规则调整后旧分类不会撤销；
 *          优先级重排须在单事务内完成，中途失败会留下乱序的规则集合；
 *          已启用规则须 Join 分类过滤禁用分类，分类禁用即其下规则全部退出匹配；
 *          match_mode/match_text 必须与 pattern 同步读写，编辑表单依赖二者还原用户输入。
 */

using Microsoft.Data.Sqlite;
using ZhaiPhotos.Core.Abstractions;
using ZhaiPhotos.Core.Models;
using ZhaiPhotos.Core.Services;

namespace ZhaiPhotos.Data.Repositories;

/// <summary>分类规则的 SQLite 仓储。</summary>
public sealed class SqliteCategoryRuleRepository : ICategoryRuleRepository
{
    private const string SelectColumns = """
        SELECT id, name, pattern, category_id, target, is_enabled, priority, is_case_sensitive, match_mode, match_text
        FROM category_rules
        """;

    private readonly string _connectionString;

    /// <summary>初始化仓储。</summary>
    /// <param name="connectionString">数据库连接字符串。</param>
    public SqliteCategoryRuleRepository(string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        _connectionString = connectionString;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<CategoryRule>> GetAllAsync(
        CancellationToken cancellationToken = default)
    {
        using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        using var command = connection.CreateCommand();
        command.CommandText = $"{SelectColumns} ORDER BY priority DESC, id;";

        return await ReadRulesAsync(command, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<CategoryRule>> GetEnabledAsync(
        CancellationToken cancellationToken = default)
    {
        using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        // Join 分类过滤禁用分类：分类禁用即其下全部规则退出匹配，规则自身开关仍是第一道筛选。
        using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT r.id, r.name, r.pattern, r.category_id, r.target, r.is_enabled, r.priority,
                   r.is_case_sensitive, r.match_mode, r.match_text
            FROM category_rules AS r
            INNER JOIN categories AS c ON c.id = r.category_id
            WHERE r.is_enabled = 1 AND c.is_enabled = 1
            ORDER BY r.priority DESC, r.id;
            """;

        return await ReadRulesAsync(command, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<CategoryRule> AddAsync(
        CategoryRule rule,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(rule);

        using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO category_rules
                (name, pattern, match_mode, match_text, category_id, target, is_enabled, priority, is_case_sensitive)
            VALUES
                (@name, @pattern, @match_mode, @match_text, @category_id, @target, @is_enabled, @priority, @is_case_sensitive)
            RETURNING id, name, pattern, category_id, target, is_enabled, priority, is_case_sensitive, match_mode, match_text;
            """;

        BindRule(command, rule);

        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException($"规则写入失败：{rule.Name}");
        }

        return MapRule(reader);
    }

    /// <inheritdoc />
    public async Task UpdateAsync(CategoryRule rule, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(rule);

        using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE category_rules SET
                name = @name,
                pattern = @pattern,
                match_mode = @match_mode,
                match_text = @match_text,
                category_id = @category_id,
                target = @target,
                is_enabled = @is_enabled,
                priority = @priority,
                is_case_sensitive = @is_case_sensitive
            WHERE id = @id;
            """;

        BindRule(command, rule);
        command.Parameters.AddWithValue("@id", rule.Id);

        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task DeleteAsync(long id, CancellationToken cancellationToken = default)
    {
        using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM category_rules WHERE id = @id;";
        command.Parameters.AddWithValue("@id", id);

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
        command.CommandText = "UPDATE category_rules SET is_enabled = @is_enabled WHERE id = @id;";
        command.Parameters.AddWithValue("@is_enabled", isEnabled ? 1 : 0);
        command.Parameters.AddWithValue("@id", id);

        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task UpdatePrioritiesAsync(
        IReadOnlyList<long> orderedRuleIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(orderedRuleIds);

        if (orderedRuleIds.Count == 0)
        {
            return;
        }

        using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        // 单事务完成整体重排，中途失败不会留下半新半旧的优先级。
        using var transaction = (SqliteTransaction)await connection
            .BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);

        for (var index = 0; index < orderedRuleIds.Count; index++)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "UPDATE category_rules SET priority = @priority WHERE id = @id;";

            // 列表首位优先级最高，故用倒序数值，使数值越大越先匹配。
            command.Parameters.AddWithValue("@priority", orderedRuleIds.Count - index);
            command.Parameters.AddWithValue("@id", orderedRuleIds[index]);

            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task ApplyMatchesAsync(
        IReadOnlyList<RuleMatchResult> matches,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(matches);

        if (matches.Count == 0)
        {
            return;
        }

        using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        using var transaction = (SqliteTransaction)await connection
            .BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);

        // 全量替换每个条目的分类关联：先清空旧归属，再写入本轮全部命中分类。
        // 未命中的条目也要执行清理，确保规则调整后旧的错误归类被撤销。
        using var clearCommand = connection.CreateCommand();
        clearCommand.Transaction = transaction;
        clearCommand.CommandText = "DELETE FROM media_item_categories WHERE media_id = @media_id;";
        var mediaIdParam = clearCommand.Parameters.Add("@media_id", SqliteType.Integer);

        using var insertCommand = connection.CreateCommand();
        insertCommand.Transaction = transaction;
        insertCommand.CommandText =
            "INSERT OR IGNORE INTO media_item_categories (media_id, category_id) VALUES (@media_id, @category_id);";
        var insertMediaIdParam = insertCommand.Parameters.Add("@media_id", SqliteType.Integer);
        var categoryParam = insertCommand.Parameters.Add("@category_id", SqliteType.Integer);

        foreach (var match in matches)
        {
            mediaIdParam.Value = match.MediaId;
            await clearCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

            insertMediaIdParam.Value = match.MediaId;

            foreach (var categoryId in match.CategoryIds.Distinct())
            {
                categoryParam.Value = categoryId;
                await insertCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static void BindRule(SqliteCommand command, CategoryRule rule)
    {
        command.Parameters.AddWithValue("@name", rule.Name);
        command.Parameters.AddWithValue("@pattern", rule.Pattern);
        command.Parameters.AddWithValue("@match_mode", (int)rule.MatchMode);
        command.Parameters.AddWithValue("@match_text", rule.MatchText);
        command.Parameters.AddWithValue("@category_id", rule.CategoryId);
        command.Parameters.AddWithValue("@target", (int)rule.Target);
        command.Parameters.AddWithValue("@is_enabled", rule.IsEnabled ? 1 : 0);
        command.Parameters.AddWithValue("@priority", rule.Priority);
        command.Parameters.AddWithValue("@is_case_sensitive", rule.IsCaseSensitive ? 1 : 0);
    }

    private static async Task<IReadOnlyList<CategoryRule>> ReadRulesAsync(
        SqliteCommand command,
        CancellationToken cancellationToken)
    {
        var rules = new List<CategoryRule>();
        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rules.Add(MapRule(reader));
        }

        return rules;
    }

    private static CategoryRule MapRule(SqliteDataReader reader) => new()
    {
        Id = reader.GetInt64(0),
        Name = reader.GetString(1),
        Pattern = reader.GetString(2),
        CategoryId = reader.GetInt64(3),
        Target = (RuleMatchTarget)reader.GetInt32(4),
        IsEnabled = reader.GetInt32(5) != 0,
        Priority = reader.GetInt32(6),
        IsCaseSensitive = reader.GetInt32(7) != 0,
        MatchMode = (RuleMatchMode)reader.GetInt32(8),
        MatchText = reader.GetString(9)
    };
}
