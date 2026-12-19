/**
 * 宽高比变更纪元：条目宽高比异步写回时的统一广播通道。
 * 职责：以单调递增的版本号与 Changed 事件，让等高布局在任意来源的宽高比变化后自动重建行表，
 *       不再依赖每个回填路径逐一记得调用布局的失效方法。
 * 复用约定：所有宽高比来源统一收口到 MediaItemViewModel.NotifyAspectRatioChanged，
 *          由它在值真正变化时调用 NotifyChanged；布局在 InitializeForContextCore 订阅、
 *          UninitializeForContextCore 退订。
 * 关键约束：通知须在 UI 线程发出（订阅者直接 InvalidateMeasure）；版本号只供诊断与测试断言，
 *          不参与布局计算，去重仍由条目的 _notifiedAspectRatio 承担。
 */

using System.Threading;

namespace ZhaiPhotos.Controls;

/// <summary>宽高比变更纪元，供等高布局自动识别宽高比写回并重建行表。</summary>
public static class AspectRatioEpoch
{
    private static int _current;

    /// <summary>当前纪元值，单调递增；仅供诊断与测试断言。</summary>
    public static int Current => Volatile.Read(ref _current);

    /// <summary>宽高比已变更；订阅者须在 UI 线程处理。</summary>
    public static event EventHandler? Changed;

    /// <summary>广播一次宽高比变更。</summary>
    public static void NotifyChanged()
    {
        Interlocked.Increment(ref _current);
        Changed?.Invoke(null, EventArgs.Empty);
    }
}
