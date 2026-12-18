/**
 * 缩略图服务（M2）。
 * 职责：按请求的尺寸产出图片或视频的缩略图，探测媒体的显示尺寸，
 *      并提供内存与磁盘两级缓存降低重复解码开销。
 * 复用约定：图片经 BitmapDecoder + BitmapTransform 重采样（缩小用 Fant、放大用 Cubic），
 *          绕过 Windows 系统缩略图缓存的低质量 JPEG，
 *          也不使用 BitmapImage.DecodePixelWidth（其插值模式不可控，画质偏软）；
 *          视频常规走系统缩略图 API（IThumbnailProvider），因自行解码视频帧成本高且依赖更多编解码器；
 *          长视频改为按固定位置抽帧——片头多为黑场、台标或字幕，作为封面没有辨识度；
 *          系统 handler 缺失的容器（MKV/WebM/AVI 等）在两路都失败时强制抽帧兜底，避免封面缺失。
 *          尺寸探测只读文件头不解码像素，用于在缩略图到位之前确定宽高比，避免布局从方图跳变，
 *          该读取经 MediaDimensionReader 与后台元数据回填共用同一份实现。
 * 关键约束：解码与重采样是 CPU 密集操作，一律经信号量限流后放到线程池执行；
 *          除「创建位图」这一跳外，所有 await 都用 ConfigureAwait(false) 留在线程池，
 *          回 UI 线程一律经注入的 DispatcherQueue 显式切换（BitmapImage 是 DependencyObject，
 *          必须在 UI 线程创建）——故调用方可在任意线程发起调用，不必从 UI 线程进入。
 *          注意不要改成 ConfigureAwait(true)：中途任一 await 脱离同步上下文后，
 *          后续 true 已无法切回 UI 线程（实测在线程池创建 BitmapImage 抛 0x8001010E）。
 *          不限流会让上百个续体同时排队回 UI 线程，表现为缩略图迟迟不出现。
 *          size 表示显示区的逻辑像素最长边，须先按 RasterizationScale 换算为物理像素再量化到档位：
 *          高 DPI 屏若按逻辑尺寸解码，位图会被放大到 1.5 / 2 倍物理尺寸而发虚；
 *          先量化后换算则会让档位误差被 DPI 成倍放大。物理档位已隐含缩放比，
 *          缩放比变化自然落到不同的缓存键，旧档位条目随滑动过期淘汰。
 *          磁盘缓存（ThumbnailDiskCache）：编码字节在内存缓存之外再持久化一份（LRU 2GB），
 *          命中时跳过「读原图 → 解码 → 重采样 → 编码」全链路，二次浏览与重启后
 *          首屏直接从磁盘读成品字节。磁盘缓存键优先使用媒体内容指纹（h{hash}），
 *          使文件移动目录或索引重建后仍命中同一份成品，缺失收藏也可用既有缓存展示。
 *          磁盘层是纯加速层：任何故障静默退化为重新编码；
 *          清理语义分两种——Invalidate 清内存 + 磁盘（内容真失效），Release 只释放内存位图。
 */

using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Win32.SafeHandles;
using ZhaiPhotos.Core.Models;
using ZhaiPhotos.Core.Services;
using ZhaiPhotos.Core.Utilities;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Media.Editing;
using Windows.Storage;
using Windows.Storage.FileProperties;
using Windows.Storage.Streams;

namespace ZhaiPhotos.Services;

/// <summary>缩略图服务。</summary>
public interface IThumbnailService
{
    /// <summary>内存缓存因容量限额淘汰位图时触发（参数为文件路径）；线程池触发，订阅方须自行切线程。</summary>
    /// <remarks>仅容量淘汰（CapacityExited）对外通知：滑动过期与显式移除（Release / Invalidate /
    /// 升级替换）分别属于「VM 引用仍有效」与「调用方自理」两类，若一并通知会误清显示中的条目。</remarks>
    event Action<string>? ThumbnailEvicted;

    /// <summary>
    /// 当前显示缩放比（1.0 表示 96 DPI）。
    /// 由主窗口按 XamlRoot.RasterizationScale 同步，用于把请求尺寸换算为物理像素。
    /// </summary>
    double RasterizationScale { get; set; }

    /// <summary>获取指定文件的缩略图；失败时返回 null，取消时抛出 <see cref="OperationCanceledException"/>。</summary>
    /// <param name="mediaId">媒体数据库主键；未入库条目为 0。</param>
    /// <param name="contentHash">媒体内容指纹；有值时磁盘缓存按键定址，供跨目录与缺失收藏命中同一缓存。</param>
    /// <param name="path">媒体文件完整路径。</param>
    /// <param name="size">显示区最长边（逻辑像素）。</param>
    /// <param name="highPriority">是否首屏高优先级：为 true 时在解码闸门中优先准入，用于首屏出图。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<BitmapImage?> GetThumbnailAsync(
        long mediaId,
        string? contentHash,
        string path,
        int size,
        bool highPriority = false,
        CancellationToken cancellationToken = default);

    /// <summary>供绑定与委托使用的缩略图加载入口，等价于 <see cref="GetThumbnailAsync"/>。</summary>
    /// <param name="mediaId">媒体数据库主键；未入库条目为 0。</param>
    /// <param name="contentHash">媒体内容指纹；可为 null。</param>
    /// <param name="path">媒体文件完整路径。</param>
    /// <param name="size">显示区最长边（逻辑像素）。</param>
    /// <param name="highPriority">是否首屏高优先级。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<BitmapImage?> LoadThumbnailAsyncCore(
        long mediaId,
        string? contentHash,
        string path,
        int size,
        bool highPriority,
        CancellationToken cancellationToken) =>
        GetThumbnailAsync(mediaId, contentHash, path, size, highPriority, cancellationToken);

    /// <summary>读取媒体的显示尺寸（像素）；失败或不支持时返回 null。</summary>
    /// <param name="path">媒体文件完整路径。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<(int Width, int Height)?> GetDimensionsAsync(
        string path,
        CancellationToken cancellationToken = default);

    /// <summary>移除指定文件的缓存条目。</summary>
    /// <param name="mediaId">媒体数据库主键；未入库条目为 0。</param>
    /// <param name="contentHash">媒体内容指纹；可为 null。</param>
    /// <param name="path">媒体文件完整路径。</param>
    void Invalidate(long mediaId, string? contentHash, string path);

    /// <summary>收藏集合已变化：通知磁盘缓存后台刷新收藏键豁免快照（不阻塞调用线程）。</summary>
    void NotifyFavoritesChanged();

    /// <summary>
    /// 仅释放内存位图，保留磁盘条目。用于切换视图 / 列表瘦身等「回收内存」场景：
    /// 源内容并未失效，磁盘成品仍可随时重建位图；若此处连磁盘一并清除，
    /// 每次切换都会把上一个目录的缓存删光，磁盘层形同虚设（实测 5 轮切换即清空全部条目）。
    /// </summary>
    /// <param name="path">媒体文件完整路径。</param>
    void Release(string path);
}

/// <summary>基于系统缩略图 API 与内存缓存的缩略图服务。</summary>
public sealed class ThumbnailService : IThumbnailService, IDisposable
{
    /// <inheritdoc />
    public event Action<string>? ThumbnailEvicted;
    /// <summary>放大倍率上限：原图小于显示区时最多放大到该倍数，超过则保留原图。</summary>
    private const double MaxUpscaleFactor = 2.0;

    /// <summary>
    /// 有损缩略图的编码质量。BMP 虽省编码开销，但 512² 成品约 1 MB/条，2 GB 磁盘缓存只能装两千余条，
    /// 滚动时反复全量重解码；JPEG 同尺寸约 30–80 KB，容量提升一个数量级，少量编码开销远低于省下的磁盘 IO。
    /// PNG 源保留 alpha，仍用无损 PNG 编码，不受此值影响。
    /// </summary>
    private const float ThumbnailJpegQuality = 0.82f;

    /// <summary>
    /// 统一解码档位：小于该值的请求（128 / 256 等视图档位）也按该档位解码、缓存与落盘，
    /// 显示端由 Image 控件缩小呈现（缩小无画质损失）。这样磁盘与内存只维护一档主流尺寸：
    /// 条目数从「档位数 × 文件数」降为「文件数」，切换视图档位时全量命中，无需重复解码。
    /// 代价是低档视图的位图内存与重采样成本升高（512² vs 256² 的 4 倍），
    /// 由内存缓存的字节限额与列表头部瘦身兜底；超过该档位的请求（未来大图预览）仍按各自档位缓存。
    /// </summary>
    private const int UnifiedBucket = 512;

    /// <summary>缩放比容差：目标与源的最长边比值在此范围内视为相等，跳过无意义的重采样。</summary>
    private const double SizeTolerance = 0.01;

    /// <summary>
    /// 并发解码上限。重采样与编码是 CPU 密集操作，并发过高既会与磁盘 IO 争抢，
    /// 也会让上百个续体排队回 UI 线程，表现为缩略图迟迟不出现。
    /// 机械盘上随机读寻道成本高，压低并发避免多请求互相拖慢；SSD 保持 CPU 推导上限。
    /// </summary>
    private static readonly int DecodeConcurrency = ResolveDecodeConcurrency();

    /// <summary>按 CPU 核数与磁盘寻道特性推导解码并发上限（纯函数，供测试锁定映射）。</summary>
    /// <param name="processorCount">逻辑处理器数。</param>
    /// <param name="incursSeekPenalty">缓存/媒体所在卷是否为需寻道的旋转介质。</param>
    /// <returns>解码并发上限。</returns>
    internal static int CalculateDecodeConcurrency(int processorCount, bool incursSeekPenalty)
    {
        var cpuLimit = Math.Clamp(processorCount / 2, 2, 8);
        return incursSeekPenalty ? Math.Min(cpuLimit, 2) : cpuLimit;
    }

    /// <summary>读取缓存目录所在卷的寻道惩罚特性并推导解码并发上限。</summary>
    private static int ResolveDecodeConcurrency()
    {
        if (!OperatingSystem.IsWindows())
        {
            return CalculateDecodeConcurrency(Environment.ProcessorCount, incursSeekPenalty: false);
        }

        var root = Path.GetPathRoot(AppPaths.ThumbnailCacheDirectory);
        var letter = root is { Length: >= 1 } ? root[0] : '\0';

        if (letter == '\0')
        {
            return CalculateDecodeConcurrency(Environment.ProcessorCount, incursSeekPenalty: false);
        }

        var incursSeekPenalty = QueryIncursSeekPenalty($"\\\\.\\{letter}:");
        return CalculateDecodeConcurrency(Environment.ProcessorCount, incursSeekPenalty);
    }

    /// <summary>通过存储属性查询指定卷是否具有寻道惩罚（机械盘为 true）；查询失败视为无寻道惩罚。</summary>
    /// <param name="volumeDevicePath">卷设备路径，形如 <c>\\.\C:</c>。</param>
    private static bool QueryIncursSeekPenalty(string volumeDevicePath)
    {
        using var handle = CreateFileW(
            volumeDevicePath,
            desiredAccess: 0,
            shareMode: FileShare.Read | FileShare.Write,
            securityAttributes: IntPtr.Zero,
            creationDisposition: OpenExisting,
            flagsAndAttributes: 0,
            templateFile: IntPtr.Zero);

        if (handle.IsInvalid)
        {
            return false;
        }

        var query = new StoragePropertyQuery
        {
            PropertyId = StorageDeviceSeekPenaltyProperty,
            QueryType = PropertyStandardQuery
        };

        if (!DeviceIoControl(
                handle,
                IoctlStorageQueryProperty,
                ref query,
                Marshal.SizeOf<StoragePropertyQuery>(),
                out var descriptor,
                Marshal.SizeOf<DeviceSeekPenaltyDescriptor>(),
                out _,
                IntPtr.Zero))
        {
            return false;
        }

        return descriptor.IncursSeekPenalty;
    }

    private const uint IoctlStorageQueryProperty = 0x002D1400;
    private const int StorageDeviceSeekPenaltyProperty = 7;
    private const int PropertyStandardQuery = 0;
    private const uint OpenExisting = 3;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string fileName,
        uint desiredAccess,
        FileShare shareMode,
        IntPtr securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(
        SafeFileHandle device,
        uint ioControlCode,
        ref StoragePropertyQuery inBuffer,
        int inBufferSize,
        out DeviceSeekPenaltyDescriptor outBuffer,
        int outBufferSize,
        out uint bytesReturned,
        IntPtr overlapped);

    [StructLayout(LayoutKind.Sequential)]
    private struct StoragePropertyQuery
    {
        public int PropertyId;
        public int QueryType;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DeviceSeekPenaltyDescriptor
    {
        public uint Version;
        public uint Size;
        [MarshalAs(UnmanagedType.U1)]
        public bool IncursSeekPenalty;
    }

    /// <summary>
    /// 单条编码的超时上限。编码内部的文件 IO（打开/读取）无内建取消，文件被杀软锁定、
    /// 机械盘坏道重试等会让单条任务永久挂起并占死解码信号量槽位——并发数条挂起即令
    /// 整条缩略图管线静默死亡（实测：提交 200 条后零产出、加载状态机永不收口）。
    /// 超时后放弃该条并释放槽位，管线自愈；界面显示占位图，滚回时重新请求。
    /// </summary>
    private static readonly TimeSpan EncodeTimeout = TimeSpan.FromSeconds(20);

    private static readonly TimeSpan SlidingExpiration = TimeSpan.FromMinutes(10);

    /// <summary>长视频封面的抽帧位置：片头多为黑场、台标或字幕，20 秒处才见正片内容。</summary>
    private static readonly TimeSpan LongVideoCoverPosition = TimeSpan.FromSeconds(20);

    /// <summary>启用定点抽帧的时长门槛；更短的视频取系统缩略图（有系统缓存，代价更低）。</summary>
    private static readonly TimeSpan LongVideoCoverThreshold = TimeSpan.FromMinutes(1);

    private readonly IMemoryCache _cache;

    /// <summary>磁盘缓存层；命中时跳过全量解码，编码成功后顺手持久化。可为 null（单测 / 显式关闭）。</summary>
    private readonly IThumbnailDiskCache? _diskCache;

    /// <summary>解码节流阀：限制同时进行的重采样数量；首屏请求优先准入。</summary>
    private readonly PriorityDecodeGate _decodeGate = new(DecodeConcurrency);

    /// <summary>尺寸探测结果；键为文件路径，值随缓存常驻（每条仅两个 int，十万条也才数 MB）。</summary>
    private readonly ConcurrentDictionary<string, (int Width, int Height)> _dimensions =
        new(StringComparer.OrdinalIgnoreCase);

    private double _rasterizationScale = 1.0;

    /// <summary>UI 线程调度队列：BitmapImage 是 XAML DependencyObject，必须在 UI 线程创建，
    /// 非 UI 线程创建后挂到视图树会原生崩溃（crash.log 无托管记录的闪退）。</summary>
    private readonly DispatcherQueue _dispatcherQueue;

    /// <summary>初始化缩略图服务。</summary>
    /// <param name="cache">内存缓存。</param>
    /// <param name="dispatcherQueue">UI 线程调度队列；为空时取当前线程的队列（单例在 UI 线程构造）。</param>
    /// <param name="diskCache">磁盘缓存；为空时退化为纯内存管线。</param>
    public ThumbnailService(IMemoryCache cache, DispatcherQueue? dispatcherQueue = null, IThumbnailDiskCache? diskCache = null)
    {
        ArgumentNullException.ThrowIfNull(cache);
        _cache = cache;
        _diskCache = diskCache;
        _dispatcherQueue = dispatcherQueue ?? DispatcherQueue.GetForCurrentThread();
    }

    /// <inheritdoc />
    public double RasterizationScale
    {
        get => _rasterizationScale;
        set => _rasterizationScale = Math.Clamp(value, 1.0, 4.0);
    }

    /// <inheritdoc />
    public async Task<BitmapImage?> GetThumbnailAsync(
        long mediaId,
        string? contentHash,
        string path,
        int size,
        bool highPriority = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        // 先换算物理像素再量化：顺序颠倒会让档位误差被 DPI 成倍放大。
        // 量化结果再向上归一到统一档位：低档请求复用同一套 512 成品（向下兼容）。
        var requestedBucket = ThumbnailSizes.SnapToBucket(Math.Ceiling(size * _rasterizationScale));
        var bucket = requestedBucket <= UnifiedBucket ? UnifiedBucket : requestedBucket;
        var cacheKey = $"{path}|{bucket}";
        var diskCacheKey = BuildDiskCacheKey(contentHash, mediaId, path);

        if (_cache.TryGetValue(cacheKey, out BitmapImage? cached) && cached is not null)
        {
            return cached;
        }

        try
        {
            // 信号量等待与重采样编码都不依赖 UI 亲和性，续体一律留在线程池：
            // 整页提交时每条会产生多次续体，若全部 ConfigureAwait(true) 回到 UI 线程，
            // 数百次排队会把 UI 线程占满数十秒，表现为加载完成后界面长时间无响应。
            // 仅最后的位图创建需要回到 UI 线程（BitmapImage 是 DependencyObject）。
            await _decodeGate.WaitAsync(highPriority, cancellationToken).ConfigureAwait(false);

            byte[]? encodedBytes;

            try
            {
                // 磁盘命中（含源文件指纹校验）即可跳过全量解码，磁盘读也在闸门内：
                // 它同样是一次文件 IO，且被 EncodeTimeout 的超时保护覆盖。
                encodedBytes = _diskCache is null
                    ? null
                    : await _diskCache.TryGetAsync(diskCacheKey, path, bucket, cancellationToken).ConfigureAwait(false);

                if (encodedBytes is null)
                {
                    // 超时只在等待侧收口（WaitAsync），及时释放信号量槽位让管线自愈。
                    // 内部编码任务无人 await，挂单一续体同时负责「观察异常」与「落盘」：
                    // 等待侧取消/超时后编码可能仍在跑并把字节产出，若只在 await 成功后落盘，
                    // 这批已付 IO 的成果会被丢弃，下一次请求又走完整解码链路。故把落盘绑在
                    // 任务本身的完成续体上，与等待侧的取消决策解耦。
                    using var encodeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    var encodeTask = Task.Run(() => EncodeThumbnailAsync(path, bucket), encodeCts.Token);

                    _ = encodeTask.ContinueWith(
                        completed =>
                        {
                            if (completed.IsFaulted)
                            {
                                // 吞掉观测到的异常，避免 faulted Task 被 GC 时污染日志。
                                _ = completed.Exception;
                                return;
                            }

                            if (completed.IsCanceled || completed.Result is null || _diskCache is null)
                            {
                                return;
                            }

                            // 落盘是顺手行为：失败静默、不等待、不占用主路径。
                            _ = _diskCache.StoreAsync(
                                diskCacheKey, path, bucket, completed.Result, CancellationToken.None);
                        },
                        CancellationToken.None,
                        TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);

                    try
                    {
                        encodedBytes = await encodeTask.WaitAsync(EncodeTimeout, cancellationToken)
                            .ConfigureAwait(false);
                    }
                    finally
                    {
                        // 超时或取消后不再等待残留任务，但发信号让其尽早退出。
                        await encodeCts.CancelAsync().ConfigureAwait(false);
                    }
                }
            }
            finally
            {
                _decodeGate.Release();
            }

            if (encodedBytes is null)
            {
                return null;
            }

            // 解码成功但请求已被取消（快速滚动/切换文件夹）时立即按取消收口：
            // 否则仍会带着过期结果继续推进，多次切换后回调洪峰令 UI 线程假死。
            cancellationToken.ThrowIfCancellationRequested();

            // BitmapImage 是 DependencyObject，只能在 UI 线程创建。中途的 ConfigureAwait(false)
            // 已令 SynchronizationContext.Current 变为 null，ConfigureAwait(true) 无法切回——
            // 实测在线程池上创建位图抛 0x8001010E（RPC_E_WRONG_THREAD），整页缩略图静默全灭。
            // 故经调度队列显式切回：回调内 SynchronizationContext 为 UI 上下文，
            // CreateBitmapAsync 内部的 await 会稳定停留在 UI 线程。
            var bitmapTask = new TaskCompletionSource<BitmapImage>(
                TaskCreationOptions.RunContinuationsAsynchronously);

            if (!_dispatcherQueue.TryEnqueue(() => CreateBitmapOnUiAsync(encodedBytes, bitmapTask)))
            {
                bitmapTask.SetException(new InvalidOperationException("UI 调度队列不可用，无法创建缩略图位图。"));
            }

            var bitmap = await bitmapTask.Task.ConfigureAwait(false);

            // Size 为位图字节估算（BGRA4 通道），与缓存 SizeLimit 的字节语义配套：
            // 超限时 MemoryCache 按 LRU 淘汰，防止位图无限累积推高内存与 GC 压力；
            // 容量淘汰经事件上抛，由图库视图模型置空对应条目并交还调度器按视口恢复。
            var options = new MemoryCacheEntryOptions
            {
                SlidingExpiration = SlidingExpiration,
                Size = (long)bucket * bucket * 4
            };
            options.PostEvictionCallbacks.Add(new PostEvictionCallbackRegistration
            {
                EvictionCallback = OnCacheEntryEvicted
            });
            _cache.Set(cacheKey, bitmap, options);

            return bitmap;
        }
        catch (Exception ex) when (ex is FileNotFoundException or UnauthorizedAccessException
                                      or IOException or ArgumentException
                                      or TimeoutException
                                      or System.Runtime.InteropServices.COMException)
        {
            // 文件被移动、占用、格式不受支持或编码超时时返回空，由界面显示占位图；
            // COMException 覆盖 WinRT 层的线程亲和与 RPC 类失败，必须收口否则会炸断
            // 调用方 WhenAll 的整页提交链。ex 仅用于过滤器判定类型。
            return null;
        }
        finally
        {
            cancellationToken.ThrowIfCancellationRequested();
        }
    }

    /// <inheritdoc />
    public async Task<(int Width, int Height)?> GetDimensionsAsync(
        string path,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        if (_dimensions.TryGetValue(path, out var cached))
        {
            return cached;
        }

        try
        {
            // 读取逻辑与后台元数据回填共用 MediaDimensionReader，两处不会各写一遍而漂移。
            var file = await StorageFile.GetFileFromPathAsync(path);
            var size = await MediaDimensionReader.ReadAsync(file, IsVideoFile(path));

            if (size is not { Width: > 0, Height: > 0 })
            {
                return null;
            }

            _dimensions[path] = (size.Value.Width, size.Value.Height);
            return (size.Value.Width, size.Value.Height);
        }
        catch (Exception ex) when (ex is FileNotFoundException or UnauthorizedAccessException
                                      or IOException or ArgumentException
                                      or System.Runtime.InteropServices.COMException)
        {
            // 文件被移动、占用或格式不受支持时返回空，宽高比回落到后续位图的实际尺寸。
            return null;
        }
        finally
        {
            cancellationToken.ThrowIfCancellationRequested();
        }
    }

    /// <inheritdoc />
    public void Invalidate(long mediaId, string? contentHash, string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        foreach (var bucket in ThumbnailSizes.DecodeBuckets)
        {
            _cache.Remove($"{path}|{bucket}");
        }

        // 磁盘条目同步删除：Invalidate 语义是「源内容已失效」，两层数据必须同时清。
        // 磁盘侧失败静默，残留条目由指纹校验或 LRU 驱逐兜底。
        _diskCache?.Invalidate(BuildDiskCacheKey(contentHash, mediaId, path));
    }

    /// <inheritdoc />
    public void NotifyFavoritesChanged()
    {
        if (_diskCache is null)
        {
            return;
        }

        // 收藏集合变化后异步刷新磁盘缓存的豁免快照；快照到位前的失效与驱逐由缓存保守跳过。
        _ = _diskCache.RefreshPinnedKeysAsync();
    }

    /// <summary>构造磁盘缓存键：有内容指纹按指纹定址（跨目录/缺失收藏稳定），其次主键，未入库条目回落完整路径。</summary>
    /// <remarks>
    /// 指纹定址让文件改名、移动目录与索引重建后仍命中同一份成品；主键定址为无指纹旧条目的兜底。
    /// 三条路径加前缀隔离，避免互相撞键。
    /// </remarks>
    private static string BuildDiskCacheKey(string? contentHash, long mediaId, string path)
    {
        if (!string.IsNullOrWhiteSpace(contentHash))
        {
            return $"h{contentHash.Trim().ToLowerInvariant()}";
        }

        return mediaId > 0 ? $"m{mediaId}" : $"p{path}";
    }

    /// <inheritdoc />
    public void Release(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        // 只清内存位图：条目模板对位图的引用随 ViewModel.Thumbnail 置空断开，
        // 内存缓存条目移除后由字节限额 LRU 接管；磁盘成品保留供滚回 / 切回时秒级重建。
        foreach (var bucket in ThumbnailSizes.DecodeBuckets)
        {
            _cache.Remove($"{path}|{bucket}");
        }
    }

    /// <summary>释放解码节流阀。</summary>
    public void Dispose() => _decodeGate.Dispose();

    /// <summary>内存缓存淘汰回调（线程池触发）：仅容量淘汰上抛事件，其余语义由调用方自理。</summary>
    private void OnCacheEntryEvicted(object key, object? value, EvictionReason reason, object? state)
    {
        if (reason != EvictionReason.Capacity || key is not string cacheKey)
        {
            return;
        }

        // 缓存键为「路径|档位」，路径含 '|' 的合法性由文件系统保证（Windows 文件名禁用该字符）。
        var separator = cacheKey.LastIndexOf('|');

        if (separator > 0)
        {
            ThumbnailEvicted?.Invoke(cacheKey[..separator]);
        }
    }

    /// <summary>在线程池解码并重采样，返回编码后的字节数组；全部失败时返回 null。</summary>
    /// <param name="path">媒体文件完整路径。</param>
    /// <param name="physicalSize">显示区最长边（物理像素，已量化到档位）。</param>
    /// <remarks>
    /// 本方法只做 CPU 密集的解码/重采样/编码，不触碰任何 UI 类型（BitmapImage 是
    /// DependencyObject）；编码字节交给调用方在 UI 线程转成 BitmapImage。
    /// </remarks>
    private static async Task<byte[]?> EncodeThumbnailAsync(string path, int physicalSize)
    {
        var file = await StorageFile.GetFileFromPathAsync(path);

        return IsVideoFile(path)
            ? await EncodeVideoThumbnailAsync(file, physicalSize)
            : await EncodeImageThumbnailAsync(file, physicalSize);
    }

    /// <summary>经调度队列在 UI 线程创建位图并经任务源回传；异常一并收口到任务源。</summary>
    /// <param name="bytes">已编码的图像字节。</param>
    /// <param name="completion">位图任务源；以 RunContinuationsAsynchronously 创建，
    /// 防止 UI 回调内同步内联执行下游续体。</param>
    private static async void CreateBitmapOnUiAsync(byte[] bytes, TaskCompletionSource<BitmapImage> completion)
    {
        try
        {
            completion.SetResult(await CreateBitmapAsync(bytes));
        }
        catch (Exception ex)
        {
            completion.SetException(ex);
        }
    }

    /// <summary>在 UI 线程把编码字节转成 BitmapImage（DependencyObject 须由 UI 线程创建）。</summary>
    /// <param name="bytes">已编码的图像字节。</param>
    private static async Task<BitmapImage> CreateBitmapAsync(byte[] bytes)
    {
        using var stream = new InMemoryRandomAccessStream();

        using (var writer = new DataWriter(stream))
        {
            writer.WriteBytes(bytes);
            await writer.StoreAsync();

            // 必须先脱离流，否则 writer 释放时会连带关闭尚未使用的 stream。
            writer.DetachStream();
        }

        stream.Seek(0);

        // 不设 DecodePixel*：流已是最终尺寸，再降采样等于二次缩放。
        var bitmapImage = new BitmapImage();
        await bitmapImage.SetSourceAsync(stream);
        return bitmapImage;
    }

    /// <summary>图片缩略图：在线程池用 WIC 解码器高质量重采样，再编码为字节数组返回。</summary>
    /// <param name="file">图片文件。</param>
    /// <param name="physicalSize">显示区最长边（物理像素）。</param>
    private static async Task<byte[]?> EncodeImageThumbnailAsync(StorageFile file, int physicalSize)
    {
        using var stream = await file.OpenReadAsync();

        if (stream is null || stream.Size == 0)
        {
            return null;
        }

        var decoder = await BitmapDecoder.CreateAsync(stream);

        // OrientedPixel* 已计入 EXIF 方向，用它算目标尺寸，竖拍的横图才不会被压反。
        var target = ComputeTargetSize(decoder.OrientedPixelWidth, decoder.OrientedPixelHeight, physicalSize);

        // 无需重采样时直接按原图编码，省去重采样与一遍解码开销；保持原图像素即最高质量。
        if (target is null)
        {
            stream.Seek(0);
            return await ReadAllBytesAsync(stream);
        }

        using var softwareBitmap = await decoder.GetSoftwareBitmapAsync(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Premultiplied,
            new BitmapTransform
            {
                ScaledWidth = (uint)target.Value.Width,
                ScaledHeight = (uint)target.Value.Height,

                // 插值模式由缩放方向决定：缩小用 Fant、放大用 Cubic，优于默认的双线性。
                InterpolationMode = target.Value.Mode
            },
            ExifOrientationMode.RespectExifOrientation,
            ColorManagementMode.ColorManageToSRgb);

        // BitmapImage 不能直接承载 SoftwareBitmap，故把降采样结果编码到内存再返回字节数组，
        // 由调用方在 UI 线程转成 BitmapImage。JPEG 源无 alpha，按固定质量编码为 JPEG 以压缩体积；
        // PNG 等带 alpha 的源仍用无损 PNG，避免透明通道被有损编码破坏。
        using var encoded = new InMemoryRandomAccessStream();
        BitmapEncoder encoder;

        if (decoder.DecoderInformation.CodecId == BitmapDecoder.JpegDecoderId)
        {
            var options = new BitmapPropertySet
            {
                { "ImageQuality", new BitmapTypedValue(ThumbnailJpegQuality, PropertyType.Single) }
            };
            encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, encoded, options);
        }
        else
        {
            encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, encoded);
        }

        encoder.SetSoftwareBitmap(softwareBitmap);
        await encoder.FlushAsync();

        encoded.Seek(0);
        return await ReadAllBytesAsync(encoded);
    }

    /// <summary>把随机访问流的全部内容读取为字节数组。</summary>
    /// <param name="stream">可读流。</param>
    private static async Task<byte[]> ReadAllBytesAsync(IRandomAccessStream stream)
    {
        var length = (uint)stream.Size;
        using var reader = new DataReader(stream.GetInputStreamAt(0));

        await reader.LoadAsync(length);

        // ReadBytes 填充调用方提供的缓冲区，不返回数组。
        var bytes = new byte[length];
        reader.ReadBytes(bytes);
        return bytes;
    }

    /// <summary>按最长边约束等比计算目标尺寸与插值模式；无需重采样时返回 null。</summary>
    /// <param name="sourceWidth">定向后原图宽度。</param>
    /// <param name="sourceHeight">定向后原图高度。</param>
    /// <param name="longestSide">目标最长边（物理像素）。</param>
    private static (int Width, int Height, BitmapInterpolationMode Mode)? ComputeTargetSize(
        uint sourceWidth,
        uint sourceHeight,
        int longestSide)
    {
        if (sourceWidth == 0 || sourceHeight == 0)
        {
            return null;
        }

        var scale = (double)longestSide / Math.Max(sourceWidth, sourceHeight);

        if (Math.Abs(scale - 1.0) < SizeTolerance)
        {
            return null;
        }

        // 放大超过上限后插值只能凭空造像素，清晰度不会改善，却让位图内存与解码成本成倍增长，
        // 故保留原图由显示端拉伸。
        if (scale > MaxUpscaleFactor)
        {
            return null;
        }

        // 缩小时 Fant 显著优于默认的双线性（Linear）：后者在 4000px → 384px 这类比例下
        // 会丢细节并产生锯齿；放大时 Fant 偏软，Cubic 的边缘更锐利。
        var mode = scale < 1.0 ? BitmapInterpolationMode.Fant : BitmapInterpolationMode.Cubic;

        return (
            Math.Max(1, (int)Math.Round(sourceWidth * scale)),
            Math.Max(1, (int)Math.Round(sourceHeight * scale)),
            mode);
    }

    /// <summary>视频缩略图：定点抽帧与系统 IThumbnailProvider 互为回退，任一路径成功即返回。</summary>
    /// <param name="file">视频文件。</param>
    /// <param name="physicalSize">显示区最长边（物理像素）。</param>
    /// <remarks>
    /// 系统缩略图依赖容器格式的 handler，MKV / WebM / AVI / TS 等容器未必注册，
    /// 仅靠系统路径会让这部分视频永久无封面；反之定点抽帧也受编解码器限制。
    /// 两条路径按「长视频优先抽帧、短视频优先系统」的次序各试一次，覆盖彼此的盲区。
    /// </remarks>
    private static async Task<byte[]?> EncodeVideoThumbnailAsync(StorageFile file, int physicalSize)
    {
        var frame = await TryEncodeCoverFrameAsync(file, physicalSize, force: false);

        if (frame is not null)
        {
            return frame;
        }

        byte[]? system = null;

        try
        {
            system = await EncodeSystemVideoThumbnailAsync(file, physicalSize);
        }
        catch (Exception)
        {
            // 容器无系统 handler 时 GetThumbnailAsync 可能抛 COMException 而非返回 null，
            // 此处必须吞掉才能继续走强制抽帧兜底。
        }

        if (system is not null && system.Length > 0)
        {
            return system;
        }

        // 系统无 handler 时必须无视时长门槛再抽一次：短视频没有过去那次「优先抽帧」的机会，
        // 若只回退系统就会永久停在失败占位。
        return await TryEncodeCoverFrameAsync(file, physicalSize, force: true);
    }

    /// <summary>按 <see cref="LongVideoCoverPosition"/> 抽帧；未达门槛或抽帧失败返回 null，由调用方回退。</summary>
    /// <param name="file">视频文件。</param>
    /// <param name="physicalSize">显示区最长边（物理像素）。</param>
    /// <param name="force">是否忽略时长门槛：系统缩略图缺 handler 时对短视频强制抽帧兜底。</param>
    private static async Task<byte[]?> TryEncodeCoverFrameAsync(
        StorageFile file, int physicalSize, bool force)
    {
        try
        {
            // 时长与尺寸复用 MediaDimensionReader（与后台回填同一份实现）：常规路径下
            // 短视频完全不付出抽帧成本——系统缩略图有缓存，代价低得多。
            var media = await MediaDimensionReader.ReadAsync(file, true);

            // 尺寸未知时无法按纵横比计算抽帧目标，交给系统缩略图兜底。
            if (media is not { } info)
            {
                return null;
            }

            // DurationMs 为 null（部分容器元数据缺失）不能当作「短于门槛」跳过，
            // 否则这类视频既抽不到帧、系统又无 handler，封面永久缺失。
            if (!force && info.DurationMs is { } durationMs
                && durationMs < LongVideoCoverThreshold.TotalMilliseconds)
            {
                return null;
            }

            var clip = await MediaClip.CreateFromFileAsync(file);
            var composition = new MediaComposition();
            composition.Clips.Add(clip);

            // 抽帧位置不得越过片段末尾：短视频兜底时 20 秒位置必然越界，钳到末尾取最后一帧。
            var position = TimeSpan.FromTicks(Math.Min(LongVideoCoverPosition.Ticks, clip.OriginalDuration.Ticks));
            var (width, height) = ScaleToLongestSide(info.Width, info.Height, physicalSize);

            using var frame = await composition.GetThumbnailAsync(
                position,
                width,
                height,
                VideoFramePrecision.NearestFrame);

            if (frame is null || frame.Size == 0)
            {
                return null;
            }

            return await ReadAllBytesAsync(frame);
        }
        catch (Exception)
        {
            // 抽帧是增强路径：编码不受支持、缺少解码器、文件被占用都退回其他路径，不向上抛。
            return null;
        }
    }

    /// <summary>按最长边等比换算另一边；尺寸不可用时退化为方形请求。</summary>
    /// <param name="width">原宽度。</param>
    /// <param name="height">原高度。</param>
    /// <param name="longestSide">目标最长边（物理像素）。</param>
    private static (int Width, int Height) ScaleToLongestSide(int width, int height, int longestSide)
    {
        if (width <= 0 || height <= 0)
        {
            return (longestSide, longestSide);
        }

        var scale = (double)longestSide / Math.Max(width, height);

        return (
            Math.Max(1, (int)Math.Round(width * scale)),
            Math.Max(1, (int)Math.Round(height * scale)));
    }

    /// <summary>视频缩略图：使用系统 IThumbnailProvider，自行解码视频帧成本高且依赖更多编解码器。</summary>
    /// <param name="file">视频文件。</param>
    /// <param name="physicalSize">显示区最长边（物理像素）。</param>
    private static async Task<byte[]?> EncodeSystemVideoThumbnailAsync(StorageFile file, int physicalSize)
    {
        // 必须用 SingleItem：PicturesView / VideosView 会返回系统居中裁剪过的方形缩略图，
        // 位图宽高比恒为 1，等高布局将退化成等宽格子；SingleItem 保持原图纵横比。
        // ResizeThumbnail 让系统精确缩放到请求尺寸，否则系统返回缓存中最接近的档位，
        // 该档位可能小于请求值，位图被拉伸后就会发虚。
        using var systemThumbnail = await file.GetThumbnailAsync(
            ThumbnailMode.SingleItem,
            (uint)physicalSize,
            ThumbnailOptions.ResizeThumbnail);

        if (systemThumbnail is null || systemThumbnail.Size == 0)
        {
            return null;
        }

        return await ReadAllBytesAsync(systemThumbnail);
    }

    private static bool IsVideoFile(string path) =>
        Core.Services.MediaFileClassifier.Classify(path) == Core.Models.MediaKind.Video;

    /// <summary>优先级感知的异步解码闸门。</summary>
    /// <remarks>
    /// 双队列 + 单一并发计数：高优先级（首屏）等待者总在普通等待者之前准入，
    /// 保证首屏条目不被滚动进视口的请求挤在后面；同队列内 FIFO，避免饿死。
    /// 已持有槽位的请求不抢占——抢占会中断正在进行的编码、浪费已付 IO，
    /// 优先级只作用于排队准入这一刻。取消的等待者原地标记，出队时跳过。
    /// </remarks>
    internal sealed class PriorityDecodeGate : IDisposable
    {
        private readonly int _maxConcurrency;
        private readonly object _sync = new();
        private readonly Queue<Waiter> _high = new();
        private readonly Queue<Waiter> _normal = new();
        private int _activeCount;

        /// <summary>排队中的等待者；Completion 在获得槽位时置结果，取消时置取消。</summary>
        private sealed class Waiter
        {
            public TaskCompletionSource<bool> Completion { get; } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);

            public CancellationTokenRegistration CancellationRegistration { get; set; }

            public bool Canceled { get; set; }
        }

        public PriorityDecodeGate(int maxConcurrency) => _maxConcurrency = maxConcurrency;

        /// <summary>等待一个解码槽位；高优先级请求进入高优先级队列。</summary>
        public Task WaitAsync(bool highPriority, CancellationToken cancellationToken)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return Task.FromCanceled(cancellationToken);
            }

            Waiter waiter;
            lock (_sync)
            {
                // 无排队者且有空槽时直接进入，避免无谓的 TCS 分配。
                if (_activeCount < _maxConcurrency && _high.Count == 0 && _normal.Count == 0)
                {
                    _activeCount++;
                    return Task.CompletedTask;
                }

                waiter = new Waiter();
                (highPriority ? _high : _normal).Enqueue(waiter);
            }

            waiter.CancellationRegistration = cancellationToken.Register(static state =>
            {
                var (gate, item, token) = ((PriorityDecodeGate, Waiter, CancellationToken))state!;
                gate.Cancel(item, token);
            }, (this, waiter, cancellationToken));

            return waiter.Completion.Task;
        }

        /// <summary>释放一个槽位：优先把槽转交给高队列队首，无等待者则归还计数。</summary>
        public void Release()
        {
            Waiter? next = null;
            CancellationTokenRegistration registration = default;

            lock (_sync)
            {
                next = DequeueNext();

                // 槽位直接转交给 next，活跃数不变；没有 next 才归还计数。
                if (next is null)
                {
                    _activeCount--;
                }
                else
                {
                    registration = next.CancellationRegistration;

                    // 与 Cancel 在同一把锁内裁决结果：先入锁者赢，杜绝「取消抢先导致槽位泄漏」。
                    // TCS 用 RunContinuationsAsynchronously，锁内置结果不会内联执行下游续体。
                    next.Completion.TrySetResult(true);
                }
            }

            // registration.Dispose 会等待正在执行的取消回调；回调也要拿 _sync，
            // 故必须在锁外释放，否则自锁。
            if (next is not null)
            {
                registration.Dispose();
            }
        }

        /// <summary>标记等待者为取消；出队时跳过，避免队列扫描移除的开销。</summary>
        private void Cancel(Waiter waiter, CancellationToken cancellationToken)
        {
            lock (_sync)
            {
                waiter.Canceled = true;
                waiter.Completion.TrySetCanceled(cancellationToken);
            }
        }

        /// <summary>按高→普通顺序取出首个未取消的等待者；调用方须持有 _sync。</summary>
        private Waiter? DequeueNext()
        {
            while (_high.Count > 0)
            {
                var waiter = _high.Dequeue();

                if (!waiter.Canceled)
                {
                    return waiter;
                }
            }

            while (_normal.Count > 0)
            {
                var waiter = _normal.Dequeue();

                if (!waiter.Canceled)
                {
                    return waiter;
                }
            }

            return null;
        }

        public void Dispose()
        {
            lock (_sync)
            {
                _high.Clear();
                _normal.Clear();
            }
        }
    }
}
