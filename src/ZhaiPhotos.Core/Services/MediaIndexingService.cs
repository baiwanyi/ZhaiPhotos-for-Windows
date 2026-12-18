/**
 * 媒体库索引服务：把本地文件夹中的图片与视频扫描入库，并与既有索引做对账；
 * 同时提供文件夹浏览时的按需懒索引入口（直读当前目录清单 + 按浏览窗口写入索引）。
 * 职责：枚举受支持文件、批量写入索引（两级内容指纹）、移除已失效记录、更新扫描源的最后扫描时间；
 *      按目录直读清单（不递归）与按路径窗口入库供浏览驱动索引复用同一套指纹与写入逻辑。
 * 复用约定：目录枚举经 IMediaFileEnumerator 注入（默认实现走 System.IO.EnumerationOptions），
 *          便于测试替换；时间统一取自注入的 TimeProvider，便于测试；
 *          指纹统一经 MediaContentHasher 计算，供独立收藏表按内容跨目录关联。
 * 关键约束：枚举必须跳过重解析点（符号链接与目录联接），否则会遇到目录环或读取到库外内容；
 *          对账须在本次扫描全部写入完成后进行，中途失败不得触发删除，以防数据丢失；
 *          删除索引行不清理收藏与分组（收藏按内容指纹独立存在，删除后收藏转为缺失状态）；
 *          【对账误删防护】枚举期间出现不可访问目录时，本次扫描一律不执行对账删除——
 *          目录不可访问会让其子树的条目从「本次发现集合」中缺席，此时对账会把这些仍然存在
 *          的条目误判为失效并连带删除收藏、分类与分组关系，属不可逆损失；
 *          宁可留下僵尸条目（待下次成功扫描清理），也绝不误删；
 *          【节流】规模化扫描必须逐批让出 IO：连续满负荷推进会把磁盘与写锁吃满，
 *          用户此间浏览图库、翻页或开文件夹都会表现为卡顿甚至卡死；节流只影响总时长，不影响结果；
 *          IsFavorite、Rating、CategoryId 等用户数据的覆盖由仓储层拦截，本服务不感知。
 */

using System.Diagnostics;
using System.IO;
using ZhaiPhotos.Core.Abstractions;
using ZhaiPhotos.Core.Models;
using ZhaiPhotos.Core.Utilities;

namespace ZhaiPhotos.Core.Services;

/// <summary>文件夹浏览时的按需索引入口：直读当前目录清单并按浏览窗口写入索引。</summary>
public interface IFolderLazyIndexService
{
    /// <summary>列出目录直接包含的受支持媒体文件（不递归子目录）；尚未入库的条目主键为 0。</summary>
    /// <param name="directoryPath">目录完整路径。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<IReadOnlyList<MediaItem>> ListDirectoryAsync(
        string directoryPath,
        CancellationToken cancellationToken = default);

    /// <summary>把浏览窗口对应的文件路径写入/更新到索引库；已索引且文件未变化的条目跳过，返回按路径索引的已入库条目。</summary>
    /// <param name="paths">窗口内文件完整路径集合。</param>
    /// <param name="progress">进度上报器；上报值为本窗口累计已处理条数（含已索引跳过项）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<IReadOnlyDictionary<string, MediaItem>> IndexPathsAsync(
        IReadOnlyList<string> paths,
        IProgress<IndexingProgress>? progress = null,
        CancellationToken cancellationToken = default);
}

/// <summary>媒体库索引服务。</summary>
public sealed class MediaIndexingService : IFolderLazyIndexService
{
    private const int BatchSize = 500;

    /// <summary>当前目录直读枚举选项：不递归、不忽略不可访问异常、跳过隐藏/系统/临时与重解析点。</summary>
    private static readonly EnumerationOptions DirectFileEnumerationOptions = new()
    {
        RecurseSubdirectories = false,
        IgnoreInaccessible = false,
        AttributesToSkip = FileAttributes.Hidden
            | FileAttributes.System
            | FileAttributes.Temporary
            | FileAttributes.ReparsePoint
    };

    /// <summary>对账删除的批大小：失效条目按批提交，内存占用与子树规模解耦。</summary>
    private const int ReconcileDeleteBatchSize = 500;

    /// <summary>累计写入达到该条数后才开始批间让出。</summary>
    /// <remarks>
    /// 几千条的目录本就一两秒完成，额外等待只会让「添加文件夹」变钝；
    /// 只有规模化扫描才会长时间与前台争磁盘与数据库写锁，此时才需要主动减速。
    /// </remarks>
    private const int ThrottleStartCount = 2000;

    /// <summary>让出比例：按本批（枚举 + 写入）耗时的一半让出，使占空比稳定在五成左右。</summary>
    /// <remarks>
    /// 用比例而非固定时长：快盘上批周期短、让出随之变短，慢盘上批周期长、让出同步变长，
    /// 两种情况都能把占空比压在同一个量级；固定时长要么在慢盘上形同虚设，要么在快盘上白等。
    /// </remarks>
    private const double ThrottleRatio = 0.5;

    /// <summary>单批让出的上限：极慢的目录（网络盘、休眠盘）上批周期很长，不让前台等太久。</summary>
    private static readonly TimeSpan DefaultThrottleMaxDelay = TimeSpan.FromMilliseconds(300);

    /// <summary>低于该值的让出不值得付出计时器开销，直接略过。</summary>
    private static readonly TimeSpan MinThrottleDelay = TimeSpan.FromMilliseconds(10);

    private readonly IMediaItemRepository _mediaItems;
    private readonly ILibraryFolderRepository _libraryFolders;
    private readonly TimeProvider _timeProvider;
    private readonly IMediaFileEnumerator _fileEnumerator;
    private readonly TimeSpan _throttleMaxDelay;
    private readonly IFavoriteRepository? _favorites;
    private readonly MediaMetadataBackfillService? _metadataBackfill;
    private int _metadataBackfillRunning;

    /// <summary>初始化索引服务。</summary>
    /// <param name="mediaItems">媒体条目仓储。</param>
    /// <param name="libraryFolders">扫描源仓储。</param>
    /// <param name="timeProvider">时间提供器；为空时使用系统时间。</param>
    /// <param name="fileEnumerator">文件枚举器；为空时使用真实文件系统实现，仅供测试注入。</param>
    /// <param name="throttleMaxDelay">规模化扫描的单批让出上限；为空时用默认值，<see cref="TimeSpan.Zero"/> 表示关闭节流（仅测试使用）。</param>
    /// <param name="favorites">收藏仓储；提供时用于按快速采样指纹预筛收藏候选并确认全量指纹（可为 null 跳过候选确认）。</param>
    /// <param name="metadataBackfill">元数据回填服务；窗口索引入库后后台触发有限批次探测（可为 null 跳过）。</param>
    public MediaIndexingService(
        IMediaItemRepository mediaItems,
        ILibraryFolderRepository libraryFolders,
        TimeProvider? timeProvider = null,
        IMediaFileEnumerator? fileEnumerator = null,
        TimeSpan? throttleMaxDelay = null,
        IFavoriteRepository? favorites = null,
        MediaMetadataBackfillService? metadataBackfill = null)
    {
        ArgumentNullException.ThrowIfNull(mediaItems);
        ArgumentNullException.ThrowIfNull(libraryFolders);

        _mediaItems = mediaItems;
        _libraryFolders = libraryFolders;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _fileEnumerator = fileEnumerator ?? FileSystemMediaFileEnumerator.Instance;
        _throttleMaxDelay = throttleMaxDelay ?? DefaultThrottleMaxDelay;
        _favorites = favorites;
        _metadataBackfill = metadataBackfill;
    }

    /// <summary>扫描指定扫描源并同步索引。</summary>
    /// <param name="folder">扫描源。</param>
    /// <param name="progress">进度上报器；可为 null。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>索引结果报告。</returns>
    public async Task<IndexingReport> ScanAsync(
        LibraryFolder folder,
        IProgress<IndexingProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(folder);
        ArgumentException.ThrowIfNullOrWhiteSpace(folder.Path);

        var root = PathGuard.NormalizeDirectory(folder.Path);
        var indexedUtc = _timeProvider.GetUtcNow();
        // 直接累积为集合：对账只需要「本次发现了哪些路径」的成员判定，
        // 百万条规模下再保留一份列表会平白多出上百 MB 的引用开销。
        var discovered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var batch = new List<MediaItem>(BatchSize);
        var inaccessibleDirectories = new InaccessibleDirectoryCounter();
        var indexed = 0;

        // 批周期计时起点：含「枚举满一批」与「写入这一批」的整段时间，节流按它的比例让出。
        var batchCycleStarted = Stopwatch.GetTimestamp();

        foreach (var file in _fileEnumerator.Enumerate(root, inaccessibleDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();

            var item = CreateItem(file, indexedUtc);
            batch.Add(item);
            discovered.Add(item.Path);

            if (batch.Count < BatchSize)
            {
                continue;
            }

            indexed += await FlushBatchAsync(batch, progress, indexed, cancellationToken)
                .ConfigureAwait(false);

            // 规模化扫描时逐批让出：写锁释放后留出窗口，前台浏览的查询与缩略图解码才排得上。
            await ThrottleAsync(indexed, Stopwatch.GetElapsedTime(batchCycleStarted), cancellationToken)
                .ConfigureAwait(false);
            batchCycleStarted = Stopwatch.GetTimestamp();
        }

        if (batch.Count > 0)
        {
            indexed += await FlushBatchAsync(batch, progress, indexed, cancellationToken)
                .ConfigureAwait(false);
        }

        // 存在不可访问目录时放弃对账：其子树的条目本次不会被发现，
        // 照常对账会把它们误判为失效并连带删除收藏、分类与分组关系（不可逆）。
        var skippedReconcile = inaccessibleDirectories.Count > 0;

        // 写入已完成、进入对账：大库重扫时这一段同样可能持续很久，界面据此切换提示文案。
        if (!skippedReconcile)
        {
            progress?.Report(new IndexingProgress(indexed, IndexingPhase.Reconciling));
        }

        var removed = skippedReconcile
            ? 0
            : await ReconcileAsync(root, discovered, cancellationToken).ConfigureAwait(false);

        await _libraryFolders
            .UpdateLastScanAsync(folder.Id, indexedUtc, cancellationToken)
            .ConfigureAwait(false);

        return new IndexingReport(
            indexed,
            removed,
            indexedUtc,
            inaccessibleDirectories.Count,
            skippedReconcile);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<MediaItem>> ListDirectoryAsync(
        string directoryPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directoryPath);

        return await Task.Run<IReadOnlyList<MediaItem>>(
            () =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                var directory = new DirectoryInfo(directoryPath);

                if (!directory.Exists)
                {
                    return [];
                }

                var indexedUtc = _timeProvider.GetUtcNow();
                var items = new List<MediaItem>();

                foreach (var file in directory.EnumerateFiles("*", DirectFileEnumerationOptions))
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    if (!MediaFileClassifier.IsSupported(file.Name))
                    {
                        continue;
                    }

                    items.Add(CreateItem(file, indexedUtc));
                }

                return items;
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<string, MediaItem>> IndexPathsAsync(
        IReadOnlyList<string> paths,
        IProgress<IndexingProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(paths);

        var distinctPaths = paths
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var result = new Dictionary<string, MediaItem>(StringComparer.OrdinalIgnoreCase);

        if (distinctPaths.Count == 0)
        {
            return result;
        }

        var indexedUtc = _timeProvider.GetUtcNow();
        var batch = new List<MediaItem>(BatchSize);
        var handled = 0;

        // 已索引判定：查库取既有条目，文件大小与修改时间一致且已有采样指纹的视为已索引；
        // 这些文件不重算指纹、不写库，只计入进度后跳过（避免二次索引）。
        var existingItems = await _mediaItems.GetByPathsAsync(distinctPaths, cancellationToken).ConfigureAwait(false);
        var existingByPath = new Dictionary<string, MediaItem>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in existingItems)
        {
            existingByPath[item.Path] = item;
        }

        foreach (var path in distinctPaths)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var file = new FileInfo(path);

            if (!file.Exists || !MediaFileClassifier.IsSupported(file.Name))
            {
                continue;
            }

            handled++;
            var modifiedUtc = new DateTimeOffset(file.LastWriteTimeUtc, TimeSpan.Zero);

            if (existingByPath.TryGetValue(path, out var existing)
                && !string.IsNullOrWhiteSpace(existing.QuickHash)
                && existing.FileSize == file.Length
                && existing.ModifiedUtc == modifiedUtc)
            {
                if (handled % BatchSize == 0)
                {
                    progress?.Report(new IndexingProgress(handled));
                }

                continue;
            }

            batch.Add(CreateItem(file, indexedUtc));

            if (batch.Count >= BatchSize)
            {
                await FlushWindowBatchAsync(batch, cancellationToken).ConfigureAwait(false);
                batch.Clear();
                progress?.Report(new IndexingProgress(handled));
            }
        }

        if (batch.Count > 0)
        {
            await FlushWindowBatchAsync(batch, cancellationToken).ConfigureAwait(false);
            batch.Clear();
        }

        if (handled > 0)
        {
            progress?.Report(new IndexingProgress(handled));
        }

        // 按路径回查已入库条目：包含真实主键、采样/全量指纹与既有元数据，供浏览页面回填显示。
        var items = await _mediaItems.GetByPathsAsync(distinctPaths, cancellationToken).ConfigureAwait(false);

        foreach (var item in items)
        {
            result[item.Path] = item;
        }

        if (result.Count > 0)
        {
            StartMetadataBackfill();
        }

        return result;
    }

    /// <summary>窗口索引入库后后台推进元数据回填（最多 2 批）；同实例单飞，失败静默。</summary>
    private void StartMetadataBackfill()
    {
        if (_metadataBackfill is null || Interlocked.CompareExchange(ref _metadataBackfillRunning, 1, 0) != 0)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await _metadataBackfill.BackfillAllAsync(maxBatches: 2).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // 元数据回填为后台旁路：失败静默，未探测条目在下次窗口索引时继续推进。
            }
            finally
            {
                Interlocked.Exchange(ref _metadataBackfillRunning, 0);
            }
        });
    }

    /// <summary>写入窗口索引批次：补齐两级指纹后按路径 Upsert。</summary>
    private async Task FlushWindowBatchAsync(List<MediaItem> batch, CancellationToken cancellationToken)
    {
        await FillContentHashesAsync(batch, cancellationToken).ConfigureAwait(false);
        await _mediaItems.UpsertBatchAsync(batch, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>写入一批条目、上报进度并清空批次，返回本批写入条数。</summary>
    /// <remarks>满批与尾批共用本方法，避免「写库 + 计数 + 清空 + 上报」两处漂移。
    /// 写入前统一计算内容指纹，供独立收藏表按内容跨目录关联；单条读取失败保持 null，不阻断索引。</remarks>
    private async Task<int> FlushBatchAsync(
        List<MediaItem> batch,
        IProgress<IndexingProgress>? progress,
        int indexedBefore,
        CancellationToken cancellationToken)
    {
        await FillContentHashesAsync(batch, cancellationToken).ConfigureAwait(false);
        await _mediaItems.UpsertBatchAsync(batch, cancellationToken).ConfigureAwait(false);

        var written = batch.Count;
        batch.Clear();
        progress?.Report(new IndexingProgress(indexedBefore + written));

        return written;
    }

    /// <summary>为本批条目填充指纹：所有文件只算快速采样指纹；仅命中收藏候选的条目才计算全量 SHA-256。</summary>
    /// <remarks>
    /// 两级策略：扫描只计算快速采样指纹（大小 + 头/中/尾各 64KB），以极低读取成本建立候选预筛能力；
    /// 全量内容指纹只在快速指纹命中收藏表候选时计算并确认，确认后写回 content_hash 供收藏视图自动关联。
    /// 未变化的文件（路径 + 大小 + 修改时间一致）直接复用库中已有的快速/全量指纹，不重新读盘。
    /// </remarks>
    private async Task FillContentHashesAsync(List<MediaItem> batch, CancellationToken cancellationToken)
    {
        var pending = new List<int>();

        for (var index = 0; index < batch.Count; index++)
        {
            if (batch[index].ContentHash is null || batch[index].QuickHash is null)
            {
                pending.Add(index);
            }
        }

        if (pending.Count == 0)
        {
            return;
        }

        var existing = await _mediaItems
            .GetHashStatesByPathsAsync(
                [.. pending.Select(index => batch[index].Path)],
                cancellationToken)
            .ConfigureAwait(false);
        var stateByPath = existing.ToDictionary(state => state.Path, StringComparer.OrdinalIgnoreCase);
        var toComputeQuick = new List<int>();

        foreach (var index in pending)
        {
            var item = batch[index];

            if (stateByPath.TryGetValue(item.Path, out var state)
                && state.FileSize == item.FileSize
                && state.ModifiedUtc == item.ModifiedUtc)
            {
                var quickHash = item.QuickHash ?? state.QuickHash;
                var contentHash = item.ContentHash ?? state.ContentHash;

                if (!string.IsNullOrWhiteSpace(quickHash) || !string.IsNullOrWhiteSpace(contentHash))
                {
                    batch[index] = item with
                    {
                        QuickHash = string.IsNullOrWhiteSpace(quickHash) ? item.QuickHash : quickHash,
                        ContentHash = string.IsNullOrWhiteSpace(contentHash) ? item.ContentHash : contentHash
                    };
                }
            }

            if (batch[index].QuickHash is null)
            {
                toComputeQuick.Add(index);
            }
        }

        if (toComputeQuick.Count > 0)
        {
            var quickHashes = new string?[toComputeQuick.Count];

            await Parallel.ForAsync(
                0,
                toComputeQuick.Count,
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = 2,
                    CancellationToken = cancellationToken
                },
                (offset, token) =>
                {
                    token.ThrowIfCancellationRequested();
                    quickHashes[offset] = MediaContentHasher.TryComputeQuickHash(batch[toComputeQuick[offset]].Path);
                    return ValueTask.CompletedTask;
                }).ConfigureAwait(false);

            for (var offset = 0; offset < toComputeQuick.Count; offset++)
            {
                var index = toComputeQuick[offset];
                batch[index] = batch[index] with { QuickHash = quickHashes[offset] };
            }
        }

        if (_favorites is null)
        {
            return;
        }

        // 收藏候选确认：仅快速指纹命中收藏表的条目才需要全文件 SHA-256，避免对普通文件全量读盘。
        var candidateQuickHashes = batch
            .Where(item => item.ContentHash is null && !string.IsNullOrWhiteSpace(item.QuickHash))
            .Select(item => item.QuickHash!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (candidateQuickHashes.Count == 0)
        {
            return;
        }

        var candidates = await _favorites
            .GetContentHashesByQuickHashesAsync(candidateQuickHashes, cancellationToken)
            .ConfigureAwait(false);

        if (candidates.Count == 0)
        {
            return;
        }

        var contentsByQuick = candidates.ToLookup(
            pair => pair.QuickHash,
            pair => pair.ContentHash,
            StringComparer.OrdinalIgnoreCase);

        var toConfirm = new List<int>();

        for (var index = 0; index < batch.Count; index++)
        {
            if (batch[index].ContentHash is null
                && !string.IsNullOrWhiteSpace(batch[index].QuickHash)
                && contentsByQuick.Contains(batch[index].QuickHash!))
            {
                toConfirm.Add(index);
            }
        }

        if (toConfirm.Count == 0)
        {
            return;
        }

        var confirmedHashes = new string?[toConfirm.Count];

        await Parallel.ForAsync(
            0,
            toConfirm.Count,
            new ParallelOptions
            {
                MaxDegreeOfParallelism = 2,
                CancellationToken = cancellationToken
            },
            (offset, token) =>
            {
                token.ThrowIfCancellationRequested();
                confirmedHashes[offset] = MediaContentHasher.TryComputeHash(batch[toConfirm[offset]].Path);
                return ValueTask.CompletedTask;
            }).ConfigureAwait(false);

        for (var offset = 0; offset < toConfirm.Count; offset++)
        {
            var index = toConfirm[offset];
            var item = batch[index];
            var fullHash = confirmedHashes[offset];

            if (fullHash is null)
            {
                continue;
            }

            // 只有全量指纹与收藏候选真正一致才写回：采样碰撞的文件不会被误关联。
            if (contentsByQuick[item.QuickHash!].Any(hash =>
                    string.Equals(hash, fullHash, StringComparison.OrdinalIgnoreCase)))
            {
                batch[index] = item with { ContentHash = fullHash };
            }
        }
    }

    /// <summary>由文件信息构造媒体条目。</summary>
    private static MediaItem CreateItem(FileInfo file, DateTimeOffset indexedUtc)
    {
        var createdUtc = new DateTimeOffset(file.CreationTimeUtc, TimeSpan.Zero);
        var modifiedUtc = new DateTimeOffset(file.LastWriteTimeUtc, TimeSpan.Zero);

        return new MediaItem
        {
            Path = file.FullName,
            FileName = file.Name,
            Directory = file.DirectoryName ?? string.Empty,
            Kind = MediaFileClassifier.Classify(file.Name),
            FileSize = file.Length,
            CreatedUtc = createdUtc,
            ModifiedUtc = modifiedUtc,
            IndexedUtc = indexedUtc,

            // 元数据解析在 M3/M4 完成，此处以文件系统时间兜底，取两者中较早的一个。
            TakenUtc = createdUtc <= modifiedUtc ? createdUtc : modifiedUtc
        };
    }

    /// <summary>移除目录中已不存在于文件系统的失效条目。</summary>
    /// <remarks>
    /// 逐条流式读取既有路径并即时比对，不再把整棵子树的路径物化成列表：
    /// 百万条规模下一次对账会让数百 MB 路径同时驻留托管堆（实测短路径单份约 69 MB，
    /// 按真实路径长度折算约 130 MB），造成明显的 GC 压力。
    /// 失效条目按批删除，内存占用与子树规模解耦。
    /// </remarks>
    private async Task<int> ReconcileAsync(
        string root,
        HashSet<string> found,
        CancellationToken cancellationToken)
    {
        var removed = 0;
        var stale = new List<string>(ReconcileDeleteBatchSize);

        await foreach (var path in _mediaItems
                           .EnumeratePathsUnderDirectoryAsync(root, cancellationToken)
                           .ConfigureAwait(false))
        {
            if (found.Contains(path))
            {
                continue;
            }

            stale.Add(path);

            if (stale.Count < ReconcileDeleteBatchSize)
            {
                continue;
            }

            var deleteStarted = Stopwatch.GetTimestamp();
            await _mediaItems.DeleteByPathsAsync(stale, cancellationToken).ConfigureAwait(false);
            removed += stale.Count;
            stale.Clear();

            // 对账同样按批让出：批量删除会连续持有写锁，大库首次对账时前台查询会被拖住。
            await ThrottleAsync(removed, Stopwatch.GetElapsedTime(deleteStarted), cancellationToken)
                .ConfigureAwait(false);
        }

        if (stale.Count > 0)
        {
            await _mediaItems.DeleteByPathsAsync(stale, cancellationToken).ConfigureAwait(false);
            removed += stale.Count;
        }

        return removed;
    }

    /// <summary>规模化扫描的批间让出：累计工作量不足阈值时直接返回，让出时长封顶且可经构造关闭。</summary>
    /// <param name="processed">本次累计处理条数（写入或删除）。</param>
    /// <param name="elapsed">本批实际耗时（枚举 + 写入，或单次批量删除）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <remarks>
    /// 让出只降低本任务的平均占空比，不改变处理结果与顺序；取消令牌直接作用于等待，
    /// 故用户在索引期间关闭窗口或取消任务时不会因为节流而多等。
    /// </remarks>
    private async Task ThrottleAsync(int processed, TimeSpan elapsed, CancellationToken cancellationToken)
    {
        if (processed < ThrottleStartCount || _throttleMaxDelay <= TimeSpan.Zero)
        {
            return;
        }

        var delay = elapsed * ThrottleRatio;

        if (delay > _throttleMaxDelay)
        {
            delay = _throttleMaxDelay;
        }

        if (delay < MinThrottleDelay)
        {
            return;
        }

        await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
    }
}
