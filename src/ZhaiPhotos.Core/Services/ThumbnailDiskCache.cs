/**
 * 缩略图磁盘缓存。
 * 职责：把编码后的缩略图字节持久化到本地目录，容量超限时按访问时间驱逐最旧条目，
 *       让二次浏览与重启后的首屏跳过「读原图 → 解码 → 重采样 → 编码」全链路。
 * 复用约定：条目由 ThumbnailService 在编码管线内写入；读取端只认本类定义的条目格式；
 *          缓存目录统一取 AppPaths.ThumbnailCacheDirectory，禁止另立目录。
 * 关键约束：本类是纯字节 IO 设施，不触碰任何 WinUI 类型，放 Core 以便单元测试；
 *          缓存键改为媒体稳定标识（入库条目的主键 / 未入库条目的路径派生键），
 *          文件改名或移动不再让缓存整体失效；
 *          不在启动时递归枚举数万目录、不持有全量条目字典——十万级条目下这两项是主要瓶颈；
 *          容量账本写入时增量维护，首屏后由应用显式异步校准一次（扫描既有总量并合并扫描期增量）；
 *          校准完成前不执行驱逐，校准后超限才按文件访问时间驱逐；
 *          条目头携带源文件 mtime + 大小指纹，源文件被编辑后旧缩略图自动失效；
 *          源文件不存在时仍允许命中并保留缓存，供缺失收藏展示缩略图；
 *          收藏条目的缓存（缓存键 h{content_hash}）永久豁免：容量驱逐与 Invalidate 均不删除，
 *          仅当收藏取消后才回归普通 LRU 管理；豁免集合由缓存异步加载快照，未就绪时保守跳过；
 *          全部失败（磁盘满、权限、文件被占用）一律静默——磁盘缓存是加速层，
 *          任何故障都不允许影响主解码路径，最多退化为重新编码。
 */

using System.IO;
using System.Security.Cryptography;
using ZhaiPhotos.Core.Models;
using ZhaiPhotos.Core.Utilities;

namespace ZhaiPhotos.Core.Services;

/// <summary>缩略图磁盘缓存。</summary>
public interface IThumbnailDiskCache
{
    /// <summary>读取条目；未命中、源文件已变化或条目损坏时返回 null（并清理失效条目）。</summary>
    /// <param name="cacheKey">媒体稳定标识。</param>
    /// <param name="sourcePath">源媒体文件完整路径，仅用于指纹校验。</param>
    /// <param name="bucket">解码档位（物理像素最长边）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<byte[]?> TryGetAsync(string cacheKey, string sourcePath, int bucket, CancellationToken cancellationToken = default);

    /// <summary>写入条目；内部含原子替换与容量驱逐，调用方可 await（测试）或弃任务（生产热路径）。</summary>
    /// <param name="cacheKey">媒体稳定标识。</param>
    /// <param name="sourcePath">源媒体文件完整路径，仅用于指纹头。</param>
    /// <param name="bucket">解码档位（物理像素最长边）。</param>
    /// <param name="payload">编码后的图像字节（不含指纹头，由本类负责添加）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task StoreAsync(string cacheKey, string sourcePath, int bucket, byte[] payload, CancellationToken cancellationToken = default);

    /// <summary>删除指定媒体在全部档位上的条目。</summary>
    /// <param name="cacheKey">媒体稳定标识。</param>
    void Invalidate(string cacheKey);

    /// <summary>校准容量账本：扫描磁盘既有条目总量并合并扫描期间的增量，完成后超限才执行驱逐。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    Task CalibrateLedgerAsync(CancellationToken cancellationToken = default);

    /// <summary>异步刷新收藏缓存键快照（h{内容指纹}），供驱逐与失效豁免判定；加载完成前保守跳过。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    Task RefreshPinnedKeysAsync(CancellationToken cancellationToken = default);
}

/// <summary>基于文件系统目录的缩略图缓存实现。</summary>
/// <remarks>
/// 分桶：两级各取 2 个十六进制字符，共 256 × 256 = 65536 个叶目录；同一媒体的全部档位聚在同一桶内，
/// 删除的局部性好。读取时按缓存键直接定址查盘，重启后首屏无需等待任何扫描。
/// 访问序：每次命中按节流阈值回写文件 LastWriteTimeUtc，跨进程持久；容量账本写入时增量维护，
/// 首屏后经 CalibrateLedgerAsync 显式校准一次既有总量，超限时才枚举目录驱逐到 90%。
/// </remarks>
public sealed class ThumbnailDiskCache : IThumbnailDiskCache, IDisposable
{
    /// <summary>条目指纹头长度：源文件 mtime（8 字节）+ 源文件大小（8 字节）。</summary>
    private const int HeaderLength = 16;

    /// <summary>路径哈希截取的字节数（12 个十六进制字符）：48 位空间，冲突概率可忽略。</summary>
    private const int HashBytes = 6;

    /// <summary>LRU 容量。</summary>
    private readonly long _capacityBytes;

    /// <summary>驱逐目标：超限后裁剪到容量的 90%，避免频繁触发驱逐。</summary>
    private const double EvictionTargetRatio = 0.9;

    /// <summary>命中 touch 节流阈值：磁盘 LastWriteTime 仅作为跨会话访问序代理。</summary>
    private static readonly TimeSpan TouchThrottle = TimeSpan.FromSeconds(60);

    /// <summary>无法降到目标容量（多为收藏条目占满）时的驱逐退避时长，避免每次写入都全量枚举目录。</summary>
    private const long EvictionRetryBackoffMs = 60_000;

    private static readonly IReadOnlySet<string> EmptyPinnedKeys = new HashSet<string>();

    private readonly string _directory;
    private readonly object _ledgerGate = new();
    private long _totalBytes;
    private bool _ledgerCalibrated;
    private bool _calibrationInProgress;
    private long _nextEvictionAllowedAt;

    /// <summary>收藏缓存键异步加载器：返回需永久豁免驱逐与清理的缓存键（h{内容指纹}）。</summary>
    /// <remarks>绝不在驱逐 / 失效路径同步调用；仅由 RefreshPinnedKeysAsync 在后台拉取并更新快照。</remarks>
    private readonly Func<CancellationToken, Task<IReadOnlySet<string>>>? _pinnedKeysLoader;
    private readonly object _pinGate = new();
    private readonly SemaphoreSlim _pinnedRefreshGate = new(1, 1);
    private IReadOnlySet<string> _pinnedKeys = EmptyPinnedKeys;
    private bool _pinnedKeysLoaded;

    /// <summary>路径哈希统一使用 UTF-8：跨进程 / 跨机器结果一致。</summary>
    private static readonly System.Text.Encoding TextEncoding = System.Text.Encoding.UTF8;

    /// <summary>初始化磁盘缓存。</summary>
    /// <param name="directory">条目存放目录。</param>
    /// <param name="capacityBytes">LRU 容量（字节）。</param>
    /// <param name="pinnedKeysLoader">收藏缓存键异步加载器；返回的缓存键在驱逐与 Invalidate 时均受保护。</param>
    public ThumbnailDiskCache(
        string directory,
        long capacityBytes,
        Func<CancellationToken, Task<IReadOnlySet<string>>>? pinnedKeysLoader = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentOutOfRangeException.ThrowIfLessThan(capacityBytes, HeaderLength);

        _directory = directory;
        _capacityBytes = capacityBytes;
        _pinnedKeysLoader = pinnedKeysLoader;
    }

    /// <inheritdoc />
    public async Task<byte[]?> TryGetAsync(
        string cacheKey, string sourcePath, int bucket, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cacheKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);

        var entryPath = GetEntryRelativePath(cacheKey, bucket);
        var target = Path.Combine(_directory, entryPath);

        byte[] bytes;

        try
        {
            bytes = await File.ReadAllBytesAsync(target, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 读不到（被占用 / 已被驱逐）按 miss 处理，走主解码路径。
            return null;
        }

        if (bytes.Length < HeaderLength || !IsSourceUnchanged(sourcePath, bytes))
        {
            // 源文件已编辑或条目损坏：旧缩略图不再可信，即时删除避免后续重复命中。
            Discard(target);
            return null;
        }

        RecordHit(target);

        return bytes[HeaderLength..];
    }

    /// <inheritdoc />
    public async Task StoreAsync(
        string cacheKey, string sourcePath, int bucket, byte[] payload, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(payload);
        ArgumentException.ThrowIfNullOrWhiteSpace(cacheKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);

        if (payload.Length == 0)
        {
            return;
        }

        FileInfo? source;
        try
        {
            source = new FileInfo(sourcePath);

            if (!source.Exists)
            {
                return;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }

        var entryPath = GetEntryRelativePath(cacheKey, bucket);
        var targetPath = Path.Combine(_directory, entryPath);
        var entrySize = HeaderLength + payload.Length;

        // 覆盖写须先记下旧大小，写入后用「新-旧」增量记账，避免总量虚高或漏增。
        var previousLength = FileExistsLength(targetPath);

        try
        {
            // temp + 原子替换：并发写入同一档位时不会让读者看到半截文件。
            // 分桶子目录随首个条目懒创建。
            var tempPath = targetPath + ".tmp";

            Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);

            await using (var stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                WriteHeader(stream, source);
                await stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
            }

            File.Move(tempPath, targetPath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 磁盘满 / 权限 / 目标被占用（驱逐删除与并发读共享句柄）都只放弃本次写入。
            return;
        }

        RecordEntry(entrySize, previousLength);
        EvictIfNeeded();
    }

    /// <inheritdoc />
    public void Invalidate(string cacheKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cacheKey);

        // 收藏豁免快照尚未加载：无法判定该键是否受保护，暂不删除，避免误删收藏缓存。
        if (_pinnedKeysLoader is not null && !IsPinnedKeysReady())
        {
            return;
        }

        // 收藏条目的缓存永久豁免：即使调用方遗漏收藏判定，也不允许删除其缓存。
        if (GetPinnedKeys().Contains(cacheKey))
        {
            return;
        }

        foreach (var bucket in ThumbnailSizes.DecodeBuckets)
        {
            var entryPath = GetEntryRelativePath(cacheKey, bucket);
            var target = Path.Combine(_directory, entryPath);

            DeleteAndAdjustLedger(target);
        }
    }

    /// <summary>增量记账：写入/覆盖写按「新-旧」调整总量；校准前只反映本会话净变化。</summary>
    /// <param name="entrySize">本次写入后的条目字节数。</param>
    /// <param name="previousLength">写入前该条目的字节数；覆盖写时为旧值，新条目为 0。</param>
    private void RecordEntry(long entrySize, long previousLength)
    {
        lock (_ledgerGate)
        {
            // 覆盖写时旧字节不计入新增，避免总量虚高提前触发驱逐。
            _totalBytes += entrySize - previousLength;
        }
    }

    /// <summary>首次写入时扫描目录得到实际占用；不在启动时调用，避免阻塞首屏。</summary>
    private long ScanTotalBytes()
    {
        StartupTrace.Mark("DiskCache.scan.begin");

        try
        {
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true
            };

            var total = Directory
                .EnumerateFiles(_directory, "*.px", options)
                .Sum(file => FileExistsLength(file));
            StartupTrace.Mark("DiskCache.scan.end", $"{total / (1024 * 1024)} MB");

            return total;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StartupTrace.Mark("DiskCache.scan.failed");
            return 0;
        }
    }

    /// <summary>读取文件大小；不存在或不可访问时按 0 处理。</summary>
    private static long FileExistsLength(string path)
    {
        try
        {
            return new FileInfo(path).Exists ? new FileInfo(path).Length : 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    /// <summary>删除文件或目录条目并同步扣减账本；账本未校准时同样记录会话净变化。</summary>
    private void DeleteAndAdjustLedger(string path)
    {
        var size = FileExistsLength(path);

        if (size == 0)
        {
            return;
        }

        try
        {
            File.Delete(path);

            lock (_ledgerGate)
            {
                _totalBytes -= size;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 删除失败留给后续驱逐兜底。
        }
    }

    /// <summary>校验条目头指纹与源文件当前 mtime + 大小是否一致。</summary>
    /// <remarks>指纹头存在条目字节开头；源文件只做属性 stat，不再打开文件读内容。
    /// 源文件不存在时放宽为命中并保留缓存：缺失的收藏条目仍依赖这份缩略图展示，
    /// 文件重新出现后仍需通过 mtime + 大小校验，内容变化即失效重解码。</remarks>
    private static bool IsSourceUnchanged(string path, byte[] entryBytes)
    {
        try
        {
            var source = new FileInfo(path);

            if (!source.Exists)
            {
                return true;
            }

            return BitConverter.ToInt64(entryBytes, 0) == source.LastWriteTimeUtc.Ticks
                && BitConverter.ToInt64(entryBytes, 8) == source.Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>把源文件指纹写入条目流开头。</summary>
    private static void WriteHeader(Stream stream, FileInfo source)
    {
        Span<byte> header = stackalloc byte[HeaderLength];

        BitConverter.GetBytes(source.LastWriteTimeUtc.Ticks).AsSpan().CopyTo(header);
        BitConverter.GetBytes(source.Length).AsSpan().CopyTo(header[8..]);

        stream.Write(header);
    }

    /// <summary>计算条目相对路径：哈希前 4 个十六进制字符分为两级子目录，桶内文件名含档位前缀。</summary>
    private static string GetEntryRelativePath(string cacheKey, int bucket)
    {
        var hash = Convert.ToHexString(SHA256.HashData(TextEncoding.GetBytes(cacheKey)), 0, HashBytes);

        return Path.Combine(hash[..2], hash[2..4], $"{bucket}-{hash}.px");
    }

    /// <summary>命中时按节流阈值回写文件时间，作为跨会话的 LRU 访问序。</summary>
    private static void RecordHit(string target)
    {
        try
        {
            var info = new FileInfo(target);

            if (DateTimeOffset.UtcNow - info.LastWriteTimeUtc < TouchThrottle)
            {
                return;
            }

            _ = Task.Run(() =>
            {
                try
                {
                    File.SetLastWriteTimeUtc(target, DateTime.UtcNow);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // touch 失败仅影响重启后的 LRU 精度。
                }
            }, CancellationToken.None);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // stat 失败不影响命中结果。
        }
    }

    /// <inheritdoc />
    public void Dispose() => _pinnedRefreshGate.Dispose();

    /// <inheritdoc />
    public async Task CalibrateLedgerAsync(CancellationToken cancellationToken = default)
    {
        long baseline;

        lock (_ledgerGate)
        {
            if (_ledgerCalibrated || _calibrationInProgress)
            {
                return;
            }

            _calibrationInProgress = true;
            baseline = _totalBytes;
        }

        try
        {
            var scannedTotal = await Task.Run(ScanTotalBytes, cancellationToken).ConfigureAwait(false);

            lock (_ledgerGate)
            {
                // 扫描期间可能有并发写入/删除：并入相对扫描起点的净变化。
                _totalBytes = Math.Max(0, scannedTotal + (_totalBytes - baseline));
                _ledgerCalibrated = true;
            }

            StartupTrace.Mark("DiskCache.calibrated", $"{_totalBytes / (1024 * 1024)} MB");
        }
        finally
        {
            lock (_ledgerGate)
            {
                _calibrationInProgress = false;
            }
        }

        EvictIfNeeded();
    }

    /// <inheritdoc />
    public async Task RefreshPinnedKeysAsync(CancellationToken cancellationToken = default)
    {
        if (_pinnedKeysLoader is null)
        {
            return;
        }

        await _pinnedRefreshGate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            var keys = await _pinnedKeysLoader(cancellationToken).ConfigureAwait(false);

            lock (_pinGate)
            {
                _pinnedKeys = new HashSet<string>(keys, StringComparer.OrdinalIgnoreCase);
                _pinnedKeysLoaded = true;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // 存储读取失败时保留上次成功的豁免集合；未成功加载前驱逐保持保守跳过。
        }
        finally
        {
            _pinnedRefreshGate.Release();
        }

        EvictIfNeeded();
    }

    /// <summary>校准账本已就绪且超限时执行驱逐；未校准前账本只有会话增量，不能据此驱逐既有缓存。</summary>
    private void EvictIfNeeded()
    {
        lock (_ledgerGate)
        {
            if (!_ledgerCalibrated || _totalBytes <= _capacityBytes)
            {
                return;
            }
        }

        Evict();
    }

    /// <summary>按访问时间从旧到新驱逐，直到总量降到容量的 90%。</summary>
    /// <remarks>
    /// 仅在账本校准后且仍超限时由写入/校准/收藏快照刷新触发，不在首写路径扫描全部桶目录；
    /// 候选按时间排序，逐个删除并扣减记账，删除失败的文件由下次驱逐再回收。
    /// </remarks>
    private void Evict()
    {
        if (!_ledgerCalibrated || (_pinnedKeysLoader is not null && !IsPinnedKeysReady()))
        {
            return;
        }

        var now = Environment.TickCount64;

        if (now < _nextEvictionAllowedAt)
        {
            return;
        }

        var target = (long)(_capacityBytes * EvictionTargetRatio);
        StartupTrace.Mark("DiskCache.evict.begin", $"{_totalBytes / (1024 * 1024)} MB");
        var pinnedPaths = BuildPinnedPaths(GetPinnedKeys());

        FileInfo[] candidates;

        try
        {
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true
            };

            candidates = Directory
                .EnumerateFiles(_directory, "*.px", options)
                .Select(file => new FileInfo(file))
                .OrderBy(info => info.LastWriteTimeUtc)
                .ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }

        StartupTrace.Mark("DiskCache.evict.enumerated", $"{candidates.Length} 个文件");

        foreach (var candidate in candidates)
        {
            lock (_ledgerGate)
            {
                if (_totalBytes <= target)
                {
                    return;
                }
            }

            // 收藏条目的缓存永久豁免：跳过其全部档位条目，容量压力由未收藏条目承担。
            if (pinnedPaths.Contains(candidate.FullName))
            {
                continue;
            }

            try
            {
                var size = candidate.Length;
                candidate.Delete();

                lock (_ledgerGate)
                {
                    _totalBytes -= size;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 条目正被读取时删除会失败：记账保留，磁盘空间由后续驱逐再回收。
            }
        }

        // 仍超容量（收藏条目已占满或文件被占用）：退避一段时间再试，
        // 避免每次写入都触发一次全目录枚举。
        lock (_ledgerGate)
        {
            if (_totalBytes > target)
            {
                _nextEvictionAllowedAt = Environment.TickCount64 + EvictionRetryBackoffMs;
            }
        }

        StartupTrace.Mark("DiskCache.evict.end", $"{_totalBytes / (1024 * 1024)} MB");
    }

    /// <summary>取当前收藏豁免键快照：不查库、不阻塞；由 RefreshPinnedKeysAsync 在后台刷新。</summary>
    private IReadOnlySet<string> GetPinnedKeys()
    {
        if (_pinnedKeysLoader is null)
        {
            return EmptyPinnedKeys;
        }

        lock (_pinGate)
        {
            return _pinnedKeys;
        }
    }

    /// <summary>收藏豁免快照是否已成功加载过至少一次。</summary>
    private bool IsPinnedKeysReady()
    {
        lock (_pinGate)
        {
            return _pinnedKeysLoaded;
        }
    }

    /// <summary>把受保护缓存键展开为磁盘上的全部档位文件路径，供驱逐时跳过。</summary>
    private HashSet<string> BuildPinnedPaths(IReadOnlySet<string> pinnedKeys)
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var cacheKey in pinnedKeys)
        {
            foreach (var bucket in ThumbnailSizes.DecodeBuckets)
            {
                var relative = GetEntryRelativePath(cacheKey, bucket);
                paths.Add(Path.GetFullPath(Path.Combine(_directory, relative)));
            }
        }

        return paths;
    }

    /// <summary>删除失效条目（含零字节残骸）；账本按实际文件大小校准。</summary>
    private void Discard(string target)
    {
        long size;

        try
        {
            size = File.Exists(target) ? new FileInfo(target).Length : 0;
            File.Delete(target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }

        if (size > 0)
        {
            lock (_ledgerGate)
            {
                _totalBytes -= size;
            }
        }
    }
}
