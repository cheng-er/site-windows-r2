using System.Globalization;
using System.IO;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SiteWindows.App.Services;
using SiteWindows.App.Ui;

namespace SiteWindows.App.Tests;

/// <summary>
/// 设计/88 §3.3：不启动 Kestrel，只构建未 Start 的 WebApplication，
/// 从 endpoint data source 检查 route pattern、GET/HEAD 与鉴权 metadata。
/// </summary>
[TestClass]
public sealed class RemotePhotoEndpointTests
{
    private static IEnumerable<RouteEndpoint> RouteEndpoints(WebApplication app) =>
        ((IEndpointRouteBuilder)app).DataSources.SelectMany(ds => ds.Endpoints).OfType<RouteEndpoint>();

    [TestMethod]
    public async Task UniqueRoot_MapsGetAndHeadCatchAllWithAuthorizationMetadata()
    {
        var root = Path.Combine(Path.GetTempPath(), "cr095a-endpoint-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var photos = RecordPhotoServing.CreateForRoot("/photos", root);
            Assert.IsTrue(photos.WebEndpointAvailable, "前置：唯一根 + /photos 前缀应可注册 endpoint");

            var builder = WebApplication.CreateBuilder();
            builder.Services.AddAuthorization();
            var app = builder.Build();
            try
            {
                RemotePhotoEndpoint.Map(app, photos);

                var endpoint = RouteEndpoints(app).Single(e =>
                    e.RoutePattern.RawText == "/photos/{rootIndex:int}/{**relative}");

                var methods = endpoint.Metadata.OfType<HttpMethodMetadata>().Single();
                CollectionAssert.AreEquivalent(
                    new[] { "GET", "HEAD" }, methods.HttpMethods.ToList(),
                    "只允许 GET/HEAD");

                Assert.IsTrue(endpoint.Metadata.OfType<IAuthorizeData>().Any(),
                    "endpoint 必须携带 IAuthorizeData（RequireAuthorization）");
                Assert.IsFalse(endpoint.Metadata.OfType<IAllowAnonymous>().Any(),
                    "不得出现 anonymous metadata");
            }
            finally
            {
                await app.DisposeAsync();
            }
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    [TestMethod]
    public async Task MissingRoot_DoesNotMapPhotoEndpoint()
    {
        var photos = RecordPhotoServing.CreateForRoot("/photos", photoRoot: null);
        Assert.IsFalse(photos.WebEndpointAvailable, "前置：无唯一根不得宣称 endpoint 可用");

        var builder = WebApplication.CreateBuilder();
        builder.Services.AddAuthorization();
        var app = builder.Build();
        try
        {
            RemotePhotoEndpoint.Map(app, photos);

            Assert.IsFalse(RouteEndpoints(app).Any(e =>
                (e.RoutePattern.RawText ?? string.Empty).Contains("photos", StringComparison.OrdinalIgnoreCase)),
                "无根时不得注册任何 /photos 路由");
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task Root0ExistingImage_Returns200WithMime()
    {
        await WithTwoPhotoRoots(async (root0, root1, photos) =>
        {
            File.WriteAllBytes(Path.Combine(root0, "a.jpg"), [0xFF, 0xD8, 0xFF, 0x01]);
            var response = await InvokeMapped(photos, "/photos/0/a.jpg");
            Assert.AreEqual(200, response.Status);
            Assert.AreEqual("image/jpeg", response.MediaType);
            CollectionAssert.AreEqual(new byte[] { 0xFF, 0xD8, 0xFF, 0x01 }, response.Body);
        });
    }

    [TestMethod]
    public async Task Root1ExistingImage_Returns200()
    {
        await WithTwoPhotoRoots(async (root0, root1, photos) =>
        {
            File.WriteAllBytes(Path.Combine(root1, "b.jpg"), [0xFF, 0xD8, 0xFF, 0x02]);
            var response = await InvokeMapped(photos, "/photos/1/b.jpg");
            Assert.AreEqual(200, response.Status);
            Assert.AreEqual("image/jpeg", response.MediaType);
        });
    }

    [TestMethod]
    public async Task OutOfRangeAndNonIntegerIndex_Returns404()
    {
        await WithTwoPhotoRoots(async (root0, root1, photos) =>
        {
            File.WriteAllBytes(Path.Combine(root0, "a.jpg"), [0xFF, 0xD8, 0xFF, 0x01]);
            var over = await InvokeMapped(photos, "/photos/2/a.jpg");
            var negative = await InvokeMapped(photos, "/photos/-1/a.jpg");
            var abc = await InvokeMapped(photos, "/photos/abc/a.jpg");
            Assert.AreEqual(404, over.Status, "/photos/2/ 越界");
            Assert.AreEqual(404, negative.Status, "/photos/-1/");
            Assert.AreEqual(404, abc.Status, "/photos/abc/ 非整数");
        });
    }

    [TestMethod]
    public async Task CrossRootTraversal_Returns404()
    {
        await WithTwoPhotoRoots(async (root0, root1, photos) =>
        {
            File.WriteAllBytes(Path.Combine(root1, "secret.jpg"), [0xFF, 0xD8, 0xFF, 0x03]);
            var slash = await InvokeMapped(photos, "/photos/0/../secret.jpg");
            Assert.AreEqual(404, slash.Status, "跨根 ../ 必须 404");
        });
    }

    private static async Task WithTwoPhotoRoots(Func<string, string, RecordPhotoServing, Task> body)
    {
        var root0 = Path.Combine(Path.GetTempPath(), "cr095c-ep0-" + Guid.NewGuid().ToString("N"));
        var root1 = Path.Combine(Path.GetTempPath(), "cr095c-ep1-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root0);
        Directory.CreateDirectory(root1);
        try
        {
            var photos = RecordPhotoServing.CreateForRoots("/photos", [root0, root1]);
            Assert.IsTrue(photos.WebEndpointAvailable);
            await body(root0, root1, photos);
        }
        finally
        {
            try { Directory.Delete(root0, recursive: true); } catch (IOException) { }
            try { Directory.Delete(root1, recursive: true); } catch (IOException) { }
        }
    }

    private sealed record MappedResponse(int Status, string? MediaType, byte[] Body);

    private static async Task<MappedResponse> InvokeMapped(RecordPhotoServing photos, string path)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddAuthorization();
        var app = builder.Build();
        try
        {
            RemotePhotoEndpoint.Map(app, photos);
            if (!TryBindPhotoRoute(path, out var rootIndex, out var relative))
                return new MappedResponse(404, null, []);

            var endpoint = RouteEndpoints(app).Single(e =>
                e.RoutePattern.RawText == RemotePhotoEndpoint.RoutePattern);
            var http = new DefaultHttpContext();
            http.Request.Method = "GET";
            http.Request.Path = path;
            http.Request.RouteValues["rootIndex"] = rootIndex.ToString(CultureInfo.InvariantCulture);
            http.Request.RouteValues["relative"] = relative;
            http.RequestServices = app.Services;
            http.Response.Body = new MemoryStream();
            await endpoint.RequestDelegate!(http);
            http.Response.Body.Position = 0;
            using var copy = new MemoryStream();
            await http.Response.Body.CopyToAsync(copy);
            var media = http.Response.ContentType;
            if (media is not null)
            {
                var semi = media.IndexOf(';');
                if (semi >= 0) media = media[..semi];
            }
            return new MappedResponse(http.Response.StatusCode, media, copy.ToArray());
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    /// <summary>
    /// 手工绑定 /photos/{rootIndex:int}/{**relative}，避免 HttpClient 把 ../ 规范化掉，
    /// 也避免测试宿主缺少鉴权中间件时 RequireAuthorization 变成 500。
    /// 非整数索引视为路由未匹配 → 404。
    /// </summary>
    private static bool TryBindPhotoRoute(string path, out int rootIndex, out string? relative)
    {
        rootIndex = 0;
        relative = null;
        const string prefix = "/photos/";
        if (!path.StartsWith(prefix, StringComparison.Ordinal)) return false;
        var rest = path[prefix.Length..];
        var slash = rest.IndexOf('/');
        var indexText = slash < 0 ? rest : rest[..slash];
        relative = slash < 0 ? "" : rest[(slash + 1)..];
        return int.TryParse(indexText, NumberStyles.Integer, CultureInfo.InvariantCulture, out rootIndex);
    }
}
