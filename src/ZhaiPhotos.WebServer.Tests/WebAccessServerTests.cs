/**
 * WebAccessServer 端到端集成测试（M7）。
 * 职责：在固定端口上真实启动服务器，用原始套接字验证健康检查、鉴权拦截与 404 路由。
 * 复用约定：使用内存桩仓储（StubMediaRepository / StubFolderRepository），不依赖真实索引库；
 *          每个用例独占一个端口（18810 起顺延）与实例，测完即释放。
 * 关键约束：必须保留「未授权访问受保护资源返回 401」用例——这是局域网暴露面的第一道闸门；
 *          媒体响应必须按字节断言（区间不得越界、整文件不得整读进内存后再输出），
 *          并发用例必须验证慢速连接被超时回收，二者共同构成资源耗尽防护的回归网。
 */

using System.Globalization;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using SixLabors.ImageSharp;
using ZhaiPhotos.Core.Abstractions;
using ZhaiPhotos.Core.Models;
using ZhaiPhotos.WebServer;
using ZhaiPhotos.WebServer.Security;
using Xunit;

namespace ZhaiPhotos.WebServer.Tests;

/// <summary>WebAccessServer 端到端测试。</summary>
public sealed class WebAccessServerTests
{
    /// <summary>绑定 127.0.0.1:18830 时的唯一可访问地址（CA1861：数组参数须为静态字段）。</summary>
    private static readonly string[] LoopbackOnlyUrl = ["http://127.0.0.1:18830/"];

    [Fact]
    public async Task StartAsync_健康检查_无需鉴权即可访问()
    {
        await using var server = CreateServer(passwordHash: null, port: 18810);
        await server.StartAsync();

        var (status, _) = await RawRequestAsync(server.Port, "GET /api/health HTTP/1.1");

        Assert.Equal(200, status);
    }

    [Fact]
    public async Task StartAsync_主页_返回HTML()
    {
        await using var server = CreateServer(null, 18811);
        await server.StartAsync();

        var (status, body) = await RawRequestAsync(server.Port, "GET / HTTP/1.1");

        Assert.Equal(200, status);

        // 不绑定品牌文案（标题会随产品更名变化），只断言拿到的是页面骨架。
        Assert.Contains("<!DOCTYPE html>", body, StringComparison.Ordinal);
        Assert.Contains("id=\"grid\"", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StartAsync_静态资源_返回嵌入产物且类型正确()
    {
        // 样式、脚本与图标均由 Web\dist 构建后嵌入程序集：任一项缺失意味着产物未生成，
        // 页面会在浏览器里丢掉样式与图标，故逐项断言状态码、正文与 Content-Type。
        await using var server = CreateServer(null, 18833);
        await server.StartAsync();

        var (cssStatus, cssBody, cssHeaders) = await RawRequestBytesWithHeadersAsync(
            server.Port,
            Encoding.UTF8.GetBytes("GET /app.css HTTP/1.1\r\n\r\n"));

        Assert.Equal(200, cssStatus);
        Assert.NotEmpty(cssBody);
        Assert.Contains(
            cssHeaders,
            h => h.StartsWith("Content-Type: text/css", StringComparison.OrdinalIgnoreCase));

        var (iconStatus, iconBody, iconHeaders) = await RawRequestBytesWithHeadersAsync(
            server.Port,
            Encoding.UTF8.GetBytes("GET /icons.svg HTTP/1.1\r\n\r\n"));

        Assert.Equal(200, iconStatus);
        Assert.NotEmpty(iconBody);
        Assert.Contains(
            iconHeaders,
            h => h.StartsWith("Content-Type: image/svg+xml", StringComparison.OrdinalIgnoreCase));

        // 顶栏品牌图标与 sprite 是两个独立产物，各自都要能取到。
        var (brandStatus, brandBody, brandHeaders) = await RawRequestBytesWithHeadersAsync(
            server.Port,
            Encoding.UTF8.GetBytes("GET /icon.svg HTTP/1.1\r\n\r\n"));

        Assert.Equal(200, brandStatus);
        Assert.NotEmpty(brandBody);
        Assert.Contains(
            brandHeaders,
            h => h.StartsWith("Content-Type: image/svg+xml", StringComparison.OrdinalIgnoreCase));

        // manifest 的类型不能回落到 octet-stream：类型不对时浏览器整份忽略，独立窗口不生效。
        var (manifestStatus, manifestBody, manifestHeaders) = await RawRequestBytesWithHeadersAsync(
            server.Port,
            Encoding.UTF8.GetBytes("GET /manifest.webmanifest HTTP/1.1\r\n\r\n"));

        Assert.Equal(200, manifestStatus);
        Assert.NotEmpty(manifestBody);
        Assert.Contains(
            manifestHeaders,
            h => h.StartsWith("Content-Type: application/manifest+json", StringComparison.OrdinalIgnoreCase));

        // 未登记的文件名不得被当作静态资源读取：静态资源只按资源表查，不拼接请求路径。
        var (unknownStatus, _) = await RawRequestAsync(server.Port, "GET /app.css.bak HTTP/1.1");

        Assert.Equal(404, unknownStatus);
    }

    [Fact]
    public async Task StartAsync_随机排序_按rank游标翻页且不重复()
    {
        // 随机序只能靠 random_rank 游标推进：rank 不连续，用 offset 会与游标语义打架。
        // 服务端必须回传 nextCursor（末条 rank + 1），第二页据此继续且不得与首页重叠。
        static MediaItem Media(long id, string name, long rank) => new()
        {
            Id = id,
            Path = "/lib/" + name,
            FileName = name,
            Directory = "/lib",
            Kind = MediaKind.Image,
            FileSize = 1,
            IsFavorite = true,
            RandomRank = rank
        };

        MediaItem[] items = [Media(1, "a.jpg", 300), Media(2, "b.jpg", 100), Media(3, "c.jpg", 200)];

        await using var server = new WebAccessServer(
            new StubMediaRepository(items),
            new StubFolderRepository("/lib"),
            new StubFavoriteGroupRepository([]),
            storedPasswordHash: null,
            port: 18835);

        await server.StartAsync();

        var (firstStatus, firstBody) = await RawRequestAsync(
            server.Port,
            "GET /api/items?sort=random&limit=2&kind=image HTTP/1.1");

        Assert.Equal(200, firstStatus);

        // 首页按 rank 升序取 b(100)、c(200)，游标推进到 201。
        Assert.Contains("b.jpg", firstBody, StringComparison.Ordinal);
        Assert.Contains("\"nextCursor\":201", firstBody, StringComparison.Ordinal);

        var (secondStatus, secondBody) = await RawRequestAsync(
            server.Port,
            "GET /api/items?sort=random&limit=2&kind=image&cursor=201 HTTP/1.1");

        Assert.Equal(200, secondStatus);
        Assert.Contains("a.jpg", secondBody, StringComparison.Ordinal);
        Assert.DoesNotContain("b.jpg", secondBody, StringComparison.Ordinal);
        Assert.DoesNotContain("c.jpg", secondBody, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StartAsync_正序分页_逐页offset可完整加载且不重复不遗漏()
    {
        static MediaItem Media(long id) => new()
        {
            Id = id,
            Path = "/lib/" + id + ".jpg",
            FileName = id + ".jpg",
            Directory = "/lib",
            Kind = MediaKind.Image,
            FileSize = 1,
            IsFavorite = true
        };

        // 50 条 => 20 + 20 + 10：第三页不满一页，hasMore 必须为 false。
        var items = Enumerable.Range(1, 50).Select(id => Media(id)).ToArray();

        await using var server = new WebAccessServer(
            new StubMediaRepository(items),
            new StubFolderRepository("/lib"),
            new StubFavoriteGroupRepository([]),
            storedPasswordHash: null,
            port: 18843);

        await server.StartAsync();

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var (firstStatus, firstBody) = await RawRequestAsync(
            server.Port, "GET /api/items?limit=20&kind=image&offset=0 HTTP/1.1");

        Assert.Equal(200, firstStatus);
        Assert.Contains("\"hasMore\":true", firstBody, StringComparison.Ordinal);
        CollectFileNames(firstBody, seen);
        Assert.Equal(20, seen.Count);

        var (secondStatus, secondBody) = await RawRequestAsync(
            server.Port, "GET /api/items?limit=20&kind=image&offset=20 HTTP/1.1");

        Assert.Equal(200, secondStatus);
        Assert.Contains("\"hasMore\":true", secondBody, StringComparison.Ordinal);
        CollectFileNames(secondBody, seen);
        Assert.Equal(40, seen.Count);

        var (thirdStatus, thirdBody) = await RawRequestAsync(
            server.Port, "GET /api/items?limit=20&kind=image&offset=40 HTTP/1.1");

        Assert.Equal(200, thirdStatus);
        Assert.Contains("\"hasMore\":false", thirdBody, StringComparison.Ordinal);
        CollectFileNames(thirdBody, seen);

        // 三页并集恰好是全部 50 条；无重复、无遗漏。
        Assert.Equal(50, seen.Count);
        Assert.All(items, item => Assert.Contains(item.FileName, seen));
    }

    /// <summary>从 items 响应里取出全部 fileName；重复条目由调用方的 HashSet 暴露。</summary>
    private static void CollectFileNames(string body, HashSet<string> seen)
    {
        using var document = JsonDocument.Parse(body);

        foreach (var item in document.RootElement.GetProperty("items").EnumerateArray())
        {
            var fileName = item.GetProperty("fileName").GetString()!;
            Assert.True(seen.Add(fileName), "分页出现重复条目：" + fileName);
        }
    }

    [Fact]
    public async Task StartAsync_随机环形回绕_用游标上界只取起点之前的条目()
    {
        static MediaItem Media(long id, string name, long rank) => new()
        {
            Id = id,
            Path = "/lib/" + name,
            FileName = name,
            Directory = "/lib",
            Kind = MediaKind.Image,
            FileSize = 1,
            IsFavorite = true,
            RandomRank = rank
        };

        // 起点 200：第一段取 [200, +∞) 即 c、a；回绕段取 [0, 200) 即 b，
        // 两段并集正好覆盖全部三条且不重复。
        MediaItem[] items =
        [
            Media(1, "a.jpg", 300), Media(2, "b.jpg", 100), Media(3, "c.jpg", 200)
        ];

        await using var server = new WebAccessServer(
            new StubMediaRepository(items),
            new StubFolderRepository("/lib"),
            new StubFavoriteGroupRepository([]),
            storedPasswordHash: null,
            port: 18842);

        await server.StartAsync();

        var (tailStatus, tailBody) = await RawRequestAsync(
            server.Port,
            "GET /api/items?sort=random&limit=60&kind=image&cursor=200 HTTP/1.1");

        Assert.Equal(200, tailStatus);
        Assert.Contains("c.jpg", tailBody, StringComparison.Ordinal);
        Assert.Contains("a.jpg", tailBody, StringComparison.Ordinal);
        Assert.DoesNotContain("b.jpg", tailBody, StringComparison.Ordinal);

        var (wrapStatus, wrapBody) = await RawRequestAsync(
            server.Port,
            "GET /api/items?sort=random&limit=60&kind=image&cursor=0&cursorEnd=200 HTTP/1.1");

        Assert.Equal(200, wrapStatus);
        Assert.Contains("b.jpg", wrapBody, StringComparison.Ordinal);
        Assert.DoesNotContain("c.jpg", wrapBody, StringComparison.Ordinal);
        Assert.DoesNotContain("a.jpg", wrapBody, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StartAsync_收藏夹共享_未收藏条目既不可见也不可直取()
    {
        // 服务定位为「只共享收藏夹」：列表不带客户端可控的收藏开关，
        // 且知道主键也不能越过收藏范围取到详情、缩略图与媒体流。
        var directory = Directory.CreateTempSubdirectory("zhaiphotos-favorite-");

        try
        {
            var favoritePath = Path.Combine(directory.FullName, "favorite.png");
            var otherPath = Path.Combine(directory.FullName, "other.png");

            using (var image = new SixLabors.ImageSharp.Image<SixLabors.ImageSharp.PixelFormats.Rgba32>(10, 10))
            {
                image.SaveAsPng(favoritePath);
                image.SaveAsPng(otherPath);
            }

            MediaItem[] items =
            [
                new MediaItem
                {
                    Id = 1,
                    Path = favoritePath,
                    FileName = "favorite.png",
                    Directory = directory.FullName,
                    Kind = MediaKind.Image,
                    FileSize = new FileInfo(favoritePath).Length,
                    IsFavorite = true
                },
                new MediaItem
                {
                    Id = 2,
                    Path = otherPath,
                    FileName = "other.png",
                    Directory = directory.FullName,
                    Kind = MediaKind.Image,
                    FileSize = new FileInfo(otherPath).Length,
                    IsFavorite = false
                }
            ];

            await using var server = new WebAccessServer(
                new StubMediaRepository(items),
                new StubFolderRepository(directory.FullName),
                new StubFavoriteGroupRepository([]),
                storedPasswordHash: null,
                port: 18834);

            await server.StartAsync();

            var (listStatus, listBody) = await RawRequestAsync(server.Port, "GET /api/items?limit=10 HTTP/1.1");

            Assert.Equal(200, listStatus);
            Assert.Contains("favorite.png", listBody, StringComparison.Ordinal);
            Assert.DoesNotContain("other.png", listBody, StringComparison.Ordinal);

            var (detailStatus, _) = await RawRequestAsync(server.Port, "GET /api/items/2 HTTP/1.1");
            var (thumbStatus, _) = await RawRequestAsync(server.Port, "GET /thumb/2 HTTP/1.1");
            var (mediaStatus, _) = await RawRequestAsync(server.Port, "GET /media/2 HTTP/1.1");

            Assert.Equal(404, detailStatus);
            Assert.Equal(404, thumbStatus);
            Assert.Equal(404, mediaStatus);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task StartAsync_会话相关响应_禁止被缓存()
    {
        // 首页与接口响应随登录态变化且含用户隐私数据，必须带 no-store；缺少该头时浏览器会按
        // 启发式规则自行缓存，共享设备或经代理访问时可能读到陈旧数据或他人的数据。
        await using var server = CreateServer(null, 18817);
        await server.StartAsync();

        var (homeStatus, _, homeHeaders) = await RawRequestBytesWithHeadersAsync(
            server.Port,
            Encoding.UTF8.GetBytes("GET / HTTP/1.1\r\n\r\n"));

        Assert.Equal(200, homeStatus);
        Assert.Contains(homeHeaders, h => IsNoStore(h));

        var (apiStatus, _, apiHeaders) = await RawRequestBytesWithHeadersAsync(
            server.Port,
            Encoding.UTF8.GetBytes("GET /api/items HTTP/1.1\r\n\r\n"));

        Assert.Equal(200, apiStatus);
        Assert.Contains(apiHeaders, h => IsNoStore(h));
    }

    /// <summary>判断响应头是否为 Cache-Control: no-store。</summary>
    private static bool IsNoStore(string header) =>
        header.StartsWith("Cache-Control:", StringComparison.OrdinalIgnoreCase)
        && header.Contains("no-store", StringComparison.OrdinalIgnoreCase);

    [Fact]
    public async Task StartAsync_未登录访问条目接口_返回401()
    {
        await using var server = CreateServer(AuthService.HashPassword("secret"), 18812);
        await server.StartAsync();

        var (status, _) = await RawRequestAsync(server.Port, "GET /api/items HTTP/1.1");

        Assert.Equal(401, status);
    }

    [Fact]
    public async Task StartAsync_设密码后未登录_首页可访问但接口仍401()
    {
        // 静态资源必须先于鉴权分发：页面骨架不含用户数据，而登录遮罩得先能渲染出来，
        // 否则新设备访问 / 只会拿到一段 401 JSON，永远看不到密码框。
        await using var server = CreateServer(AuthService.HashPassword("secret"), 18836);

        await server.StartAsync();

        var (homeStatus, homeBody) = await RawRequestAsync(server.Port, "GET / HTTP/1.1");

        Assert.Equal(200, homeStatus);
        Assert.Contains("id=\"grid\"", homeBody, StringComparison.Ordinal);

        var (scriptStatus, _) = await RawRequestAsync(server.Port, "GET /app.js HTTP/1.1");

        Assert.Equal(200, scriptStatus);

        // 数据接口仍必须拦在登录之后：静态资源公开不等于数据公开。
        var (apiStatus, _) = await RawRequestAsync(server.Port, "GET /api/items HTTP/1.1");

        Assert.Equal(401, apiStatus);
    }

    [Fact]
    public async Task StartAsync_登录后携带令牌_可访问条目接口()
    {
        await using var server = CreateServer(AuthService.HashPassword("secret"), 18813);
        await server.StartAsync();

        var loginBody = Encoding.UTF8.GetBytes("""{"password":"secret"}""");
        var loginHead = Encoding.UTF8.GetBytes(
            $"POST /api/login HTTP/1.1\r\nContent-Length: {loginBody.Length}\r\n\r\n");

        var loginRequest = new byte[loginHead.Length + loginBody.Length];
        Buffer.BlockCopy(loginHead, 0, loginRequest, 0, loginHead.Length);
        Buffer.BlockCopy(loginBody, 0, loginRequest, loginHead.Length, loginBody.Length);

        var (loginStatus, _, loginHeaders) = await RawRequestBytesWithHeadersAsync(server.Port, loginRequest);

        Assert.Equal(200, loginStatus);

        var cookie = loginHeaders
            .FirstOrDefault(h => h.StartsWith("Set-Cookie:", StringComparison.Ordinal));

        Assert.NotNull(cookie);

        // 登录 Cookie 必须是会话级：不写 Max-Age / Expires，关闭浏览器即清除。
        Assert.DoesNotContain("Max-Age", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Expires", cookie, StringComparison.OrdinalIgnoreCase);

        var token = cookie![("Set-Cookie:".Length)..].Trim()
            .Split(';')[0]["pa_token=".Length..];

        var (status, _) = await RawRequestAsync(
            server.Port,
            $"GET /api/items HTTP/1.1\r\nCookie: pa_token={token}");

        Assert.Equal(200, status);
    }

    [Fact]
    public async Task StartAsync_登出后令牌立即失效()
    {
        await using var server = CreateServer(AuthService.HashPassword("secret"), 18825);
        await server.StartAsync();

        var loginBody = Encoding.UTF8.GetBytes("""{"password":"secret"}""");
        var loginHead = Encoding.UTF8.GetBytes(
            $"POST /api/login HTTP/1.1\r\nContent-Length: {loginBody.Length}\r\n\r\n");

        var loginRequest = new byte[loginHead.Length + loginBody.Length];
        Buffer.BlockCopy(loginHead, 0, loginRequest, 0, loginHead.Length);
        Buffer.BlockCopy(loginBody, 0, loginRequest, loginHead.Length, loginBody.Length);

        var (_, _, loginHeaders) = await RawRequestBytesWithHeadersAsync(server.Port, loginRequest);

        var cookie = loginHeaders
            .First(h => h.StartsWith("Set-Cookie:", StringComparison.Ordinal));
        var token = cookie![("Set-Cookie:".Length)..].Trim().Split(';')[0]["pa_token=".Length..];

        // 登出：吊销会话并下发过期 Cookie。
        var (logoutStatus, _) = await RawRequestAsync(
            server.Port, $"POST /api/logout HTTP/1.1\r\nCookie: pa_token={token}");
        Assert.Equal(200, logoutStatus);

        // 旧令牌必须立即失效：登出后旧 Cookie 访问受保护资源返回 401。
        var (status, _) = await RawRequestAsync(
            server.Port, $"GET /api/items HTTP/1.1\r\nCookie: pa_token={token}");
        Assert.Equal(401, status);
    }

    [Fact]
    public async Task StartAsync_未知路径_返回404()
    {
        await using var server = CreateServer(null, 18814);
        await server.StartAsync();

        var (status, _) = await RawRequestAsync(server.Port, "GET /nonexistent HTTP/1.1");

        Assert.Equal(404, status);
    }

    [Fact]
    public async Task StartAsync_分组列表_只返回编号名称与成员数()
    {
        var groups = new[]
        {
            new FavoriteGroup { Id = 7, Name = "Trip", SortOrder = 1, ItemCount = 2 },
            new FavoriteGroup { Id = 8, Name = "Family", SortOrder = 2, ItemCount = 1 }
        };

        await using var server = new WebAccessServer(
            new StubMediaRepository([]),
            new StubFolderRepository("/lib"),
            new StubFavoriteGroupRepository(groups),
            null,
            18837);
        await server.StartAsync();

        var (status, body) = await RawRequestAsync(server.Port, "GET /api/groups HTTP/1.1");

        Assert.Equal(200, status);
        Assert.Contains("\"name\":\"Trip\"", body, StringComparison.Ordinal);
        Assert.Contains("\"itemCount\":2", body, StringComparison.Ordinal);
        Assert.DoesNotContain("\"directory\"", body, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>三条收藏项：7 号组、8 号组与未分组各一条，用于验证分组筛选的真实语义。</summary>
    private static (MediaItem[] Items, Dictionary<long, long[]> Memberships) GroupedItems()
    {
        static MediaItem Media(long id, string name) => new()
        {
            Id = id,
            Path = "/lib/" + name,
            FileName = name,
            Directory = "/lib",
            Kind = MediaKind.Image,
            FileSize = 1,
            IsFavorite = true
        };

        return (
            [Media(1, "in-group.jpg"), Media(2, "other.jpg"), Media(3, "ungrouped.jpg")],
            new Dictionary<long, long[]> { [1] = [7], [2] = [8] });
    }

    [Fact]
    public async Task StartAsync_按分组筛选_只返回该组收藏项()
    {
        var (items, memberships) = GroupedItems();

        await using var server = new WebAccessServer(
            new StubMediaRepository(items, memberships),
            new StubFolderRepository("/lib"),
            new StubFavoriteGroupRepository([]),
            null,
            18838);
        await server.StartAsync();

        var (status, body) = await RawRequestAsync(server.Port, "GET /api/items?group=7 HTTP/1.1");

        Assert.Equal(200, status);
        Assert.Contains("in-group.jpg", body, StringComparison.Ordinal);
        Assert.DoesNotContain("other.jpg", body, StringComparison.Ordinal);
        Assert.DoesNotContain("ungrouped.jpg", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StartAsync_按未分组筛选_只返回无归属的收藏项()
    {
        var (items, memberships) = GroupedItems();

        await using var server = new WebAccessServer(
            new StubMediaRepository(items, memberships),
            new StubFolderRepository("/lib"),
            new StubFavoriteGroupRepository([]),
            null,
            18839);
        await server.StartAsync();

        var (status, body) = await RawRequestAsync(server.Port, "GET /api/items?group=0 HTTP/1.1");

        Assert.Equal(200, status);
        Assert.Contains("ungrouped.jpg", body, StringComparison.Ordinal);
        Assert.DoesNotContain("in-group.jpg", body, StringComparison.Ordinal);
        Assert.DoesNotContain("other.jpg", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StartAsync_非法分组编号_返回400()
    {
        await using var server = CreateServer(null, 18840);
        await server.StartAsync();

        var (status, _) = await RawRequestAsync(server.Port, "GET /api/items?group=abc HTTP/1.1");

        Assert.Equal(400, status);
    }

    [Fact]
    public async Task StartAsync_未登录访问分组接口_返回401()
    {
        await using var server = CreateServer(AuthService.HashPassword("secret"), 18841);
        await server.StartAsync();

        var (status, _) = await RawRequestAsync(server.Port, "GET /api/groups HTTP/1.1");

        Assert.Equal(401, status);
    }

    [Fact]
    public async Task StartAsync_畸形请求_返回400且服务器不崩溃()
    {
        await using var server = CreateServer(null, 18815);
        await server.StartAsync();

        var (status, _) = await RawRequestAsync(server.Port, "NOT-HTTP AT ALL\r\n\r\n");

        Assert.Equal(400, status);

        // 服务器在畸形请求后仍应可服务后续请求。
        var (healthStatus, _) = await RawRequestAsync(server.Port, "GET /api/health HTTP/1.1");
        Assert.Equal(200, healthStatus);
    }

    [Fact]
    public async Task StartAsync_响应携带安全头()
    {
        await using var server = CreateServer(null, 18816);
        await server.StartAsync();

        var (_, _, headers) = await RawRequestWithHeadersAsync(server.Port, "GET /api/health HTTP/1.1");

        Assert.Contains(headers, h => h.StartsWith("X-Content-Type-Options:", StringComparison.Ordinal));
        Assert.Contains(headers, h => h.StartsWith("Content-Security-Policy:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task StartAsync_媒体请求_流式返回完整文件()
    {
        var directory = Directory.CreateTempSubdirectory("zhaiphotos-media-");

        try
        {
            var content = new byte[64 * 1024];
            Random.Shared.NextBytes(content);

            var path = Path.Combine(directory.FullName, "clip.bin");
            await File.WriteAllBytesAsync(path, content);

            await using var server = CreateServerWithMedia(path, directory.FullName, null, 18821);
            await server.StartAsync();

            var (status, body, headers) = await RawRequestBinaryAsync(
                server.Port,
                "GET /media/1 HTTP/1.1\r\n\r\n");

            Assert.Equal(200, status);
            Assert.Contains(headers, h => h.Equals("Content-Length: 65536", StringComparison.Ordinal));
            Assert.Equal(content, body);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task StartAsync_媒体区间请求_严格按范围截断()
    {
        var directory = Directory.CreateTempSubdirectory("zhaiphotos-range-");

        try
        {
            var content = new byte[1024];
            Random.Shared.NextBytes(content);

            var path = Path.Combine(directory.FullName, "clip.bin");
            await File.WriteAllBytesAsync(path, content);

            await using var server = CreateServerWithMedia(path, directory.FullName, null, 18822);
            await server.StartAsync();

            var (status, body, headers) = await RawRequestBinaryAsync(
                server.Port,
                "GET /media/1 HTTP/1.1\r\nRange: bytes=16-31\r\n\r\n");

            Assert.Equal(206, status);

            // 越界写出（多给尾部字节）会让播放器把后续数据当成下一帧，必须严格按 16 字节截断。
            Assert.Equal(16, body.Length);
            Assert.Equal(content[16..32], body);
            Assert.Contains(headers, h => h.StartsWith("Content-Range:", StringComparison.Ordinal));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task StartAsync_缩略图请求_正常尺寸返回图片()
    {
        var directory = Directory.CreateTempSubdirectory("zhaiphotos-thumb-");

        try
        {
            var path = Path.Combine(directory.FullName, "tiny.png");

            using (var image = new SixLabors.ImageSharp.Image<SixLabors.ImageSharp.PixelFormats.Rgba32>(50, 50))
            {
                image.SaveAsPng(path);
            }

            await using var server = CreateServerWithMedia(path, directory.FullName, null, 18823);
            await server.StartAsync();

            var (status, _, headers) = await RawRequestBinaryAsync(server.Port, "GET /thumb/1 HTTP/1.1\r\n\r\n");

            Assert.Equal(200, status);
            Assert.Contains(headers, h => h.StartsWith("Content-Type: image/", StringComparison.Ordinal));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task StartAsync_缩略图请求_源图超解码上限返回404()
    {
        var directory = Directory.CreateTempSubdirectory("zhaiphotos-bomb-");

        try
        {
            // 50×50 = 2500 像素；把上限调到 1000 即可模拟「解码炸弹」而不必生成超大图。
            var path = Path.Combine(directory.FullName, "tiny.png");

            using (var image = new SixLabors.ImageSharp.Image<SixLabors.ImageSharp.PixelFormats.Rgba32>(50, 50))
            {
                image.SaveAsPng(path);
            }

            await using var server = CreateServerWithMedia(path, directory.FullName, null, 18824);
            server.MaxDecodedPixels = 1000;
            await server.StartAsync();

            var (status, _) = await RawRequestAsync(server.Port, "GET /thumb/1 HTTP/1.1");

            Assert.Equal(404, status);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task StartAsync_慢速连接占满并发_超时回收后服务恢复()
    {
        await using var server = CreateServer(null, 18820);
        await server.StartAsync();

        // Slowloris 形态：建立远超并发上限的连接，且一律不发数据。
        var idle = new List<TcpClient>();

        for (var i = 0; i < 40; i++)
        {
            var client = new TcpClient();
            await client.ConnectAsync("127.0.0.1", server.Port);
            idle.Add(client);
        }

        try
        {
            // 首字节上限（10 秒）过后，全部连接应被回收，服务重新可服务。
            await Task.Delay(TimeSpan.FromSeconds(12));

            var (status, _) = await RawRequestAsync(server.Port, "GET /api/health HTTP/1.1");
            Assert.Equal(200, status);
        }
        finally
        {
            foreach (var client in idle)
            {
                client.Dispose();
            }
        }
    }

    /// <summary>创建使用内存桩仓储的服务器实例。</summary>
    private static WebAccessServer CreateServer(string? passwordHash, int port)
    {
        IMediaItemRepository mediaItems = new StubMediaRepository([]);
        ILibraryFolderRepository folders = new StubFolderRepository();

        return new WebAccessServer(mediaItems, folders, new StubFavoriteGroupRepository([]), passwordHash, port);
    }

    [Fact]
    public async Task StartAsync_绑定指定地址_可访问地址收敛且服务可用()
    {
        IMediaItemRepository mediaItems = new StubMediaRepository([]);
        ILibraryFolderRepository folders = new StubFolderRepository();
        await using var server = new WebAccessServer(
            mediaItems, folders, new StubFavoriteGroupRepository([]), null, 18830,
            logger: null, bindAddress: "127.0.0.1");

        await server.StartAsync();

        // 绑定具体网卡后只列该地址：其它网卡的请求到不了监听器，列出会造成误导。
        Assert.Equal(LoopbackOnlyUrl, server.ActiveUrls);

        var (status, _) = await RawRequestAsync(server.Port, "GET /api/health HTTP/1.1");

        Assert.Equal(200, status);
    }

    [Fact]
    public void 构造_绑定地址格式非法_抛参数异常()
    {
        IMediaItemRepository mediaItems = new StubMediaRepository([]);
        ILibraryFolderRepository folders = new StubFolderRepository();

        // 显式配置不可静默回退到全网卡监听：安全相关的降级必须是显式失败。
        Assert.Throws<ArgumentException>(() =>
            new WebAccessServer(
                mediaItems, folders, new StubFavoriteGroupRepository([]), null, 18831,
                logger: null, bindAddress: "not-an-ip"));
    }

    [Fact]
    public async Task StartAsync_未指定绑定地址_保持全部网卡监听行为()
    {
        await using var server = CreateServer(passwordHash: null, port: 18832);

        await server.StartAsync();

        // 默认（未指定网卡）保持既有行为：列出本机可访问地址，不回退为空或回环。
        Assert.NotEmpty(server.ActiveUrls);
        Assert.All(server.ActiveUrls, url => Assert.StartsWith("http://", url, StringComparison.Ordinal));
    }

    /// <summary>创建含单个媒体条目、且该条目位于已启用扫描源内的服务器实例。</summary>
    /// <remarks>服务只对外暴露收藏夹，故这条测试条目必须是收藏项，否则各媒体用例会统一 404。</remarks>
    private static WebAccessServer CreateServerWithMedia(
        string mediaPath,
        string libraryRoot,
        string? passwordHash,
        int port)
    {
        var item = new MediaItem
        {
            Id = 1,
            Path = mediaPath,
            FileName = Path.GetFileName(mediaPath),
            Directory = libraryRoot,
            Kind = MediaKind.Image,
            FileSize = new FileInfo(mediaPath).Length,
            IsFavorite = true
        };

        IMediaItemRepository mediaItems = new StubMediaRepository([item]);
        ILibraryFolderRepository folders = new StubFolderRepository(libraryRoot);

        return new WebAccessServer(mediaItems, folders, new StubFavoriteGroupRepository([]), passwordHash, port);
    }

    /// <summary>发送原始请求并按字节返回状态码、正文与头部行，供二进制响应断言使用。</summary>
    private static async Task<(int Status, byte[] Body, List<string> Headers)> RawRequestBinaryAsync(
        int port,
        string rawRequest)
    {
        using var client = new TcpClient();
        await client.ConnectAsync("127.0.0.1", port);

        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.UTF8.GetBytes(rawRequest));
        await stream.FlushAsync();

        var buffer = new byte[256 * 1024];
        var total = 0;
        int read;

        while (total < buffer.Length
               && (read = await stream.ReadAsync(buffer.AsMemory(total))) > 0)
        {
            total += read;
        }

        var separator = buffer.AsSpan(0, total).IndexOf("\r\n\r\n"u8);

        var headerText = Encoding.UTF8.GetString(buffer, 0, separator);
        var lines = headerText.Split(["\r\n"], StringSplitOptions.None);

        return (
            int.Parse(lines[0].Split(' ')[1], CultureInfo.InvariantCulture),
            buffer[(separator + 4)..total],
            lines.Skip(1).ToList());
    }

    /// <summary>空的媒体条目桩仓储。</summary>
    private sealed class StubMediaRepository : IMediaItemRepository
    {
        private readonly List<MediaItem> _items;
        private readonly IReadOnlyDictionary<long, long[]> _memberships;

        public StubMediaRepository(
            IReadOnlyList<MediaItem> items,
            IReadOnlyDictionary<long, long[]>? memberships = null)
        {
            _items = [.. items];
            _memberships = memberships ?? new Dictionary<long, long[]>();
        }

        public Task UpsertBatchAsync(
            IReadOnlyList<MediaItem> items, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task<IReadOnlyList<string>> GetPathsUnderDirectoryAsync(
            string directory, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>([]);

        public async IAsyncEnumerable<string> EnumeratePathsUnderDirectoryAsync(
            string directory,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }

        public Task DeleteByPathsAsync(
            IReadOnlyList<string> paths, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task<IReadOnlyList<(long Id, string Path, string? ContentHash)>> GetIdPathHashesByPathsAsync(
            IReadOnlyList<string> paths, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<(long Id, string Path, string? ContentHash)>>([]);

        public Task DeleteByIdsAsync(
            IReadOnlyList<long> ids, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        // 按与真实仓储一致的语义过滤：收藏范围与类型筛选都要生效，
        // 否则「列表只返回收藏条目」这类用例会被桩掩盖成假通过。
        public Task<IReadOnlyList<MediaItem>> QueryAsync(
            MediaQuery query, CancellationToken cancellationToken = default)
        {
            IEnumerable<MediaItem> result = _items;

            if (query.Kind.HasValue)
            {
                result = result.Where(item => item.Kind == query.Kind.Value);
            }

            if (query.IsFavorite.HasValue)
            {
                result = result.Where(item => item.IsFavorite == query.IsFavorite.Value);
            }

            if (query.FavoriteGroupId is { } groupId)
            {
                result = result.Where(item =>
                    _memberships.TryGetValue(item.Id, out var groups) && groups.Contains(groupId));
            }

            if (query.OnlyUngrouped)
            {
                result = result.Where(item =>
                    !_memberships.TryGetValue(item.Id, out var groups) || groups.Length == 0);
            }

            if (!string.IsNullOrWhiteSpace(query.SearchText))
            {
                result = result.Where(item =>
                    item.FileName.Contains(query.SearchText, StringComparison.OrdinalIgnoreCase));
            }

            // 随机序按 random_rank 升序并由游标推进（rank 不连续，不能配合 offset 使用）；
            // 有上界时只取区间内条目，与真实仓储的环形回绕语义一致。
            if (query.SortKey == MediaSortKey.Random)
            {
                result = result
                    .Where(item => item.RandomRank.HasValue
                        && (query.RandomCursor is null
                            || item.RandomRank.Value >= query.RandomCursor.Value)
                        && (query.RandomCursorEnd is null
                            || item.RandomRank.Value < query.RandomCursorEnd.Value))
                    .OrderBy(item => item.RandomRank!.Value);

                return Task.FromResult<IReadOnlyList<MediaItem>>([.. result.Take(query.Take)]);
            }

            return Task.FromResult<IReadOnlyList<MediaItem>>(
                [.. result.Skip(query.Skip).Take(query.Take)]);
        }

        public Task<IReadOnlyList<MediaItem>> GetHashPendingAsync(
            int limit, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<MediaItem>>([]);

        public Task UpdateHashBatchAsync(
            IReadOnlyList<(long Id, string? ContentHash, string? QuickHash)> updates, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task<IReadOnlyList<(string Path, long FileSize, DateTimeOffset ModifiedUtc, string? ContentHash, string? QuickHash)>>
            GetHashStatesByPathsAsync(
                IReadOnlyList<string> paths, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<(string Path, long FileSize, DateTimeOffset ModifiedUtc, string? ContentHash, string? QuickHash)>>([]);

        public Task<IReadOnlyList<MediaItem>> GetByPathsAsync(
            IReadOnlyList<string> paths, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<MediaItem>>([]);

        public Task<int> CountAsync(MediaKind? kind, CancellationToken cancellationToken = default) =>
            Task.FromResult(0);

        public Task<int> CountByQueryAsync(MediaQuery query, CancellationToken cancellationToken = default) =>
            Task.FromResult(0);

        public Task<MediaItem?> GetAtOffsetAsync(
            MediaKind? kind, int offset, CancellationToken cancellationToken = default) =>
            Task.FromResult<MediaItem?>(null);

        public Task<MediaItem?> GetByIdAsync(
            long id, CancellationToken cancellationToken = default) =>
            Task.FromResult(_items.FirstOrDefault(i => i.Id == id));

        public Task<IReadOnlyList<MediaItem>> GetMetadataPendingAsync(
            int limit, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<MediaItem>>([]);

        public Task UpdateMetadataBatchAsync(
            IReadOnlyList<MediaMetadataUpdate> updates, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task UpdateDimensionsOnlyAsync(
            IReadOnlyList<(long Id, int Width, int Height)> updates,
            CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    /// <summary>收藏分组桩仓储：只提供列表查询，写操作在只读 Web 服务中不可达。</summary>
    private sealed class StubFavoriteGroupRepository : IFavoriteGroupRepository
    {
        private readonly IReadOnlyList<FavoriteGroup> _groups;

        public StubFavoriteGroupRepository(IReadOnlyList<FavoriteGroup> groups) => _groups = groups;

        public Task<IReadOnlyList<FavoriteGroup>> GetAllAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(_groups);

        public Task<FavoriteGroup> AddAsync(string name, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task RenameAsync(long id, string name, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task DeleteAsync(long id, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task SetMembershipAsync(
            long groupId, IReadOnlyList<string> contentHashes, bool isMember, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task ClearMembershipAsync(
            IReadOnlyList<string> contentHashes, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyDictionary<string, IReadOnlyList<long>>> GetGroupIdsByHashesAsync(
            IReadOnlyList<string> contentHashes, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<string, IReadOnlyList<long>>>(
                new Dictionary<string, IReadOnlyList<long>>(StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>发送原始请求字节并返回状态码、正文与头部行。</summary>
    private static async Task<(int Status, string Body, List<string> Headers)> RawRequestBytesWithHeadersAsync(
        int port,
        byte[] bytes)
    {
        using var client = new TcpClient();
        await client.ConnectAsync("127.0.0.1", port);

        var stream = client.GetStream();
        await stream.WriteAsync(bytes);
        await stream.FlushAsync();

        var buffer = new byte[64 * 1024];
        var total = 0;
        int read;

        while (total < buffer.Length
               && (read = await stream.ReadAsync(buffer.AsMemory(total))) > 0)
        {
            total += read;
        }

        var text = Encoding.UTF8.GetString(buffer, 0, total);
        var headerEnd = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        var headerPart = text[..headerEnd];
        var body = text[(headerEnd + 4)..];
        var lines = headerPart.Split(["\r\n"], StringSplitOptions.None);

        return (int.Parse(lines[0].Split(' ')[1], CultureInfo.InvariantCulture), body, lines.Skip(1).ToList());
    }

    /// <summary>发送原始 HTTP 请求并返回状态码与正文。</summary>
    private static async Task<(int Status, string Body)> RawRequestAsync(int port, string requestLine)
    {
        var (status, body, _) = await RawRequestWithHeadersAsync(
            port,
            $"{requestLine}\r\nHost: test\r\n\r\n");

        return (status, body);
    }

    /// <summary>发送原始请求（含体内部分）并返回状态码、正文与头部行。</summary>
    private static async Task<(int Status, string Body, List<string> Headers)> RawRequestWithHeadersAsync(
        int port,
        string rawRequest)
    {
        using var client = new TcpClient();
        await client.ConnectAsync("127.0.0.1", port);

        var raw = rawRequest.Contains("\r\n", StringComparison.Ordinal)
            ? rawRequest
            : $"{rawRequest}\r\nHost: test\r\n\r\n";

        var bytes = Encoding.UTF8.GetBytes(raw);
        var stream = client.GetStream();
        await stream.WriteAsync(bytes);
        await stream.FlushAsync();

        var buffer = new byte[64 * 1024];
        var total = 0;
        int read;

        while (total < buffer.Length
               && (read = await stream.ReadAsync(buffer.AsMemory(total))) > 0)
        {
            total += read;
        }

        var text = Encoding.UTF8.GetString(buffer, 0, total);
        var headerEnd = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        var headerPart = text[..headerEnd];
        var body = text[(headerEnd + 4)..];
        var lines = headerPart.Split(["\r\n"], StringSplitOptions.None);

        return (int.Parse(lines[0].Split(' ')[1], CultureInfo.InvariantCulture), body, lines.Skip(1).ToList());
    }

    /// <summary>扫描源桩仓储；传入的路径即为已启用的库目录，用于路径归属校验。</summary>
    private sealed class StubFolderRepository : ILibraryFolderRepository
    {
        private readonly List<LibraryFolder> _folders;

        public StubFolderRepository(params string[] paths) =>
            _folders = [.. paths.Select((path, index) => new LibraryFolder
            {
                Id = index + 1,
                Path = path,
                DisplayName = path,
                IsEnabled = true
            })];

        public Task<IReadOnlyList<LibraryFolder>> GetAllAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<LibraryFolder>>(_folders);

        public Task<LibraryFolder> AddAsync(
            string path, string? displayName = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new LibraryFolder { Id = 1, Path = path, DisplayName = path });

        public Task RemoveAsync(long id, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SetEnabledAsync(long id, bool isEnabled, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task UpdateLastScanAsync(
            long id, DateTimeOffset scannedUtc, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task UpdateDisplayNameAsync(
            long id, string displayName, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }
}
