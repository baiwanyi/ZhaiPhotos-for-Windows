/**
 * 设置值规范化模块。
 * 职责：修正损坏设置文件中的越界枚举、非法数值与路径，保证界面只消费合法配置。
 * 复用约定：由 SettingsService 在读取与保存时统一调用；枚举钳制统一走 CoerceEnum，
 *          档位钳制沿用 ThumbnailSizes / ClipRangePlanner 的预设集合，避免各处各自约定默认值。
 * 关键约束：音乐目录逐项丢弃坏路径而非整体失败——一个失效路径不应让全部偏好降级；
 *          备份同步目录只接受绝对路径（相对路径会落到进程当前目录，属静默误写）；
 *          路径去重必须大小写无关，尾部分隔符一律去掉以与界面展示形态一致。
 */

using ZhaiPhotos.Core.Models;

namespace ZhaiPhotos.Core.Services;

/// <summary>设置值规范化工具。</summary>
public static class SettingsNormalizer
{
    /// <summary>枚举值未定义时回落到指定默认值。</summary>
    public static T CoerceEnum<T>(T value, T fallback) where T : struct, Enum =>
        Enum.IsDefined(value) ? value : fallback;

    /// <summary>修正越界的设置值，避免损坏的设置文件把界面带进非法状态。</summary>
    public static AppSettings Normalize(AppSettings settings)
    {
        var viewMode = CoerceEnum(settings.ViewMode, GalleryViewMode.Justified);

        var thumbnailSize = ThumbnailSizes.Presets.Contains(settings.ThumbnailSize)
            ? settings.ThumbnailSize
            : ThumbnailSizes.Default;

        var interval = Math.Clamp(settings.SlideShowIntervalSeconds, 1, 3600);

        // 片段档位只允许预设值：损坏配置里的 0/负数会产生零长/负长片段，
        // 超大值则让片段远超 120 秒上限。
        var clipPreset = ClipRangePlanner.PresetOptions.Contains(settings.SlideShowClipPresetSeconds)
            ? settings.SlideShowClipPresetSeconds
            : 60;

        var transition = CoerceEnum(settings.SlideShowTransition, SlideShowTransitionMode.Slide);
        var order = CoerceEnum(settings.SlideShowOrder, SlideShowPlayOrder.List);
        var wheelMode = CoerceEnum(settings.ViewerWheelMode, ViewerWheelMode.Zoom);
        var initialZoom = CoerceEnum(settings.ViewerInitialZoom, ViewerInitialZoom.FitToWindow);
        var windowMode = CoerceEnum(settings.ViewerWindowMode, ViewerWindowMode.Fullscreen);
        var syncFrequency = CoerceEnum(settings.BackupSyncFrequency, BackupSyncFrequency.Manual);

        return settings with
        {
            ViewMode = viewMode,
            ThumbnailSize = thumbnailSize,
            SlideShowIntervalSeconds = interval,
            SlideShowClipPresetSeconds = clipPreset,
            SlideShowOrder = order,
            SlideShowTransition = transition,
            ViewerWheelMode = wheelMode,
            ViewerInitialZoom = initialZoom,
            ViewerWindowMode = windowMode,
            MusicLibraryPaths = NormalizeMusicPaths(settings.MusicLibraryPaths),
            BackupSyncFrequency = syncFrequency,
            BackupSyncFolder = NormalizeSyncFolder(settings.BackupSyncFolder)
        };
    }

    /// <summary>规范化备份同步目录：只接受绝对路径，其余一律清空（回落 OneDrive 自动探测）。</summary>
    /// <remarks>相对路径会被解析到进程当前目录（通常是安装目录），属静默误写，故直接丢弃。</remarks>
    private static string? NormalizeSyncFolder(string? folder) =>
        !string.IsNullOrWhiteSpace(folder) && Path.IsPathFullyQualified(folder) ? folder : null;

    /// <summary>规范化音乐库目录：丢弃空白与非法项、转绝对路径、去掉结尾分隔符并按大小写无关去重。</summary>
    /// <remarks>
    /// 个别坏目录只丢弃自身，不整体失败：设置文件里一个失效路径不应让全部偏好降级为默认值。
    /// 结尾分隔符在此去掉而非保留——与 PathGuard.NormalizeDirectory 的「根目录带分隔符」约定不同，
    /// 这些路径只用于展示与递归枚举，保留分隔符会让界面显示与用户选择的形态不一致。
    /// </remarks>
    private static List<string> NormalizeMusicPaths(IReadOnlyList<string>? paths)
    {
        if (paths is null || paths.Count == 0)
        {
            return [];
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var normalized = new List<string>(paths.Count);

        foreach (var path in paths)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                continue;
            }

            string fullPath;

            try
            {
                fullPath = Path.GetFullPath(path);
            }
            catch (Exception ex) when (ex is ArgumentException
                                          or NotSupportedException
                                          or PathTooLongException)
            {
                continue;
            }

            var trimmed = fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            if (seen.Add(trimmed))
            {
                normalized.Add(trimmed);
            }
        }

        return normalized;
    }
}
