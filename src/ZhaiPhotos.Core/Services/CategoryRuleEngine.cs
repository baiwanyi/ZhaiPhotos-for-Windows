/**
 * 正则分类规则引擎（M5）。
 * 职责：用全部已启用规则独立匹配媒体条目，收集命中的全部分类主键。
 * 复用约定：规则在每次批量匹配前编译一次并复用；按优先级降序、编号升序遍历确定输出顺序，
 *          但不再命中断路，所有规则都会执行，命中多个规则时条目归入多个分类。
 * 关键约束：ReDoS 防护为强制要求，四道防线缺一不可——
 *          ① 正则构造时强制 MatchTimeout；② 超时捕获后判定该规则为危险并跳过；
 *          ③ 整批匹配设有总时限，超时即中断；④ 待匹配文本长度截断，不喂入超长输入。
 *          任一环节缺失，用户一条恶意正则就足以把索引线程拖死。
 */

using System.Diagnostics;
using System.Text.RegularExpressions;
using ZhaiPhotos.Core.Models;

namespace ZhaiPhotos.Core.Services;

/// <summary>单条条目经全部规则匹配后的结果。</summary>
/// <param name="MediaId">媒体条目主键。</param>
/// <param name="CategoryIds">命中规则对应的分类主键集合（去重，按规则顺序排列；无命中为空）。</param>
public sealed record RuleMatchResult(long MediaId, IReadOnlyList<long> CategoryIds)
{
    /// <summary>是否命中至少一条规则。</summary>
    public bool IsMatched => CategoryIds.Count > 0;
}

/// <summary>批量匹配的汇总报告。</summary>
/// <param name="ProcessedCount">已处理条目数。</param>
/// <param name="MatchedCount">命中规则的条目数。</param>
/// <param name="DangerousRuleCount">因超时被判定为危险而跳过的规则数。</param>
/// <param name="WasCancelled">是否因超过总时限而提前中断。</param>
public sealed record RuleMatchReport(
    int ProcessedCount,
    int MatchedCount,
    int DangerousRuleCount,
    bool WasCancelled);

/// <summary>正则分类规则引擎。</summary>
public sealed class CategoryRuleEngine
{
    private const int MaxInputLength = 4096;

    private static readonly TimeSpan DefaultBatchTimeout = TimeSpan.FromSeconds(30);

    /// <summary>按规则集匹配单个条目；所有规则独立执行并收集全部命中分类。</summary>
    /// <param name="item">媒体条目。</param>
    /// <param name="compiledRules">已按优先级排序并编译好的规则。</param>
    /// <param name="batchDeadline">整批时限的停止计时器；超时即提前结束本条匹配。</param>
    /// <returns>匹配结果。</returns>
    public static RuleMatchResult Match(
        MediaItem item,
        IReadOnlyList<CompiledRule> compiledRules,
        Stopwatch? batchDeadline = null,
        TimeSpan batchTimeout = default)
    {
        ArgumentNullException.ThrowIfNull(item);

        var categoryIds = new List<long>();

        foreach (var compiled in compiledRules)
        {
            // 第二道防线闭环：已判定危险的规则在后续条目上直接跳过，
            // 不再每条都白耗一次 MatchTimeout（N 个条目就浪费 N 秒）。
            if (compiled.IsDangerous)
            {
                continue;
            }

            // 第三道防线闭环：总时限在规则循环内检查，而非只在条目之间检查，
            // 否则一条含多个慢规则的条目就能突破整批时限。
            if (batchDeadline is not null && batchTimeout > TimeSpan.Zero
                && batchDeadline.Elapsed >= batchTimeout)
            {
                break;
            }

            var text = CategoryRuleHelper.ExtractTargetText(
                compiled.Rule.Target,
                item.FileName,
                item.Path);

            if (text.Length > MaxInputLength)
            {
                text = text[..MaxInputLength];
            }

            try
            {
                // 规则彼此独立：命中后不回退、不中断，继续检查后续规则累积全部命中分类。
                if (compiled.Regex.IsMatch(text)
                    && !categoryIds.Contains(compiled.Rule.CategoryId))
                {
                    categoryIds.Add(compiled.Rule.CategoryId);
                }
            }
            catch (RegexMatchTimeoutException)
            {
                // 该规则存在灾难性回溯风险，跳过它继续尝试后续规则。
                compiled.IsDangerous = true;
            }
        }

        return new RuleMatchResult(item.Id, categoryIds);
    }

    /// <summary>批量匹配条目。</summary>
    /// <param name="items">待匹配的条目。</param>
    /// <param name="rules">规则集合；引擎内部会筛选已启用项并排序。</param>
    /// <param name="batchTimeout">整批匹配的总时限；为空时使用默认值。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>匹配报告与逐条结果。</returns>
    public static (RuleMatchReport Report, IReadOnlyList<RuleMatchResult> Results) MatchBatch(
        IReadOnlyList<MediaItem> items,
        IReadOnlyList<CategoryRule> rules,
        TimeSpan? batchTimeout = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(rules);

        var compiledRules = CompileRules(rules);

        var results = new List<RuleMatchResult>(items.Count);
        var matched = 0;
        var stopwatch = Stopwatch.StartNew();
        var limit = batchTimeout ?? DefaultBatchTimeout;
        var cancelled = false;

        foreach (var item in items)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // 总时限到期即中断，防止大量慢规则叠加后无限拉长任务。
            if (stopwatch.Elapsed >= limit)
            {
                cancelled = true;
                break;
            }

            var result = Match(item, compiledRules, stopwatch, limit);
            results.Add(result);

            if (result.IsMatched)
            {
                matched++;
            }
        }

        var dangerous = compiledRules.Count(r => r.IsDangerous);

        return (
            new RuleMatchReport(results.Count, matched, dangerous, cancelled),
            results);
    }

    /// <summary>筛选已启用规则、按优先级排序并编译；排序只影响结果中分类的收集顺序。</summary>
    private static List<CompiledRule> CompileRules(IReadOnlyList<CategoryRule> rules)
    {
        var compiled = new List<CompiledRule>(rules.Count);

        foreach (var rule in rules.Where(r => r.IsEnabled)
                     .OrderByDescending(r => r.Priority)
                     .ThenBy(r => r.Id))
        {
            try
            {
                compiled.Add(new CompiledRule(rule, CategoryRuleHelper.BuildRegex(rule)));
            }
            catch (ArgumentException)
            {
                // 非法正则（例如历史遗留数据）直接跳过，不阻断整批匹配。
            }
        }

        return compiled;
    }
}

/// <summary>已编译的规则与其运行时状态。</summary>
public sealed class CompiledRule
{
    /// <summary>初始化已编译规则。</summary>
    /// <param name="rule">原始规则。</param>
    /// <param name="regex">编译好的正则。</param>
    public CompiledRule(CategoryRule rule, Regex regex)
    {
        ArgumentNullException.ThrowIfNull(rule);
        ArgumentNullException.ThrowIfNull(regex);

        Rule = rule;
        Regex = regex;
    }

    /// <summary>原始规则。</summary>
    public CategoryRule Rule { get; }

    /// <summary>编译好的正则。</summary>
    public Regex Regex { get; }

    /// <summary>是否在匹配中触发过超时，即存在灾难性回溯风险。</summary>
    public bool IsDangerous { get; internal set; }
}
