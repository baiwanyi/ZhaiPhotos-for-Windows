/**
 * 解码优先级闸门单元测试。
 * 职责：锁定「首屏高优先级请求在满负荷时先于普通请求准入」以及取消等待者的语义，
 *       这是首屏缩略图优先渲染的核心保证。
 * 复用约定：直接实例化 ThumbnailService.PriorityDecodeGate（经 InternalsVisibleTo 暴露），
 *          不触碰 WinUI 视觉树与 DispatcherQueue，可完全离线运行。
 * 关键约束：闸门并发上限为 1 时才能稳定制造「槽位占满 + 排队」场景；
 *          断言用 Task.WhenAny 的先后而非完成时序的毫秒差，避免调度抖动导致假失败。
 */

using ZhaiPhotos.Services;
using Xunit;

namespace ZhaiPhotos.UI.Tests.Services;

/// <summary>解码优先级闸门测试。</summary>
public sealed class PriorityDecodeGateTests
{
    [Theory]
    [InlineData(8, true, 2)]
    [InlineData(16, true, 2)]
    [InlineData(8, false, 4)]
    [InlineData(16, false, 8)]
    [InlineData(2, false, 2)]
    public void CalculateDecodeConcurrency_按处理核数与寻道惩罚推导上限(
        int processorCount, bool incursSeekPenalty, int expected)
    {
        Assert.Equal(expected, ThumbnailService.CalculateDecodeConcurrency(processorCount, incursSeekPenalty));
    }

    [Fact]
    public async Task 满负荷时_高优先级请求先于普通请求准入()
    {
        using var gate = new ThumbnailService.PriorityDecodeGate(maxConcurrency: 1);

        // 先占满唯一槽位。
        await gate.WaitAsync(highPriority: false, CancellationToken.None);

        // 普通请求先排队，高优先级请求后到。
        var normal = gate.WaitAsync(highPriority: false, CancellationToken.None);
        var high = gate.WaitAsync(highPriority: true, CancellationToken.None);

        // 释放槽位：应转交给后到的高优先级请求。
        gate.Release();

        var first = await Task.WhenAny(high, normal);
        Assert.Same(high, first);
        Assert.True(high.IsCompletedSuccessfully);
        Assert.False(normal.IsCompleted);

        // 依次释放，让剩余等待者收口，避免悬挂任务。
        gate.Release();
        await normal;
        gate.Release();
    }

    [Fact]
    public async Task 同优先级等待者按先进先出准入()
    {
        using var gate = new ThumbnailService.PriorityDecodeGate(maxConcurrency: 1);
        await gate.WaitAsync(highPriority: false, CancellationToken.None);

        var first = gate.WaitAsync(highPriority: false, CancellationToken.None);
        var second = gate.WaitAsync(highPriority: false, CancellationToken.None);

        gate.Release();
        Assert.True(first.IsCompletedSuccessfully);
        Assert.False(second.IsCompleted);

        gate.Release();
        await second;
        gate.Release();
    }

    [Fact]
    public async Task 取消的等待者_不占用后续槽位()
    {
        using var gate = new ThumbnailService.PriorityDecodeGate(maxConcurrency: 1);
        await gate.WaitAsync(highPriority: false, CancellationToken.None);

        using var cts = new CancellationTokenSource();
        var canceled = gate.WaitAsync(highPriority: true, cts.Token);
        var normal = gate.WaitAsync(highPriority: false, CancellationToken.None);

        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled);

        // 槽位应跳过已取消的高优先级等待者，交给普通请求。
        gate.Release();
        Assert.True(normal.IsCompletedSuccessfully);
        gate.Release();
    }

    [Fact]
    public async Task 有空槽且无排队时_直接进入()
    {
        using var gate = new ThumbnailService.PriorityDecodeGate(maxConcurrency: 2);

        await gate.WaitAsync(highPriority: false, CancellationToken.None);
        await gate.WaitAsync(highPriority: true, CancellationToken.None);

        gate.Release();
        gate.Release();

        // 两次释放后计数归零，下一请求仍可直接进入而不悬挂。
        await gate.WaitAsync(highPriority: false, CancellationToken.None);
        gate.Release();
    }
}
