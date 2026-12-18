/**
 * 启动阶段计时（诊断开关）。
 * 职责：用单调时钟记录启动链关键阶段的时间戳与相邻耗时，经 AppLog 输出到启动日志。
 * 复用约定：仅在环境变量 ZHAI_STARTUP_TRACE=1 时生效；默认关闭时调用空返回，不产生日志写入。
 * 关键约束：只记录阶段名、耗时与不含隐私的计数，不写路径、IP 等敏感信息；
 *          同一阶段可能多次出现，用于对比重复加载等行为。
 */

using System.Diagnostics;
using System.Globalization;

namespace ZhaiPhotos.Core.Utilities;

/// <summary>启动阶段计时诊断工具。</summary>
public static class StartupTrace
{
    /// <summary>开启计时的环境变量名：值为 1 时生效。</summary>
    public const string EnvironmentVariableName = "ZHAI_STARTUP_TRACE";

    /// <summary>是否已启用计时。</summary>
    public static bool IsEnabled { get; } =
        string.Equals(
            Environment.GetEnvironmentVariable(EnvironmentVariableName),
            "1",
            StringComparison.Ordinal);

    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    private static readonly object Gate = new();
    private static double _lastMilliseconds;

    /// <summary>记录一个启动阶段；未启用时直接返回。</summary>
    /// <param name="stage">阶段名（中文或英文短标签）。</param>
    /// <param name="detail">附加的无隐私细节（可选）。</param>
    public static void Mark(string stage, string? detail = null)
    {
        if (!IsEnabled)
        {
            return;
        }

        var now = Clock.Elapsed.TotalMilliseconds;

        lock (Gate)
        {
            var delta = now - _lastMilliseconds;
            _lastMilliseconds = now;
            var message = detail is null
                ? string.Create(CultureInfo.InvariantCulture, $"{stage}（+{delta:F1} ms，累计 {now:F1} ms）")
                : string.Create(CultureInfo.InvariantCulture, $"{stage}（+{delta:F1} ms，累计 {now:F1} ms）：{detail}");

            AppLog.Info("Startup", message);
        }
    }
}
