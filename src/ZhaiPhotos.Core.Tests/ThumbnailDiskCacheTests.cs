/**
 * 缩略图磁盘缓存集成测试。
 * 职责：验证条目的读写闭环、源文件指纹失效、Invalidate、LRU 容量驱逐与重启后直接命中。
 * 复用约定：与仓储测试共用约定——独立临时目录、真实文件系统、xUnit 每实例独立 fixture。
 * 关键约束：驱逐用例依赖两条目访问序可区分，写入之间必须显式间隔（UtcNow 精度可达同一 tick）；
 *          指纹校验直接操作源文件 mtime，模拟用户编辑媒体文件后的缓存失效；
 *          缓存键与源文件路径解耦，改名场景须仍命中同一条目。
 */

using System.Security.Cryptography;
using System.Text;
using ZhaiPhotos.Core.Services;
using Xunit;

namespace ZhaiPhotos.Core.Tests;

/// <summary>缩略图磁盘缓存集成测试。</summary>
public sealed class ThumbnailDiskCacheTests : IDisposable
{
    private const string CacheKey = "m42";

    private readonly string _directory;
    private readonly string _sourcePath;
    private readonly byte[] _payload = Convert.FromHexString("DEADBEEF0102030405060708090A0B0C0D0E0F10");

    /// <summary>创建独立的缓存目录与源媒体文件。</summary>
    public ThumbnailDiskCacheTests()
    {
        _directory = Path.Combine(Path.GetTempPath(), "ZhaiPhotos.Tests", "Thumbs", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);

        _sourcePath = Path.Combine(_directory, "sample.jpg");
        File.WriteAllBytes(_sourcePath, new byte[256]);
    }

    /// <summary>清理临时目录。</summary>
    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
            // 文件句柄尚未释放时放弃清理，残留目录由系统临时目录策略兜底。
        }
    }

    private ThumbnailDiskCache CreateCache(long capacityBytes = 2L * 1024 * 1024 * 1024) =>
        new(_directory, capacityBytes);

    /// <summary>递归收集全部条目文件：分桶后条目位于哈希子目录内。</summary>
    private string[] EnumerateEntries() =>
        Directory.GetFiles(_directory, "*.px", SearchOption.AllDirectories);

    /// <summary>按缓存键复算条目相对路径，供测试夹具显式调整文件访问时间。</summary>
    private static string GetEntryRelativePathForTest(string cacheKey, int bucket)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(cacheKey)), 0, 6);

        return Path.Combine(hash[..2], hash[2..4], $"{bucket}-{hash}.px");
    }

    private async Task<ThumbnailDiskCache> CreateFilledCacheAsync()
    {
        var cache = CreateCache();
        await cache.StoreAsync(CacheKey, _sourcePath, 256, _payload);

        return cache;
    }

    [Fact]
    public async Task StoreAsync_后_TryGetAsync_命中且载荷一致()
    {
        var cache = await CreateFilledCacheAsync();

        var bytes = await cache.TryGetAsync(CacheKey, _sourcePath, 256);

        Assert.NotNull(bytes);
        Assert.Equal(_payload, bytes);
    }

    [Fact]
    public async Task 未写入的档位_未命中()
    {
        var cache = await CreateFilledCacheAsync();

        Assert.Null(await cache.TryGetAsync(CacheKey, _sourcePath, 512));
    }

    [Fact]
    public async Task 缓存键独立于源文件路径_改名后仍命中()
    {
        var cache = await CreateFilledCacheAsync();
        var renamed = Path.Combine(_directory, "renamed.jpg");
        File.Move(_sourcePath, renamed);

        var bytes = await cache.TryGetAsync(CacheKey, renamed, 256);

        Assert.NotNull(bytes);
        Assert.Equal(_payload, bytes);
    }

    [Fact]
    public async Task 源文件被修改后_TryGetAsync_未命中且条目被清除()
    {
        var cache = await CreateFilledCacheAsync();

        // 模拟用户编辑媒体文件：mtime 变化使指纹失配。
        File.SetLastWriteTimeUtc(_sourcePath, File.GetLastWriteTimeUtc(_sourcePath).AddMinutes(5));

        Assert.Null(await cache.TryGetAsync(CacheKey, _sourcePath, 256));

        // 失效条目应被即时删除，而非等待 LRU 驱逐。
        Assert.Empty(EnumerateEntries());
    }

    [Fact]
    public async Task 源文件被删除后_TryGetAsync_命中且保留缓存()
    {
        var cache = await CreateFilledCacheAsync();
        File.Delete(_sourcePath);

        // 缺失的收藏条目依赖既有缓存展示缩略图：源文件不存在时不得判失效或删除条目。
        var payload = await cache.TryGetAsync(CacheKey, _sourcePath, 256);

        Assert.NotNull(payload);
        Assert.NotEmpty(EnumerateEntries());
    }

    [Fact]
    public async Task Invalidate_后_未命中且磁盘条目被删除()
    {
        var cache = await CreateFilledCacheAsync();

        cache.Invalidate(CacheKey);

        Assert.Null(await cache.TryGetAsync(CacheKey, _sourcePath, 256));
        Assert.Empty(EnumerateEntries());
    }

    [Fact]
    public async Task 条目按哈希两级分桶存放()
    {
        var cache = await CreateFilledCacheAsync();

        // 条目应位于哈希前 4 个十六进制字符的两级子目录中，而非缓存根目录。
        var relative = Path.GetRelativePath(_directory, EnumerateEntries().Single());

        Assert.Equal(3, relative.Split(Path.DirectorySeparatorChar).Length);
        Assert.Empty(Directory.GetFiles(_directory, "*.px"));
    }

    [Fact]
    public async Task 超出容量_驱逐最旧条目()
    {
        // 单条 16 + 20 = 36 字节；容量只容下一条余量，写入第二条必须驱逐最旧。
        var cache = CreateCache(capacityBytes: 46);

        await cache.StoreAsync(CacheKey, _sourcePath, 256, _payload);
        await cache.CalibrateLedgerAsync();

        var firstEntry = Path.Combine(_directory, GetEntryRelativePathForTest(CacheKey, 256));
        File.SetLastWriteTimeUtc(firstEntry, DateTime.UtcNow.AddMinutes(-10));

        const string secondKey = "m43";
        var secondPath = Path.Combine(_directory, "second.jpg");
        File.WriteAllBytes(secondPath, new byte[64]);

        await cache.StoreAsync(secondKey, secondPath, 256, _payload);

        Assert.Null(await cache.TryGetAsync(CacheKey, _sourcePath, 256));
        Assert.NotNull(await cache.TryGetAsync(secondKey, secondPath, 256));
    }

    [Fact]
    public async Task 超出容量_受保护条目永久豁免驱逐()
    {
        // 单条 16 + 20 = 36 字节；容量 46：写入第二条触发驱逐到 41 以下。
        var pinnedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { CacheKey };
        var cache = new ThumbnailDiskCache(
            _directory, 46, _ => Task.FromResult<IReadOnlySet<string>>(pinnedKeys));

        await cache.RefreshPinnedKeysAsync();
        await cache.StoreAsync(CacheKey, _sourcePath, 256, _payload);
        await cache.CalibrateLedgerAsync();

        var pinnedEntry = Path.Combine(_directory, GetEntryRelativePathForTest(CacheKey, 256));
        File.SetLastWriteTimeUtc(pinnedEntry, DateTime.UtcNow.AddHours(-2));

        const string otherKey = "m43";
        var otherPath = Path.Combine(_directory, "other.jpg");
        File.WriteAllBytes(otherPath, new byte[64]);

        await cache.StoreAsync(otherKey, otherPath, 256, _payload);

        // 受保护条目比未保护条目更旧，但必须跳过驱逐；容量不足只删除未收藏条目。
        Assert.NotNull(await cache.TryGetAsync(CacheKey, _sourcePath, 256));
        Assert.Null(await cache.TryGetAsync(otherKey, otherPath, 256));
    }

    [Fact]
    public async Task Invalidate_受保护条目_保留缓存条目()
    {
        var pinnedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { CacheKey };
        var cache = new ThumbnailDiskCache(
            _directory, 1024, _ => Task.FromResult<IReadOnlySet<string>>(pinnedKeys));

        await cache.RefreshPinnedKeysAsync();
        await cache.StoreAsync(CacheKey, _sourcePath, 256, _payload);

        cache.Invalidate(CacheKey);

        Assert.NotNull(await cache.TryGetAsync(CacheKey, _sourcePath, 256));
        Assert.NotEmpty(EnumerateEntries());
    }

    [Fact]
    public async Task 容量未超限_不驱逐()
    {
        var cache = CreateCache(capacityBytes: 1024);

        await cache.StoreAsync(CacheKey, _sourcePath, 256, _payload);

        Assert.NotNull(await cache.TryGetAsync(CacheKey, _sourcePath, 256));
    }

    [Fact]
    public async Task 重建实例后_无需初始化直接命中()
    {
        var first = await CreateFilledCacheAsync();

        // 模拟应用重启：新实例指向同一目录，无启动扫描也能按稳定键直接命中。
        var second = CreateCache();

        var bytes = await second.TryGetAsync(CacheKey, _sourcePath, 256);

        Assert.NotNull(bytes);
        Assert.Equal(_payload, bytes);
        GC.KeepAlive(first);
    }

    [Fact]
    public async Task 残留零字节条目_读取时按损坏清理()
    {
        var cache = await CreateFilledCacheAsync();
        var entryFile = EnumerateEntries().Single();
        File.WriteAllText(entryFile, string.Empty);

        Assert.Null(await cache.TryGetAsync(CacheKey, _sourcePath, 256));
        Assert.Empty(EnumerateEntries());
    }

    [Fact]
    public async Task StoreAsync_源文件不存在_不写条目()
    {
        var cache = CreateCache();
        var missingPath = Path.Combine(_directory, "missing.jpg");

        await cache.StoreAsync(CacheKey, missingPath, 256, _payload);

        Assert.Empty(EnumerateEntries());
        Assert.Null(await cache.TryGetAsync(CacheKey, missingPath, 256));
    }

    [Fact]
    public async Task 首次写入未校准_超容量不驱逐_校准后超限才驱逐最旧条目()
    {
        var existing = CreateCache(capacityBytes: 1024);
        await existing.StoreAsync(CacheKey, _sourcePath, 256, _payload);

        var oldEntry = Path.Combine(_directory, GetEntryRelativePathForTest(CacheKey, 256));
        File.SetLastWriteTimeUtc(oldEntry, DateTime.UtcNow.AddMinutes(-10));

        // 新实例模拟重启：账本未校准，写入超容量也只记增量、不驱逐既有条目。
        var cache = CreateCache(capacityBytes: 46);
        const string newKey = "m43";
        var newPath = Path.Combine(_directory, "new.jpg");
        File.WriteAllBytes(newPath, new byte[64]);

        await cache.StoreAsync(newKey, newPath, 256, _payload);

        Assert.True(File.Exists(oldEntry));

        await cache.CalibrateLedgerAsync();

        // 校准扫描到两条共 72 字节 > 46，触发一次驱逐删掉最旧条目，新条目保留。
        Assert.False(File.Exists(oldEntry));
        Assert.NotNull(await cache.TryGetAsync(newKey, newPath, 256));
        GC.KeepAlive(existing);
    }

    [Fact]
    public async Task 收藏键快照未就绪_校准后超限不驱逐_刷新快照后才执行驱逐()
    {
        var pinnedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { CacheKey };
        var gate = new TaskCompletionSource<IReadOnlySet<string>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var cache = new ThumbnailDiskCache(_directory, 46, _ => gate.Task);

        await cache.StoreAsync(CacheKey, _sourcePath, 256, _payload);
        var pinnedEntry = Path.Combine(_directory, GetEntryRelativePathForTest(CacheKey, 256));
        File.SetLastWriteTimeUtc(pinnedEntry, DateTime.UtcNow.AddHours(-2));

        const string otherKey = "m43";
        var otherPath = Path.Combine(_directory, "other.jpg");
        File.WriteAllBytes(otherPath, new byte[64]);
        await cache.StoreAsync(otherKey, otherPath, 256, _payload);

        // 账本已校准且超限，但收藏豁免快照尚未加载：保守跳过驱逐，两条都保留。
        await cache.CalibrateLedgerAsync();
        Assert.True(File.Exists(pinnedEntry));
        Assert.NotNull(await cache.TryGetAsync(otherKey, otherPath, 256));

        gate.SetResult(pinnedKeys);
        await cache.RefreshPinnedKeysAsync();

        // 快照就绪后补做驱逐：受保护条目豁免，未受保护条目删除。
        Assert.NotNull(await cache.TryGetAsync(CacheKey, _sourcePath, 256));
        Assert.Null(await cache.TryGetAsync(otherKey, otherPath, 256));
    }

    [Fact]
    public async Task 收藏键快照未就绪_Invalidate保守保留条目()
    {
        var pinnedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { CacheKey };
        var cache = new ThumbnailDiskCache(
            _directory, 1024, _ => Task.FromResult<IReadOnlySet<string>>(pinnedKeys));

        await cache.StoreAsync(CacheKey, _sourcePath, 256, _payload);

        cache.Invalidate(CacheKey);

        Assert.NotEmpty(EnumerateEntries());
    }

    [Fact]
    public async Task 收藏键刷新挂起_缓存写入不被阻塞_刷新完成后失效判定恢复()
    {
        var gate = new TaskCompletionSource<IReadOnlySet<string>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var cache = new ThumbnailDiskCache(_directory, 1024, _ => gate.Task);

        var refresh = cache.RefreshPinnedKeysAsync();
        Assert.False(refresh.IsCompleted);

        var storeTask = cache.StoreAsync(CacheKey, _sourcePath, 256, _payload);
        var completed = await Task.WhenAny(storeTask, Task.Delay(TimeSpan.FromSeconds(2)));

        Assert.Same(storeTask, completed);
        await storeTask;
        Assert.NotEmpty(EnumerateEntries());

        gate.SetResult(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { CacheKey });
        await refresh;

        cache.Invalidate(CacheKey);
        Assert.NotEmpty(EnumerateEntries());
    }
}
