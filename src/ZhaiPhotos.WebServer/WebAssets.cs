/**
 * 内嵌 Web 前端资源（M7）。
 * 职责：把 Web 目录的构建产物（首页、样式、脚本、图标 sprite）返回给浏览器。
 * 复用约定：默认从程序集嵌入资源读取（LogicalName 为 web/<文件名>），路径即键、不拼路径；
 *          Debug 构建下可经 ZHAIPHOTOS_WEB_DEV_ASSETS 改为直读 Web\dist，改前端后刷新即生效。
 * 关键约束：开发期热读只接受 dist 下的单层文件名与白名单扩展名（html/css/js/svg），
 *          请求路径仍只用于查表，永不参与目录跳转（目录遍历防线与嵌入资源路径一致）；
 *          Release 构建把热读整段裁掉，行为与安全属性完全等同嵌入资源；
 *          页面内不得出现内联脚本或内联样式（CSP 为 script-src/style-src 'self'）。
 */

#if DEBUG
using System.Collections.Frozen;
#endif

using ZhaiPhotos.WebServer.Http;

namespace ZhaiPhotos.WebServer;

/// <summary>内嵌 Web 前端资源。</summary>
public static class WebAssets
{
    /// <summary>资源名的统一前缀；与 csproj 的 EmbeddedResource LogicalName 保持同步。</summary>
    private const string ResourcePrefix = "web/";

    /// <summary>首页在资源表中的键。</summary>
    private const string IndexPath = "/index.html";

    /// <summary>JSON 序列化选项（小驼峰，供前端直接消费）。</summary>
    public static System.Text.Json.JsonSerializerOptions JsonOptions { get; } = new()
    {
        PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase
    };

    /// <summary>主页 HTML。</summary>
    public static HttpResponse Index()
    {
#if DEBUG
        // 开发期优先读磁盘：省掉「改前端 → 重新 dotnet build → 重启」的循环。
        if (TryReadDevelopmentAsset(IndexPath, out var developmentBytes))
        {
            return FromBytes(IndexPath, developmentBytes);
        }
#endif

        if (Assets.Value.TryGetValue(IndexPath, out var bytes))
        {
            return FromBytes(IndexPath, bytes);
        }

        // 资源缺失只会发生在构建产物未生成时，属部署错误而非客户端问题。
        return HttpResponse.Text(500, "Web assets missing.");
    }

    /// <summary>判断路径是否为已内嵌的静态资源（首页除外，首页由路由单独匹配）。</summary>
    /// <param name="path">请求路径（不含查询串）。</param>
    public static bool IsStaticAsset(string path)
    {
        if (path.Equals(IndexPath, StringComparison.Ordinal))
        {
            return false;
        }

#if DEBUG
        var developmentDirectory = DevelopmentAssetDirectory;

        if (developmentDirectory is not null
            && IsSafeDevelopmentAssetName(path)
            && File.Exists(Path.Combine(developmentDirectory, path[1..])))
        {
            return true;
        }
#endif

        return Assets.Value.ContainsKey(path);
    }

    /// <summary>按路径返回静态资源；未登记的路径返回 404。</summary>
    /// <param name="path">请求路径（不含查询串）；必须来自 <see cref="IsStaticAsset"/> 的判定。</param>
    public static HttpResponse Static(string path)
    {
#if DEBUG
        if (TryReadDevelopmentAsset(path, out var developmentBytes))
        {
            return FromBytes(path, developmentBytes);
        }
#endif

        return Assets.Value.TryGetValue(path, out var bytes)
            ? FromBytes(path, bytes)
            : HttpResponse.Text(404, "Not Found");
    }

    /// <summary>按扩展名推断内容类型并组装 200 响应。</summary>
    private static HttpResponse FromBytes(string path, byte[] bytes) => new()
    {
        StatusCode = 200,
        ContentType = MimeTypes.FromExtension(Path.GetExtension(path)),
        Body = bytes
    };

    /// <summary>资源表：资源名去掉前缀后加前导斜杠作为键；首次访问时加载并常驻。</summary>
    private static readonly Lazy<Dictionary<string, byte[]>> Assets =
        new(LoadAssets, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>从程序集读取全部 web/ 前缀资源。</summary>
    private static Dictionary<string, byte[]> LoadAssets()
    {
        var assembly = typeof(WebAssets).Assembly;
        var map = new Dictionary<string, byte[]>(StringComparer.Ordinal);

        foreach (var name in assembly.GetManifestResourceNames())
        {
            if (!name.StartsWith(ResourcePrefix, StringComparison.Ordinal))
            {
                continue;
            }

            using var stream = assembly.GetManifestResourceStream(name);

            if (stream is null)
            {
                continue;
            }

            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            map["/" + name[ResourcePrefix.Length..]] = buffer.ToArray();
        }

        return map;
    }

#if DEBUG
    /// <summary>开发期热读的开关环境变量；值为 1/true 时自动探测，其他非空值视为显式目录。</summary>
    private const string DevelopmentDirectoryVariable = "ZHAIPHOTOS_WEB_DEV_ASSETS";

    /// <summary>自动探测时向上查找的最大层数：产物目录到仓库根通常不超过 6 层。</summary>
    private const int DevelopmentProbeDepth = 8;

    /// <summary>开发期可热读的扩展名白名单；其余扩展名一律回落到嵌入资源。</summary>
    private static readonly FrozenSet<string> DevelopmentAssetExtensions =
        new[] { ".html", ".css", ".js", ".svg", ".webmanifest" }
            .ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>开发期热读目录；null 表示使用嵌入资源（Release 下恒为 null）。</summary>
    private static readonly string? DevelopmentAssetDirectory = ResolveDevelopmentAssetDirectory();

    /// <summary>解析热读目录：空白表示关闭；1/true 自动探测；其他值按绝对目录校验。</summary>
    private static string? ResolveDevelopmentAssetDirectory()
    {
        var configured = Environment.GetEnvironmentVariable(DevelopmentDirectoryVariable);

        if (string.IsNullOrWhiteSpace(configured))
        {
            return null;
        }

        var value = configured.Trim();
        var directory = value is "1" || value.Equals("true", StringComparison.OrdinalIgnoreCase)
            ? ProbeDevelopmentAssetDirectory()
            : value;

        if (directory is null)
        {
            return null;
        }

        try
        {
            var fullPath = Path.GetFullPath(directory);

            if (Directory.Exists(fullPath))
            {
                return fullPath;
            }
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            // 非法路径属于开发期配置错误，回落即可，不得影响页面可用性。
        }

        return null;
    }

    /// <summary>从产物目录逐级向上查找仓库内的 Web\dist（仅开发期使用）。</summary>
    private static string? ProbeDevelopmentAssetDirectory()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);

        for (var depth = 0; depth < DevelopmentProbeDepth && current is not null; depth++)
        {
            var candidate = Path.Combine(current.FullName, "src", "ZhaiPhotos.WebServer", "Web", "dist");

            if (Directory.Exists(candidate))
            {
                return candidate;
            }

            current = current.Parent;
        }

        return null;
    }

    /// <summary>判断路径能否映射到 dist 下的单层文件名：只允许字母数字与 . _ -，且扩展名在白名单内。</summary>
    /// <param name="path">请求路径（含前导斜杠）。</param>
    private static bool IsSafeDevelopmentAssetName(string path)
    {
        if (path.Length < 2 || path[0] != '/')
        {
            return false;
        }

        var name = path[1..];

        foreach (var character in name)
        {
            if (!char.IsAsciiLetterOrDigit(character) && character is not ('.' or '_' or '-'))
            {
                return false;
            }
        }

        return DevelopmentAssetExtensions.Contains(Path.GetExtension(name));
    }

    /// <summary>读取热读目录中的文件；任何失败都回落到嵌入资源。</summary>
    private static bool TryReadDevelopmentAsset(string path, out byte[] bytes)
    {
        bytes = [];

        var directory = DevelopmentAssetDirectory;

        if (directory is null || !IsSafeDevelopmentAssetName(path))
        {
            return false;
        }

        var fullPath = Path.Combine(directory, path[1..]);

        try
        {
            if (!File.Exists(fullPath))
            {
                return false;
            }

            bytes = File.ReadAllBytes(fullPath);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 文件被编辑器占用或权限不足：回落嵌入资源，页面仍可打开。
            return false;
        }
    }
#endif
}
