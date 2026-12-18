/**
 * 文件夹懒索引清单排序的单元测试。
 * 职责：验证内存清单按类型/搜索词过滤，以及按修改时间、文件名、大小与随机种子的排序契约。
 * 复用约定：纯内存构造 MediaItem，不触碰文件系统与数据库。
 * 关键约束：随机排序用例必须断言同种子结果一致，否则翻页与预索引窗口会重复或遗漏。
 */

using ZhaiPhotos.Core.Models;
using ZhaiPhotos.Core.Services;
using Xunit;

namespace ZhaiPhotos.Core.Tests;

/// <summary>FolderFileOrder 单元测试。</summary>
public sealed class FolderFileOrderTests
{
    [Fact]
    public void Apply_按类型与搜索词过滤_忽略大小写()
    {
        var files = new[]
        {
            CreateFile("D:\\Lib\\cover-1.jpg", MediaKind.Image, 1),
            CreateFile("D:\\Lib\\VIDEO-1.mp4", MediaKind.Video, 2),
            CreateFile("D:\\Lib\\other.jpg", MediaKind.Image, 3)
        };

        var images = FolderFileOrder.Apply(files, MediaKind.Image, null, MediaSortKey.ModifiedDate, SortDirection.Descending, 0);
        Assert.Equal(2, images.Count);
        Assert.All(images, item => Assert.Equal(MediaKind.Image, item.Kind));

        var searched = FolderFileOrder.Apply(files, null, "COVER", MediaSortKey.ModifiedDate, SortDirection.Descending, 0);
        var match = Assert.Single(searched);
        Assert.Equal("cover-1.jpg", match.FileName);
    }

    [Fact]
    public void Apply_按文件名升序与修改时间降序排序()
    {
        var files = new[]
        {
            CreateFile("D:\\Lib\\b.jpg", MediaKind.Image, 1),
            CreateFile("D:\\Lib\\a.jpg", MediaKind.Image, 3),
            CreateFile("D:\\Lib\\c.jpg", MediaKind.Image, 2)
        };

        var byName = FolderFileOrder.Apply(files, null, null, MediaSortKey.FileName, SortDirection.Ascending, 0);
        Assert.Equal(["a.jpg", "b.jpg", "c.jpg"], byName.Select(item => item.FileName));

        var byModifiedDesc = FolderFileOrder.Apply(files, null, null, MediaSortKey.ModifiedDate, SortDirection.Descending, 0);
        Assert.Equal(["a.jpg", "c.jpg", "b.jpg"], byModifiedDesc.Select(item => item.FileName));
    }

    [Fact]
    public void Apply_随机排序_同种子顺序一致且包含全部条目()
    {
        var files = Enumerable.Range(1, 20)
            .Select(i => CreateFile($"D:\\Lib\\f{i:D2}.jpg", MediaKind.Image, i))
            .ToArray();

        var first = FolderFileOrder.Apply(files, null, null, MediaSortKey.Random, SortDirection.Ascending, 12345);
        var second = FolderFileOrder.Apply(files, null, null, MediaSortKey.Random, SortDirection.Descending, 12345);

        Assert.Equal(20, first.Count);
        Assert.Equal(first.Select(item => item.Path), second.Select(item => item.Path));
        Assert.Equal(
            files.Select(item => item.Path).Order(),
            first.Select(item => item.Path).Order());
    }

    private static MediaItem CreateFile(string path, MediaKind kind, int order) => new()
    {
        Path = path,
        FileName = Path.GetFileName(path),
        Directory = Path.GetDirectoryName(path) ?? string.Empty,
        Kind = kind,
        FileSize = 1024 + order,
        ModifiedUtc = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).AddMinutes(order)
    };
}
