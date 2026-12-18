/**
 * 用户设置与媒体查询模型（M2）。
 * 职责：承载界面偏好（主题、视图模式、缩略图尺寸、幻灯片与图片查看器行为）与媒体库查询条件
 *      （类型、搜索、排序、分页）。
 * 复用约定：主题使用本项目的 AppTheme 枚举而非 WinUI 的 ElementTheme，以保持领域层不依赖 UI 框架；
 *          两者在界面层做映射，领域层与持久化层只认 AppTheme。
 * 关键约束：ThumbnailSize 限定为预设档位，任意值会导致缓存键爆炸并失去复用效果；
 *          幻灯片间隔与切换方式只在此处定义数值边界，落盘前的钳制由 JsonSettingsService.Normalize 统一把关，
 *          避免界面层与持久化层各写一套范围判断而互相打架；
 *          MediaQuery 为不可变记录，构造后不得修改，避免查询过程中条件漂移。
 */

namespace ZhaiPhotos.Core.Models;

/// <summary>应用主题。</summary>
public enum AppTheme
{
    /// <summary>跟随系统。</summary>
    System = 0,

    /// <summary>浅色。</summary>
    Light = 1,

    /// <summary>深色。</summary>
    Dark = 2
}

/// <summary>图库视图模式。</summary>
public enum GalleryViewMode
{
    /// <summary>缩略图网格。</summary>
    Grid = 0,

    /// <summary>自适应行式布局（按纵横比排满每行）。保留历史数值 2，旧配置无需迁移。</summary>
    Justified = 2
}

/// <summary>幻灯片切换图片时的视觉过渡方式。</summary>
public enum SlideShowTransitionMode
{
    /// <summary>水平滑动：旧图向左退出，新图自右进入。</summary>
    Slide = 0,

    /// <summary>交叉淡入淡出：旧图托底不淡出，新图在其上淡入（避免中途透出背景导致画面发暗）。</summary>
    Fade = 1,

    /// <summary>
    /// 溶解：在交叉淡入淡出基础上叠加轻微缩放推进（新图 1.04 → 1.00 回落、旧图 1.00 → 0.98 后退），
    /// 接近 Windows 照片应用的幻灯片观感。
    /// </summary>
    Dissolve = 2
}

/// <summary>幻灯片播放时选取下一张的顺序。</summary>
public enum SlideShowPlayOrder
{
    /// <summary>按播放列表顺序依次前进，播到最后一张即停止。</summary>
    List = 0,

    /// <summary>随机顺序：一轮内每张只播一次，全部播完后重新洗牌继续（循环播放）。</summary>
    Random = 1,

    /// <summary>循环：按播放列表顺序依次前进，播到最后一张回到第一张继续（无限循环）。</summary>
    Loop = 2
}

/// <summary>幻灯片放映的背景音乐模式。</summary>
public enum BackgroundMusicMode
{
    /// <summary>静音：全程无声，不播放背景音乐。</summary>
    Muted = 0,

    /// <summary>混合：有音轨的视频播放自己的音频，无音轨视频与图片配背景音乐。</summary>
    Mixed = 1,

    /// <summary>音乐库：一律播放背景音乐（视频静音）。</summary>
    MusicLibrary = 2
}

/// <summary>图片查看器中鼠标滚轮的行为。</summary>
public enum ViewerWheelMode
{
    /// <summary>滚轮缩放图片（Ctrl + 滚轮同样缩放）。</summary>
    Zoom = 0,

    /// <summary>滚轮切换上一张 / 下一张；Ctrl + 滚轮仍为缩放。</summary>
    Navigate = 1
}

/// <summary>图片打开时的初始缩放方式。</summary>
public enum ViewerInitialZoom
{
    /// <summary>缩放以适应窗口。</summary>
    FitToWindow = 0,

    /// <summary>按 100% 实际像素显示。</summary>
    ActualSize = 1
}

/// <summary>图片查看器的窗口形态。</summary>
public enum ViewerWindowMode
{
    /// <summary>全屏：无边框铺满所在显示器，背景透出桌面。</summary>
    Fullscreen = 0,

    /// <summary>窗口：无边框正常窗口，可拖动与调整大小。</summary>
    Window = 1
}

/// <summary>排序依据。</summary>
public enum MediaSortKey
{
    /// <summary>随机顺序；无升降序语义，方向被忽略。</summary>
    Random = 0,

    /// <summary>修改日期。</summary>
    ModifiedDate = 1,

    /// <summary>文件大小。</summary>
    FileSize = 2,

    /// <summary>文件名。</summary>
    FileName = 3
}

/// <summary>排序方向。</summary>
public enum SortDirection
{
    /// <summary>升序。</summary>
    Ascending = 0,

    /// <summary>降序。</summary>
    Descending = 1
}

/// <summary>用户设置。</summary>
public sealed record AppSettings
{
    /// <summary>界面主题。</summary>
    public AppTheme Theme { get; init; } = AppTheme.System;

    /// <summary>图库视图模式。</summary>
    public GalleryViewMode ViewMode { get; init; } = GalleryViewMode.Justified;

    /// <summary>缩略图边长（像素），须取 ThumbnailSizes 中的预设档位。</summary>
    public int ThumbnailSize { get; init; } = ThumbnailSizes.Default;

    /// <summary>幻灯片播放间隔（秒），有效范围 1–3600，越界值在持久化时被钳制。</summary>
    public int SlideShowIntervalSeconds { get; init; } = 5;

    /// <summary>图片查看器中鼠标滚轮的行为。</summary>
    public ViewerWheelMode ViewerWheelMode { get; init; } = ViewerWheelMode.Zoom;

    /// <summary>图片打开时的初始缩放方式。</summary>
    public ViewerInitialZoom ViewerInitialZoom { get; init; } = ViewerInitialZoom.FitToWindow;

    /// <summary>图片查看器的窗口形态；下次打开图片时生效。</summary>
    public ViewerWindowMode ViewerWindowMode { get; init; } = ViewerWindowMode.Fullscreen;

    /// <summary>幻灯片播放时选取下一张的顺序。</summary>
    public SlideShowPlayOrder SlideShowOrder { get; init; } = SlideShowPlayOrder.List;

    /// <summary>幻灯片切换图片时的过渡方式；默认取溶解，与 Windows 照片应用的幻灯片观感一致。</summary>
    public SlideShowTransitionMode SlideShowTransition { get; init; } = SlideShowTransitionMode.Dissolve;

    /// <summary>
    /// 是否播放完整视频。开启：视频播放完整内容后切换；
    /// 关闭：按「片段区间」设置截取片段播放。放映列表恒包含视频条目。
    /// </summary>
    public bool SlideShowFullVideoPlayback { get; init; } = true;

    /// <summary>
    /// 截取片段的时长上限（秒），合法值为 10/30/60/90/120，非法值回落默认 60。
    /// 片段下限为小于该值的选项中随机一个（无更小选项时下限等于该值）。
    /// </summary>
    public int SlideShowClipPresetSeconds { get; init; } = 60;

    /// <summary>
    /// 静音播放开关：是否启用背景音乐体系。
    /// 关闭时放映完全无声（含视频原声）；开启后按 SlideShowBackgroundMusic 模式处理音频。
    /// </summary>
    public bool SlideShowSilentPlayback { get; init; }

    /// <summary>幻灯片放映的背景音乐模式；仅在静音播放开启时生效。</summary>
    public BackgroundMusicMode SlideShowBackgroundMusic { get; init; } = BackgroundMusicMode.Muted;

    /// <summary>背景音乐音量（0–1）；设置界面以百分比呈现，越界值在持久化时被钳制。</summary>
    public double SlideShowBackgroundMusicVolume { get; init; } = 0.8;

    /// <summary>
    /// 是否启用幻灯片画面动画（Ken Burns）：开启后每张照片随机应用一种缓慢的
    /// 放大 / 缩小 / 左移 / 右移效果，仅对图片生效；关闭则图片静止显示。
    /// 动画时长与放映间隔解耦（固定较慢的匀速），间隔长短不改变观感。
    /// </summary>
    public bool SlideShowAnimationEnabled { get; init; } = true;

    /// <summary>
    /// 是否以当前照片的虚化放大图作为放映背景；关闭时为纯黑背景。
    /// 虚化源复用缩略图管线的最小解码档位（放大铺满即成虚化），仅对图片条目生效，
    /// 视频条目一律退化为纯黑——视频无静态帧可虚化，且播放器自身铺满视口。
    /// </summary>
    public bool SlideShowBlurBackdrop { get; init; } = true;

    /// <summary>是否启用局域网 Web 访问。</summary>
    public bool IsWebSharingEnabled { get; init; }

    /// <summary>Web 服务监听端口。</summary>
    public int WebSharingPort { get; init; } = 8756;

    /// <summary>
    /// Web 服务绑定的本机 IPv4 地址；空串表示监听全部网卡（默认，兼容既有行为）。
    /// 关键约束：仅在用户显式选择某张网卡时才收敛暴露面，取值必须来自网卡枚举而非手工输入。
    /// </summary>
    public string WebSharingBindAddress { get; init; } = string.Empty;

    /// <summary>
    /// Web 访问密码的 PBKDF2 哈希（AuthService.HashPassword 的输出格式）。
    /// 关键约束：只存哈希不存明文；为空表示无需密码即可访问（仅限可信局域网）。
    /// </summary>
    public string? WebPasswordHash { get; init; }

    /// <summary>
    /// Web 访问密码的明文（6 位数字，由程序随机生成，仅供界面回显）。
    /// 关键约束：与 WebPasswordHash 成对维护——哈希用于登录校验、明文只用于展示，
    ///           两者由 SettingsViewModel 同时写入或清除，禁止只改其一；
    ///           落盘时与哈希同样经 IHashProtector（DPAPI）保护，见 SettingsService。
    /// </summary>
    public string? WebPasswordPlain { get; init; }

    /// <summary>
    /// 音乐库目录列表；短片页在视频无音轨时从这里随机抽曲作为背景音乐。
    /// 关键约束：音乐库与图库扫描源相互独立——曲目落在独立的 music_tracks 表，
    ///           不进 media_items、不参与图库索引与元数据回填，
    ///           否则图库在不过滤类型时会把音频连同图片视频一起查出；
    ///           路径落盘前由 JsonSettingsService 统一规范化去重，界面层不得各自处理。
    /// </summary>
    public IReadOnlyList<string> MusicLibraryPaths { get; init; } = [];

    /// <summary>是否把用户数据备份同步到 OneDrive 目录。</summary>
    /// <remarks>同步内容即「数据与备份」导出的 JSON 数据包，不含媒体文件与任何凭据。</remarks>
    public bool BackupSyncEnabled { get; init; }

    /// <summary>备份同步周期；手动表示只在设置页点击「立即同步」时执行。</summary>
    public BackupSyncFrequency BackupSyncFrequency { get; init; } = BackupSyncFrequency.Manual;

    /// <summary>
    /// 同步目标目录；为空表示使用自动探测到的 OneDrive 目录下的 ZhaiPhotos 子目录。
    /// 关键约束：必须是绝对路径（相对路径会落到进程当前目录，属误写），
    ///           规范化时会把非法取值清空而不是接受。
    /// </summary>
    public string? BackupSyncFolder { get; init; }

    /// <summary>上次同步成功时间（UTC）；用于启动时判断是否已超过周期。</summary>
    public DateTimeOffset? BackupSyncLastUtc { get; init; }
}

/// <summary>备份同步周期。</summary>
public enum BackupSyncFrequency
{
    /// <summary>手动：仅点击「立即同步」时执行。</summary>
    Manual = 0,

    /// <summary>每天。</summary>
    Daily = 1,

    /// <summary>每周。</summary>
    Weekly = 2,

    /// <summary>每月（按 30 天计）。</summary>
    Monthly = 3
}

/// <summary>缩略图尺寸预设档位。</summary>
public static class ThumbnailSizes
{
    /// <summary>可选档位（等高视图即图片固定高度，网格视图为格子边长），从小到大，与视图菜单「小 / 中等 / 大」一一对应。</summary>
    public static IReadOnlyList<int> Presets { get; } = [128, 256, 512];

    /// <summary>默认档位。取 256 以在高 DPI 屏与常规显示下均保持清晰，且不显著增加内存占用。</summary>
    public const int Default = 256;

    /// <summary>
    /// 解码档位（物理像素，按位图最长边量化）。
    /// 请求尺寸一律向上取到本序列中最近的档位：档位过密会让内存缓存条目膨胀，
    /// 过疏则档位远超显示尺寸，位图被显示端缩小后发虚——WinUI 3 的 Image 没有 mipmap，
    /// 缩小只能靠双线性采样，缩放比越大细节损失越明显。
    /// 相邻档位比值控制在 1.33 以内，最坏情况位图比显示区大 33%，缩小 33% 肉眼无损。
    /// </summary>
    public static IReadOnlyList<int> DecodeBuckets { get; } =
        [128, 160, 192, 224, 256, 320, 384, 448, 512, 640, 768, 896, 1024, 1280, 1536, 2048, 2560];

    /// <summary>把目标边长向上量化到解码档位；非法值与超出最大档位的取值分别回落到默认档位与最大档位。</summary>
    /// <param name="size">目标边长（逻辑像素）。</param>
    /// <returns>量化后的边长。</returns>
    public static int SnapToBucket(double size)
    {
        if (double.IsNaN(size) || size <= 0)
        {
            return Default;
        }

        foreach (var bucket in DecodeBuckets)
        {
            if (bucket >= size)
            {
                return bucket;
            }
        }

        return DecodeBuckets[^1];
    }
}

/// <summary>媒体查询条件。</summary>
public sealed record MediaQuery
{
    /// <summary>媒体类型；为 null 时不限。</summary>
    public MediaKind? Kind { get; init; }

    /// <summary>分类主键；为 null 时不限。</summary>
    public long? CategoryId { get; init; }

    /// <summary>是否仅收藏条目；为 null 时不限。</summary>
    public bool? IsFavorite { get; init; }

    /// <summary>收藏分组主键；为 null 时不限。有值时隐含「仅收藏条目」，与 IsFavorite 是叠加关系而非替代。</summary>
    public long? FavoriteGroupId { get; init; }

    /// <summary>是否仅取「已收藏且未归入任何分组」的条目；为 true 时隐含「仅收藏条目」。
    /// 「未分组」是查询语义而非分组记录，禁止为其建立实体行。</summary>
    public bool OnlyUngrouped { get; init; }

    /// <summary>文件名搜索关键词；为 null 或空白时不参与筛选。</summary>
    public string? SearchText { get; init; }

    /// <summary>目录完整路径；为 null 或空白时不参与筛选，命中时含该目录自身与其全部子目录。</summary>
    public string? DirectoryPath { get; init; }

    /// <summary>排序依据。</summary>
    public MediaSortKey SortKey { get; init; } = MediaSortKey.ModifiedDate;

    /// <summary>排序方向；SortKey 为 Random 时不参与排序。</summary>
    public SortDirection SortDirection { get; init; } = SortDirection.Descending;

    /// <summary>
    /// 随机排序种子，仅 SortKey 为 Random 时生效。
    /// 关键约束：随机顺序必须由固定种子生成而非 SQL 的 RANDOM()，否则增量分页会重复或漏掉条目；
    /// 同一种子下顺序稳定，重新选择「随机」才换种子。
    /// </summary>
    public int RandomSeed { get; init; }

    /// <summary>跳过的条目数，用于分页。</summary>
    public int Skip { get; init; }

    /// <summary>取回的条目数。</summary>
    public int Take { get; init; } = 200;

    /// <summary>随机排序的游标（random_rank 起点，含端点）。仅 SortKey 为 Random 且有值时生效：
    /// 查询走「rank &gt;= 游标」的索引范围扫描，替代 OFFSET 深翻；为 null 时保持
    /// 既有 OFFSET 行为（兼容旧调用方与测试）。</summary>
    public long? RandomCursor { get; init; }

    /// <summary>随机排序的游标上界（不含端点）。与 RandomCursor 配合限定 rank 区间，
    /// 供环形随机浏览回绕后只取「起点之前」的那一段，避免重复加载已覆盖的条目。</summary>
    public long? RandomCursorEnd { get; init; }

    /// <summary>
    /// 键集分页游标：上一页末条目的排序值与主键。仅 SortKey 非 Random 且有值时生效，
    /// 此时 Skip 被忽略、查询走「排序值 + id」双键比较，代价与页深无关；
    /// 为 null 时保持既有 OFFSET 行为（兼容旧调用方与测试）。
    /// </summary>
    public KeysetCursor? Keyset { get; init; }
}

/// <summary>键集分页游标。</summary>
/// <param name="LastId">上一页末条目主键；作 tie-breaker 保证排序全序稳定。</param>
/// <param name="LastText">文本排序列（file_name）的值；其余列为 null。</param>
/// <param name="LastNumber">数值排序列（file_size）的值；其余列为 null。</param>
/// <param name="LastUtc">时间排序列（modified_utc）的值；其余列为 null。</param>
/// <remarks>
/// 每种排序键只填对应字段：字段与列的类型一一对应，仓储层据此绑定参数，
/// 避免「一个 object 装多型值」带来的装箱与隐式转换风险。
/// </remarks>
public sealed record KeysetCursor(
    long LastId,
    string? LastText = null,
    long? LastNumber = null,
    DateTimeOffset? LastUtc = null);
