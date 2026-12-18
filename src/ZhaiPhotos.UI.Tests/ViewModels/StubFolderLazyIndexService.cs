/**
 * 文件夹懒索引服务的测试桩。
 * 职责：为视图模型测试提供可配置的目录清单与窗口索引入库结果，记录每次索引的路径批次。
 * 复用约定：各视图模型测试共用本桩；索引结果默认按路径回填稳定主键，保持与真实服务相同的形状。
 * 关键约束：返回的条目必须保留原文件的大小与修改时间，否则视图模型不会回填当前显示条目。
 */

using ZhaiPhotos.Core.Models;
using ZhaiPhotos.Core.Services;

namespace ZhaiPhotos.UI.Tests.ViewModels;

/// <summary>文件夹懒索引服务桩。</summary>
internal sealed class StubFolderLazyIndexService : IFolderLazyIndexService
{
    /// <summary>每次列目录返回的文件清单。</summary>
    public List<MediaItem> DirectoryFiles { get; } = [];

    /// <summary>历次窗口索引收到的路径批次。</summary>
    public List<IReadOnlyList<string>> IndexedPathBatches { get; } = [];

    /// <summary>可选的索引入库回调；为空时按路径回填固定主键。</summary>
    public Func<IReadOnlyList<string>, IReadOnlyDictionary<string, MediaItem>>? IndexHandler { get; set; }

    /// <inheritdoc />
    public Task<IReadOnlyList<MediaItem>> ListDirectoryAsync(
        string directoryPath, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<MediaItem>>([.. DirectoryFiles]);

    /// <inheritdoc />
    public Task<IReadOnlyDictionary<string, MediaItem>> IndexPathsAsync(
        IReadOnlyList<string> paths,
        IProgress<IndexingProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        IndexedPathBatches.Add([.. paths]);
        progress?.Report(new IndexingProgress(paths.Count));

        if (IndexHandler is { } handler)
        {
            return Task.FromResult(handler(paths));
        }

        var pathSet = new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase);
        var result = new Dictionary<string, MediaItem>(StringComparer.OrdinalIgnoreCase);

        foreach (var file in DirectoryFiles.Where(file => pathSet.Contains(file.Path)))
        {
            result[file.Path] = file with { Id = 500_000 + result.Count + 1 };
        }

        return Task.FromResult<IReadOnlyDictionary<string, MediaItem>>(result);
    }
}
