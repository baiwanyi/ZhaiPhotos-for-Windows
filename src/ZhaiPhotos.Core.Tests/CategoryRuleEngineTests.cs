/**
 * 正则分类规则引擎的单元测试（M5）。
 * 职责：覆盖多规则独立累积全部命中分类、优先级排序、大小写、匹配目标与启停，并重点守护 ReDoS 四道防线。
 * 复用约定：纯逻辑测试，不依赖数据库与文件系统。
 * 关键约束：ReDoS 相关用例必须保留——超时规则被跳过而非卡死、非法正则被拒绝、
 *          超长输入被截断、批量总时限生效。这些是防止用户一条正则拖死索引线程的唯一保障。
 */

using System.Text.RegularExpressions;
using ZhaiPhotos.Core.Models;
using ZhaiPhotos.Core.Services;
using Xunit;

namespace ZhaiPhotos.Core.Tests;

/// <summary>CategoryRuleEngine 测试。</summary>
public sealed class CategoryRuleEngineTests
{
    [Fact]
    public void Match_规则命中_返回对应分类()
    {
        var rules = new[] { CreateRule(1, 100, @"IMG_\d{4}") };
        var item = CreateItem(1, "IMG_2026.jpg");

        var result = CategoryRuleEngine.Match(item, Compile(rules));

        Assert.Equal(1, result.MediaId);
        Assert.Equal([100], result.CategoryIds);
    }

    [Fact]
    public void Match_未命中_分类为空()
    {
        var rules = new[] { CreateRule(1, 100, @"IMG_\d{4}") };
        var item = CreateItem(1, "screenshot.png");

        var result = CategoryRuleEngine.Match(item, Compile(rules));

        Assert.Empty(result.CategoryIds);
    }

    [Fact]
    public void Match_命中多条规则_独立收集全部分类()
    {
        var rules = new[]
        {
            CreateRule(1, 100, @"IMG_", priority: 1),
            CreateRule(2, 200, @"IMG_\d{4}", priority: 10)
        };

        // 不再命中即停止：首条规则命中后，后续规则仍继续参与并贡献分类。
        var result = CategoryRuleEngine.Match(CreateItem(1, "IMG_2026.jpg"), Compile(rules));

        Assert.Equal([100, 200], result.CategoryIds);
    }

    [Fact]
    public void Match_多条规则命中同一分类_结果去重()
    {
        var rules = new[]
        {
            CreateRule(1, 100, @"IMG_", priority: 1),
            CreateRule(2, 100, @"\d{4}", priority: 2)
        };

        var result = CategoryRuleEngine.Match(CreateItem(1, "IMG_2026.jpg"), Compile(rules));

        Assert.Equal([100], result.CategoryIds);
    }

    [Fact]
    public void MatchBatch_多条规则_按优先级顺序返回全部分类()
    {
        var rules = new[]
        {
            CreateRule(1, 100, @"IMG_", priority: 1),
            CreateRule(2, 200, @"IMG_\d{4}", priority: 10)
        };

        var (_, results) = CategoryRuleEngine.MatchBatch([CreateItem(1, "IMG_2026.jpg")], rules);

        Assert.Equal([200, 100], results[0].CategoryIds);
    }

    [Fact]
    public void MatchBatch_优先级相同_按编号升序排列命中分类()
    {
        var rules = new[]
        {
            CreateRule(5, 500, @"IMG_", priority: 3),
            CreateRule(2, 200, @"IMG_", priority: 3)
        };

        var (_, results) = CategoryRuleEngine.MatchBatch([CreateItem(1, "IMG_2026.jpg")], rules);

        Assert.Equal([200, 500], results[0].CategoryIds);
    }

    [Fact]
    public void MatchBatch_禁用规则不参与匹配()
    {
        var rules = new[] { CreateRule(1, 100, @"IMG_", isEnabled: false) };

        var (report, results) = CategoryRuleEngine.MatchBatch([CreateItem(1, "IMG_2026.jpg")], rules);

        Assert.Empty(results[0].CategoryIds);
        Assert.Equal(0, report.MatchedCount);
    }

    [Fact]
    public void Match_匹配完整路径_按路径判定()
    {
        var rules = new[] { CreateRule(1, 100, @"2026\\08", target: RuleMatchTarget.FullPath) };
        var item = CreateItem(1, "a.jpg", path: @"D:\Lib\2026\08\a.jpg");

        var result = CategoryRuleEngine.Match(item, Compile(rules));

        Assert.Equal([100], result.CategoryIds);
    }

    [Fact]
    public void Match_匹配扩展名_按扩展名判定()
    {
        var rules = new[] { CreateRule(1, 100, @"^\.png$", target: RuleMatchTarget.Extension) };

        Assert.Equal([100], CategoryRuleEngine.Match(CreateItem(1, "a.png"), Compile(rules)).CategoryIds);
        Assert.Empty(CategoryRuleEngine.Match(CreateItem(2, "a.jpg"), Compile(rules)).CategoryIds);
    }

    [Fact]
    public void Match_区分大小写设置生效()
    {
        var caseSensitive = new[] { CreateRule(1, 100, @"^IMG", isCaseSensitive: true) };
        var insensitive = new[] { CreateRule(2, 200, @"^IMG", isCaseSensitive: false) };

        Assert.Empty(CategoryRuleEngine.Match(CreateItem(1, "img_1.jpg"), Compile(caseSensitive)).CategoryIds);
        Assert.Equal([200], CategoryRuleEngine.Match(CreateItem(1, "img_1.jpg"), Compile(insensitive)).CategoryIds);
    }

    [Fact]
    public void Match_超长输入被截断_仍能完成匹配()
    {
        var rules = new[] { CreateRule(1, 100, @"IMG_") };
        var longName = new string('a', 9000) + "IMG_1.jpg";

        var result = CategoryRuleEngine.Match(CreateItem(1, longName), Compile(rules));

        // 文本被截断到 4096 字符，尾部内容不参与匹配，故不命中；关键是不得抛异常或卡死。
        Assert.Empty(result.CategoryIds);
    }

    [Fact]
    public void MatchBatch_批量总时限到期_提前中断并标记()
    {
        var rules = new[] { CreateRule(1, 100, @"\d+") };
        var items = Enumerable.Range(0, 500)
            .Select(i => CreateItem(i, $"file{i}.jpg"))
            .ToList();

        var (report, _) = CategoryRuleEngine.MatchBatch(items, rules, batchTimeout: TimeSpan.Zero);

        Assert.True(report.WasCancelled);
        Assert.Equal(0, report.ProcessedCount);
    }

    [Fact]
    public void MatchBatch_处理数量与命中数统计正确()
    {
        var rules = new[] { CreateRule(1, 100, @"^IMG") };
        var items = new[]
        {
            CreateItem(1, "IMG_1.jpg"),
            CreateItem(2, "IMG_2.jpg"),
            CreateItem(3, "other.png")
        };

        var (report, results) = CategoryRuleEngine.MatchBatch(items, rules, TimeSpan.FromSeconds(10));

        Assert.Equal(3, report.ProcessedCount);
        Assert.Equal(2, report.MatchedCount);
        Assert.Equal(3, results.Count);
    }

    [Fact]
    public void MatchBatch_非法正则被跳过_不阻断整批()
    {
        var rules = new[]
        {
            CreateRule(1, 100, @"([a-z"),
            CreateRule(2, 200, @"IMG_")
        };

        var (_, results) = CategoryRuleEngine.MatchBatch(
            [CreateItem(1, "IMG_2026.jpg")],
            rules,
            TimeSpan.FromSeconds(10));

        Assert.Equal([200], results[0].CategoryIds);
    }

    [Fact]
    public void ValidatePattern_合法正则_通过校验()
    {
        var result = CategoryRuleHelper.ValidatePattern(@"IMG_\d{4}");

        Assert.True(result.IsValid);
        Assert.Equal(string.Empty, result.ErrorMessage);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void ValidatePattern_空白输入_校验失败(string? pattern)
    {
        var result = CategoryRuleHelper.ValidatePattern(pattern);

        Assert.False(result.IsValid);
        Assert.Contains("不能为空", result.ErrorMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void ValidatePattern_语法非法_校验失败并给出原因()
    {
        var result = CategoryRuleHelper.ValidatePattern(@"([a-z");

        Assert.False(result.IsValid);
        Assert.Contains("无效", result.ErrorMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void ValidatePattern_超出长度上限_校验失败()
    {
        var result = CategoryRuleHelper.ValidatePattern(new string('a', CategoryRuleHelper.MaxPatternLength + 1));

        Assert.False(result.IsValid);
        Assert.Contains("过长", result.ErrorMessage, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(RuleMatchMode.StartsWith, "weibo-", "^(weibo-)")]
    [InlineData(RuleMatchMode.EndsWith, "weibo-", "(weibo-)$")]
    [InlineData(RuleMatchMode.Contains, "weibo-", "(weibo-)")]
    [InlineData(RuleMatchMode.StartsWith, "  weibo-  ", "^(weibo-)")]
    [InlineData(RuleMatchMode.StartsWith, "a.b+c", @"^(a\.b\+c)")]
    [InlineData(RuleMatchMode.Regex, @"^weibo-", "^weibo-")]
    public void BuildPattern_按匹配方式生成最终正则(
        RuleMatchMode mode,
        string text,
        string expected)
    {
        Assert.Equal(expected, CategoryRuleHelper.BuildPattern(mode, text));
    }

    [Fact]
    public void Match_便捷模式生成的正则_按开头匹配()
    {
        var pattern = CategoryRuleHelper.BuildPattern(RuleMatchMode.StartsWith, "weibo-");
        var rules = new[] { CreateRule(1, 100, pattern) };

        Assert.Equal([100], CategoryRuleEngine.Match(CreateItem(1, "weibo-1.jpg"), Compile(rules)).CategoryIds);
        Assert.Empty(CategoryRuleEngine.Match(CreateItem(2, "xweibo-1.jpg"), Compile(rules)).CategoryIds);
    }

    [Theory]
    [InlineData(RuleMatchMode.StartsWith)]
    [InlineData(RuleMatchMode.EndsWith)]
    [InlineData(RuleMatchMode.Contains)]
    [InlineData(RuleMatchMode.Regex)]
    public void ValidateMatch_空白输入_校验失败(RuleMatchMode mode)
    {
        var result = CategoryRuleHelper.ValidateMatch(mode, "  ");

        Assert.False(result.IsValid);
        Assert.Contains("不能为空", result.ErrorMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void ValidateMatch_便捷模式字面量_通过校验()
    {
        var result = CategoryRuleHelper.ValidateMatch(RuleMatchMode.StartsWith, "weibo-");

        Assert.True(result.IsValid);
        Assert.Equal(string.Empty, result.ErrorMessage);
    }

    [Fact]
    public void ValidateMatch_正则模式非法语法_校验失败()
    {
        var result = CategoryRuleHelper.ValidateMatch(RuleMatchMode.Regex, @"([a-z");

        Assert.False(result.IsValid);
        Assert.Contains("无效", result.ErrorMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildRegex_强制设置匹配超时()
    {
        var regex = CategoryRuleHelper.BuildRegex(CreateRule(1, 100, @"IMG_"));

        Assert.Equal(CategoryRuleHelper.MatchTimeout, regex.MatchTimeout);
    }

    [Fact]
    public void Match_触发超时的规则被标记并跳过()
    {
        // 构造一条必然回溯的模式，验证引擎不会卡死而是跳过它。
        // 超时由正则构造时的 MatchTimeout 触发，故输入只需足以引发灾难性回溯即可。
        var rules = new[] { CreateRule(1, 100, @"(a+)+$") };
        var compiled = Compile(rules);

        var item = CreateItem(1, new string('a', 30) + "!");
        var result = CategoryRuleEngine.Match(item, compiled);

        // 不挂起且有结果；该规则被标记为危险，且本次不产生归类（即被跳过）。
        Assert.Equal(1, result.MediaId);
        Assert.True(compiled[0].IsDangerous);
        Assert.Empty(result.CategoryIds);
    }

    [Fact]
    public void Match_超时规则被跳过后_继续独立匹配后续规则()
    {
        var rules = new[]
        {
            CreateRule(1, 100, @"(a+)+$", priority: 2),
            CreateRule(2, 200, @"^a", priority: 1)
        };
        var compiled = Compile(rules);

        var result = CategoryRuleEngine.Match(CreateItem(1, new string('a', 30) + "!"), compiled);

        Assert.True(compiled[0].IsDangerous);
        Assert.Equal([200], result.CategoryIds);
    }

    private static List<CompiledRule> Compile(IEnumerable<CategoryRule> rules) =>
        rules.Select(r => new CompiledRule(r, CategoryRuleHelper.BuildRegex(r))).ToList();

    private static CategoryRule CreateRule(
        long id,
        long categoryId,
        string pattern,
        int priority = 0,
        bool isEnabled = true,
        bool isCaseSensitive = false,
        RuleMatchTarget target = RuleMatchTarget.FileName) => new()
    {
        Id = id,
        CategoryId = categoryId,
        Pattern = pattern,
        Priority = priority,
        IsEnabled = isEnabled,
        IsCaseSensitive = isCaseSensitive,
        Target = target
    };

    private static MediaItem CreateItem(
        long id,
        string fileName,
        string path = @"D:\Lib\a.jpg") => new()
    {
        Id = id,
        FileName = fileName,
        Path = path,
        Directory = @"D:\Lib",
        Kind = MediaKind.Image,
        FileSize = 1024,
        CreatedUtc = DateTimeOffset.UnixEpoch,
        ModifiedUtc = DateTimeOffset.UnixEpoch,
        IndexedUtc = DateTimeOffset.UnixEpoch
    };
}
