/**
 * 收藏领域模型与查询条件。
 * 职责：定义独立收藏记录、收藏视图条目与收藏查询条件，收藏身份以内容指纹为键，与媒体索引行解耦。
 * 复用约定：收藏记录保存创建时间与展示快照（文件名、最后路径、类型、大小、宽高、拍摄时间），
 *          供索引行缺失时展示；关联是否缺失以能否匹配到 media_items 行为准，由 FavoriteEntry.IsMissing 表达；
 *          查询条件沿用 MediaQuery 的类型/搜索/排序/分页字段语义，供收藏仓储与图库页共用。
 * 关键约束：ContentHash 是收藏的唯一业务键；同一内容多份拷贝共享一条收藏记录；
 *          快照只在收藏时写入/刷新，不参与关联判断；缺失条目的合成展示项主键为 0，不得用于索引行写操作。
 */

namespace ZhaiPhotos.Core.Models;

/// <summary>独立存储的收藏记录。</summary>
public sealed record Favorite
{
    /// <summary>内容指纹（全文件 SHA-256 小写十六进制），收藏的唯一业务键。</summary>
    public string ContentHash { get; init; } = string.Empty;

    /// <summary>收藏创建时间（UTC）。</summary>
    public DateTimeOffset CreatedUtc { get; init; }

    /// <summary>展示快照：收藏时的文件名。</summary>
    public string FileName { get; init; } = string.Empty;

    /// <summary>展示快照：收藏时的完整路径。</summary>
    public string LastPath { get; init; } = string.Empty;

    /// <summary>展示快照：媒体类型。</summary>
    public MediaKind Kind { get; init; }

    /// <summary>展示快照：文件大小（字节）。</summary>
    public long FileSize { get; init; }

    /// <summary>展示快照：像素宽度。</summary>
    public int? Width { get; init; }

    /// <summary>展示快照：像素高度。</summary>
    public int? Height { get; init; }

    /// <summary>展示快照：拍摄时间（UTC）。</summary>
    public DateTimeOffset? TakenUtc { get; init; }
}

/// <summary>收藏视图条目：可关联到索引行，也可仅为缺失状态下的快照合成项。</summary>
public sealed record FavoriteEntry
{
    /// <summary>用于展示与操作的媒体条目；缺失时由收藏快照合成（Id 为 0）。</summary>
    public MediaItem Item { get; init; } = new();

    /// <summary>本地文件是否缺失：true 表示当前索引中已无同内容指纹的条目。</summary>
    public bool IsMissing { get; init; }
}

/// <summary>收藏视图查询条件。</summary>
public sealed record FavoriteQuery
{
    /// <summary>媒体类型；为 null 时不限。缺失条目按快照类型参与筛选。</summary>
    public MediaKind? Kind { get; init; }

    /// <summary>收藏分组主键；为 null 时不限。</summary>
    public long? FavoriteGroupId { get; init; }

    /// <summary>是否仅取「已收藏且未归入任何分组」的条目。</summary>
    public bool OnlyUngrouped { get; init; }

    /// <summary>文件名搜索关键词；为 null 或空白时不参与筛选。</summary>
    public string? SearchText { get; init; }

    /// <summary>排序依据。</summary>
    public MediaSortKey SortKey { get; init; } = MediaSortKey.ModifiedDate;

    /// <summary>排序方向。</summary>
    public SortDirection SortDirection { get; init; } = SortDirection.Descending;

    /// <summary>随机排序种子；仅 SortKey 为 Random 时参与排序。</summary>
    public int RandomSeed { get; init; }

    /// <summary>跳过的条目数，用于分页。</summary>
    public int Skip { get; init; }

    /// <summary>取回的条目数。</summary>
    public int Take { get; init; } = 200;
}
