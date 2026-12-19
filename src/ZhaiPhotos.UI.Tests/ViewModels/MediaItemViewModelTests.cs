/**
 * 条目视图模型（MediaItemViewModel）纯展示逻辑的单元测试。
 * 职责：锁定收藏态回写、宽高比取值优先级（预取 > 索引 > 位图 > 方图兜底）与
 *       钳制、尺寸通知去重、解码尺寸解析（显示区最长边优先），以及
 *       缩略图加载状态机的可离线分支（失败 / 缺失 / 取消 / 同尺寸在途跳过）。
 * 复用约定：loader 恒返 null 或挂起（不创建 BitmapImage，规避 UI 亲和），
 *          以 loader 收到的参数与调用计数作为观察点；
 *          状态机的位图就绪分支（Loaded 升级链路）不在本层覆盖。
 * 关键约束：AspectRatio 的「预取 > 索引」顺序是布局循环（LayoutCycle）事故的防线，
 *          相关取值顺序用例不得删减或反转。
 */

using Microsoft.UI.Xaml.Media.Imaging;
using ZhaiPhotos.Core.Models;
using ZhaiPhotos.Controls;
using ZhaiPhotos.ViewModels;
using Xunit;

namespace ZhaiPhotos.UI.Tests.ViewModels;

/// <summary>MediaItemViewModel 纯展示逻辑测试。</summary>
public sealed class MediaItemViewModelTests
{
    private static MediaItemViewModel CreateItem(MediaItem? item = null) => new(
        item ?? new MediaItem { Id = 1, Path = "D:\\Lib\\a.jpg", FileName = "a.jpg", Kind = MediaKind.Image },
        (_, _, _, _, _, _) => Task.FromResult<BitmapImage?>(null));

    [Fact]
    public void SetFavorite_回写Item与字形()
    {
        var item = CreateItem();

        item.SetFavorite(true);

        Assert.True(item.IsFavorite);
        Assert.True(item.Item.IsFavorite);
        Assert.Equal("\uEB52", item.FavoriteGlyph);

        item.SetFavorite(false);

        Assert.False(item.Item.IsFavorite);
        Assert.Equal("\uEB51", item.FavoriteGlyph);
    }

    [Fact]
    public void AspectRatio_无任何尺寸来源_方图兜底()
    {
        var item = CreateItem();

        Assert.Equal(1.0, item.AspectRatio);
    }

    [Fact]
    public void AspectRatio_预取尺寸_优先于索引尺寸()
    {
        var item = CreateItem(new MediaItem
        {
            Id = 1,
            Path = "D:\\Lib\\a.jpg",
            FileName = "a.jpg",
            Width = 1000,
            Height = 1000
        });

        // 预取尺寸（来自文件头探测）与索引尺寸不一致时必须信预取：它计入 EXIF 方向，更准确。
        item.SetDimensions(1600, 900);

        Assert.Equal(16.0 / 9.0, item.AspectRatio, precision: 4);
    }

    [Fact]
    public void AspectRatio_仅索引尺寸_按索引取值()
    {
        var item = CreateItem(new MediaItem
        {
            Id = 1,
            Path = "D:\\Lib\\a.jpg",
            FileName = "a.jpg",
            Width = 1600,
            Height = 900
        });

        Assert.Equal(16.0 / 9.0, item.AspectRatio, precision: 4);
    }

    [Fact]
    public void AspectRatio_极端比例_钳制到上限()
    {
        var item = CreateItem();

        item.SetDimensions(1000, 100);

        // 10:1 超出上限，钳制到 4.0，防止布局出现极端条目。
        Assert.Equal(4.0, item.AspectRatio, precision: 4);
    }

    [Fact]
    public void SetDimensions_相同值重复写入_不再发尺寸通知()
    {
        var item = CreateItem();
        var notifications = 0;
        item.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MediaItemViewModel.AspectRatio))
            {
                notifications++;
            }
        };

        item.SetDimensions(1600, 900);
        item.SetDimensions(1600, 900);

        // 首次通知必发（哨兵 NaN），重复写同值静默——否则布局面板空转重测。
        Assert.Equal(1, notifications);
    }

    [Fact]
    public void SetDimensions_宽高比变化_广播纪元()
    {
        var item = CreateItem();
        var before = AspectRatioEpoch.Current;
        var broadcasts = 0;
        void OnChanged(object? sender, EventArgs e) => broadcasts++;
        AspectRatioEpoch.Changed += OnChanged;

        try
        {
            item.SetDimensions(1600, 900);

            Assert.Equal(before + 1, AspectRatioEpoch.Current);
            Assert.Equal(1, broadcasts);
        }
        finally
        {
            AspectRatioEpoch.Changed -= OnChanged;
        }
    }

    [Fact]
    public void SetIndexedItem_索引带来尺寸_广播纪元()
    {
        var item = CreateItem();
        var before = AspectRatioEpoch.Current;

        item.SetIndexedItem(new MediaItem
        {
            Id = 1,
            Path = item.Item.Path,
            FileName = item.FileName,
            Kind = MediaKind.Image,
            Width = 1920,
            Height = 1080
        });

        Assert.Equal(before + 1, AspectRatioEpoch.Current);
        Assert.Equal(16.0 / 9.0, item.AspectRatio, precision: 4);
    }

    [Fact]
    public void SetDimensions_同值重复写入_不广播纪元()
    {
        var item = CreateItem();
        item.SetDimensions(1600, 900);
        var afterFirst = AspectRatioEpoch.Current;

        item.SetDimensions(1600, 900);

        Assert.Equal(afterFirst, AspectRatioEpoch.Current);
    }

    [Fact]
    public async Task EnsureThumbnailAsync_解码尺寸取显示区最长边()
    {
        int? requestedSize = null;
        var item = new MediaItemViewModel(
            new MediaItem
            {
                Id = 1,
                Path = "D:\\Lib\\a.jpg",
                FileName = "a.jpg",
                Kind = MediaKind.Image
            },
            (_, _, _, size, _, _) =>
            {
                requestedSize = size;
                return Task.FromResult<BitmapImage?>(null);
            });

        item.SetDimensions(1600, 900);
        item.SetDisplaySize(200, 100);

        await item.EnsureThumbnailAsync(256);

        // 布局已回写显示尺寸时按最长边取解码边长，而非按宽高比估算的名义行高。
        Assert.Equal(200, requestedSize);
    }

    [Fact]
    public async Task EnsureThumbnailAsync_文件不存在_状态置为缺失()
    {
        var item = CreateItem();

        await item.EnsureThumbnailAsync(256);

        // loader 返回 null 后条目会再判一次文件是否存在：测试路径不存在，故为「缺失」——
        // 该状态让条目在格子里显示文件名与完整路径，与「文件在但解不开」区分开。
        Assert.Equal(ThumbnailLoadState.Missing, item.ThumbnailState);
        Assert.True(item.IsMissing);
    }

    [Fact]
    public async Task EnsureThumbnailAsync_文件存在但解码失败_状态置为失败()
    {
        var path = Path.Combine(Path.GetTempPath(), $"zhaiphotos-thumb-{Guid.NewGuid():N}.jpg");
        await File.WriteAllBytesAsync(path, [0x00]);

        try
        {
            var item = new MediaItemViewModel(
                new MediaItem
                {
                    Id = 1,
                    Path = path,
                    FileName = Path.GetFileName(path),
                    Kind = MediaKind.Image
                },
                (_, _, _, _, _, _) => Task.FromResult<BitmapImage?>(null));

            await item.EnsureThumbnailAsync(256);

            // 文件在但解不开（损坏 / 格式不受支持）仍走 Failed：此时路径信息没有诊断价值。
            Assert.Equal(ThumbnailLoadState.Failed, item.ThumbnailState);
            Assert.False(item.IsMissing);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task EnsureThumbnailAsync_取消异常_状态保持加载中而非失败()
    {
        var gate = new TaskCompletionSource<BitmapImage?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var item = new MediaItemViewModel(
            new MediaItem { Id = 1, Path = "D:\\Lib\\a.jpg", FileName = "a.jpg", Kind = MediaKind.Image },
            (_, _, _, _, _, token) =>
            {
                token.Register(() => gate.TrySetCanceled(token));
                return gate.Task;
            });

        var loading = item.EnsureThumbnailAsync(256);

        // 滚动取消（外部取消 loader 的令牌）属于预期行为：EnsureThumbnailAsync 在内部
        // 吞掉 OperationCanceledException（调用方无需处理），且状态不得置为 Failed，
        // 否则一滚动就满屏错误占位；滚回时按需加载会重新请求。
        item.CancelPendingLoad();

        await loading;
        Assert.NotEqual(ThumbnailLoadState.Failed, item.ThumbnailState);
    }

    [Fact]
    public async Task EnsureThumbnailAsync_同尺寸在途_不重复发起()
    {
        var loadCount = 0;
        var gate = new TaskCompletionSource<BitmapImage?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var item = new MediaItemViewModel(
            new MediaItem { Id = 1, Path = "D:\\Lib\\a.jpg", FileName = "a.jpg", Kind = MediaKind.Image },
            (_, _, _, _, _, _) =>
            {
                loadCount++;
                return gate.Task;
            });

        var first = item.EnsureThumbnailAsync(256);
        await item.EnsureThumbnailAsync(256);

        // 同尺寸在途时第二次调用必须直接跳过：否则滚动抖动会打爆解码信号量。
        Assert.Equal(1, loadCount);
        gate.TrySetResult(null);
        await first;
    }

    [Fact]
    public async Task 首屏高优先级加载在途_尺寸回写不取消也不重复发起()
    {
        var loadCount = 0;
        var firstGate = new TaskCompletionSource<BitmapImage?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var item = new MediaItemViewModel(
            new MediaItem { Id = 1, Path = "D:\\Lib\\a.jpg", FileName = "a.jpg", Kind = MediaKind.Image },
            (_, _, _, _, _, _) =>
            {
                loadCount++;
                return firstGate.Task;
            });

        // 首屏高优先级加载发起，尚未完成——它是撤层等待的任务。
        var first = item.EnsureThumbnailAsync(256, highPriority: true);

        // 布局回写更大的真实尺寸，走普通优先级。
        item.SetDimensions(1600, 800);
        item.SetDisplaySize(1600, 800);
        await item.EnsureThumbnailAsync(512);

        // 首屏任务在途期间尺寸升级被推迟：不得发起第二次解码、也不得取消首个任务。
        Assert.Equal(1, loadCount);
        Assert.False(first.IsCompleted);

        // 首屏任务正常完成，撤层得以在首图到位后发生。
        firstGate.TrySetResult(null);
        await first;
    }

    [Fact]
    public async Task 首屏请求_接管布局先行发起的普通请求()
    {
        var loadCount = 0;
        var highPriorityFlags = new List<bool>();
        var gates = new Queue<TaskCompletionSource<BitmapImage?>>();

        var item = new MediaItemViewModel(
            new MediaItem { Id = 1, Path = "D:\\Lib\\a.jpg", FileName = "a.jpg", Kind = MediaKind.Image },
            (_, _, _, _, highPriority, _) =>
            {
                loadCount++;
                highPriorityFlags.Add(highPriority);
                var gate = new TaskCompletionSource<BitmapImage?>(TaskCreationOptions.RunContinuationsAsynchronously);
                gates.Enqueue(gate);
                return gate.Task;
            });

        item.SetDimensions(1600, 800);

        // 布局 realize 先于首屏批发起一次普通优先级请求（同尺寸），占用 _inflightSize。
        var layoutFirst = item.EnsureThumbnailAsync(256);
        Assert.Equal(1, loadCount);

        // 首屏批随后提交同尺寸高优先级请求：必须接管并重发，
        // 否则 WhenAll 等到的是 early-return 的空 Task，撤层时图未到位。
        var firstScreen = item.EnsureThumbnailAsync(256, highPriority: true);

        Assert.Equal(2, loadCount);
        Assert.False(firstScreen.IsCompleted, "首屏任务必须等待真正的解码完成，不能提前收口");
        Assert.False(highPriorityFlags[0]);
        Assert.True(highPriorityFlags[1]);

        // 被接管的普通请求取消后完成；首屏任务仍由自己的门控决定完成时机。
        gates.Dequeue().TrySetResult(null);
        await layoutFirst;
        Assert.False(firstScreen.IsCompleted);

        gates.Dequeue().TrySetResult(null);
        await firstScreen;
    }

}
