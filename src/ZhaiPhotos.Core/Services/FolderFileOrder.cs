/**
 * 文件夹懒索引浏览的清单过滤与排序。
 * 职责：对点击文件夹预览时枚举出的当前目录文件按类型与关键词过滤，并按排序键与方向整理成有序列表。
 * 复用约定：纯内存操作，不触碰文件系统与数据库；输入列表不被修改，返回新列表。
 * 关键约束：随机排序必须用固定种子做确定性洗牌，同一种子与同一清单得到完全一致的顺序，
 *          保证翻页与预索引窗口不会重复或遗漏；排序主键相同时以路径作稳定副键。
 */

using ZhaiPhotos.Core.Models;

namespace ZhaiPhotos.Core.Services;

/// <summary>文件夹浏览清单的过滤与排序。</summary>
public static class FolderFileOrder
{
    /// <summary>按当前类型、搜索词与排序方式过滤排序文件清单。</summary>
    /// <param name="files">当前目录枚举出的全部条目（未入库条目主键为 0）。</param>
    /// <param name="kind">媒体类型筛选；为空时不限。</param>
    /// <param name="searchText">文件名关键词；为空时不限。</param>
    /// <param name="sortKey">排序依据。</param>
    /// <param name="sortDirection">排序方向；随机排序时忽略。</param>
    /// <param name="randomSeed">随机排序种子。</param>
    /// <returns>过滤并排序后的新列表。</returns>
    public static List<MediaItem> Apply(
        IReadOnlyList<MediaItem> files,
        MediaKind? kind,
        string? searchText,
        MediaSortKey sortKey,
        SortDirection sortDirection,
        int randomSeed)
    {
        ArgumentNullException.ThrowIfNull(files);

        IEnumerable<MediaItem> query = files;

        if (kind.HasValue)
        {
            query = query.Where(item => item.Kind == kind.Value);
        }

        if (!string.IsNullOrWhiteSpace(searchText))
        {
            var keyword = searchText.Trim();
            query = query.Where(item => item.FileName.Contains(keyword, StringComparison.OrdinalIgnoreCase));
        }

        var list = query.ToList();

        if (sortKey == MediaSortKey.Random)
        {
            // 先按路径排序建立确定基线，再按固定种子洗牌：同一种子下顺序完全稳定。
            list.Sort((a, b) => string.Compare(a.Path, b.Path, StringComparison.OrdinalIgnoreCase));
            var random = new Random(randomSeed);

            for (var i = list.Count - 1; i > 0; i--)
            {
                var j = random.Next(i + 1);
                (list[i], list[j]) = (list[j], list[i]);
            }

            return list;
        }

        var descending = sortDirection == SortDirection.Descending;
        Comparison<MediaItem> compare = sortKey switch
        {
            MediaSortKey.FileName => (a, b) => string.Compare(a.FileName, b.FileName, StringComparison.OrdinalIgnoreCase),
            MediaSortKey.FileSize => (a, b) => a.FileSize.CompareTo(b.FileSize),
            _ => (a, b) => a.ModifiedUtc.CompareTo(b.ModifiedUtc)
        };

        list.Sort((a, b) =>
        {
            var primary = compare(a, b);

            if (primary != 0)
            {
                return descending ? -primary : primary;
            }

            return string.Compare(a.Path, b.Path, StringComparison.OrdinalIgnoreCase);
        });

        return list;
    }
}
