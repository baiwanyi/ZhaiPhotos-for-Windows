/**
 * 媒体两级指纹后台回填服务。
 * 职责：为存量条目补齐快速采样指纹，并为快速指纹命中收藏候选的条目补算全量 SHA-256 确认。
 * 复用约定：与 MediaMetadataBackfillService 保持同一套批大小、批间节流与批次数上限约定；
 *          指纹计算统一经 MediaContentHasher，写回经 IMediaItemRepository.UpdateHashBatchAsync；
 *          收藏表的采样指纹缺口经 IFavoriteRepository.FillMissingQuickHashesAsync 补齐。
 * 关键约束：读取失败的文件写入空串作为「不可计算」终态，否则会被每轮回填反复捞取；
 *          非收藏候选的普通条目只补采样指纹，不读取全文件，避免索引与回填重复全量读盘；
 *          后台回填支持暂停：索引扫描期间必须让路，否则两者争抢磁盘会显著拖慢扫描。
 */

using ZhaiPhotos.Core.Abstractions;
using ZhaiPhotos.Core.Models;

namespace ZhaiPhotos.Core.Services;

/// <summary>媒体两级指纹后台回填服务。</summary>
public sealed class MediaHashBackfillService
{
    private const int BatchSize = 200;
    private const int DefaultMaxBatches = 25;
    private static readonly TimeSpan PausePollInterval = TimeSpan.FromMilliseconds(500);

    private readonly IMediaItemRepository _mediaItems;
    private readonly IFavoriteRepository _favorites;
    private readonly TimeSpan _batchInterval;
    private volatile bool _isPaused;

    /// <summary>初始化指纹回填服务。</summary>
    /// <param name="mediaItems">媒体条目仓储。</param>
    /// <param name="favorites">收藏仓储；用于补收藏采样指纹并识别收藏候选。</param>
    /// <param name="batchInterval">批与批之间的让出间隔；为空时使用默认值。</param>
    public MediaHashBackfillService(
        IMediaItemRepository mediaItems,
        IFavoriteRepository favorites,
        TimeSpan? batchInterval = null)
    {
        ArgumentNullException.ThrowIfNull(mediaItems);
        ArgumentNullException.ThrowIfNull(favorites);

        _mediaItems = mediaItems;
        _favorites = favorites;
        _batchInterval = batchInterval ?? TimeSpan.FromMilliseconds(1500);
    }

    /// <summary>暂停后台回填：索引扫描期间调用，避免与扫描争抢磁盘。</summary>
    public void Pause() => _isPaused = true;

    /// <summary>恢复后台回填；暂停期间循环会等待而不退出，恢复后从未完成批次继续。</summary>
    public void Resume() => _isPaused = false;

    /// <summary>回填一批待处理条目：补采样指纹，必要时对收藏候选补全量确认。</summary>
    /// <param name="progress">进度上报器；可为 null，上报值为本批已处理条数。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>本批处理条数；为 0 表示已无待处理条目或处于暂停状态。</returns>
    public async Task<int> BackfillBatchAsync(
        IProgress<int>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (_isPaused)
        {
            return 0;
        }

        var pending = await _mediaItems.GetHashPendingAsync(BatchSize, cancellationToken).ConfigureAwait(false);

        if (pending.Count == 0)
        {
            return 0;
        }

        // 第一步：仅读取采样区间补齐快速指纹（缺失才读，已有则直接沿用）。
        var quickHashes = new string?[pending.Count];

        for (var index = 0; index < pending.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var item = pending[index];
            quickHashes[index] = !string.IsNullOrWhiteSpace(item.QuickHash)
                ? item.QuickHash
                : MediaContentHasher.TryComputeQuickHash(item.Path);
        }

        // 第二步：只对采样指纹命中收藏表的条目补全量；普通条目保持 content_hash 为空，等收藏时再算。
        var candidateQuickHashes = new List<string>();

        for (var index = 0; index < pending.Count; index++)
        {
            if (pending[index].ContentHash is null && !string.IsNullOrWhiteSpace(quickHashes[index]))
            {
                candidateQuickHashes.Add(quickHashes[index]!);
            }
        }

        HashSet<string> candidateSet = new(StringComparer.OrdinalIgnoreCase);

        if (candidateQuickHashes.Count > 0)
        {
            var candidates = await _favorites
                .GetContentHashesByQuickHashesAsync(
                    [.. candidateQuickHashes.Distinct(StringComparer.OrdinalIgnoreCase)],
                    cancellationToken)
                .ConfigureAwait(false);

            foreach (var (quickHash, _) in candidates)
            {
                candidateSet.Add(quickHash);
            }
        }

        var updates = new List<(long Id, string? ContentHash, string? QuickHash)>(pending.Count);

        for (var index = 0; index < pending.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var item = pending[index];
            var quickHash = string.IsNullOrWhiteSpace(quickHashes[index])
                ? string.Empty
                : quickHashes[index]!;
            var contentHash = item.ContentHash;

            if (contentHash is null && !string.IsNullOrWhiteSpace(quickHash) && candidateSet.Contains(quickHash))
            {
                var fullHash = await Task.Run(() => MediaContentHasher.TryComputeHash(item.Path), cancellationToken)
                    .ConfigureAwait(false);

                // 空串为不可计算终态，避免失败文件在每轮回填里反复被捞取。
                contentHash = string.IsNullOrWhiteSpace(fullHash) ? string.Empty : fullHash;
            }

            updates.Add((item.Id, contentHash, quickHash));
        }

        await _mediaItems.UpdateHashBatchAsync(updates, cancellationToken).ConfigureAwait(false);
        progress?.Report(updates.Count);
        return updates.Count;
    }

    /// <summary>持续回填直至没有待处理条目、达到批次上限或任务被取消。</summary>
    /// <param name="progress">进度上报器；可为 null。</param>
    /// <param name="maxBatches">本次最多推进的批次数。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>本次累计处理条数。</returns>
    public async Task<int> BackfillAllAsync(
        IProgress<int>? progress = null,
        int maxBatches = DefaultMaxBatches,
        CancellationToken cancellationToken = default)
    {
        // 收藏表缺失的采样指纹优先补齐：这是重新索引时旧收藏仍可自动关联的前提。
        await _favorites.FillMissingQuickHashesAsync(MediaContentHasher.TryComputeQuickHash, cancellationToken)
            .ConfigureAwait(false);

        var total = 0;
        var batches = 0;

        while (!cancellationToken.IsCancellationRequested && batches < maxBatches)
        {
            // 索引扫描期间暂停让路：等待恢复而不退出循环，索引结束后继续推进未完成批次。
            while (_isPaused && !cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(PausePollInterval, cancellationToken).ConfigureAwait(false);
            }

            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            var processed = await BackfillBatchAsync(progress, cancellationToken).ConfigureAwait(false);

            if (processed == 0)
            {
                break;
            }

            total += processed;
            batches++;

            if (batches >= maxBatches)
            {
                break;
            }

            await Task.Delay(_batchInterval, cancellationToken).ConfigureAwait(false);
        }

        return total;
    }
}
