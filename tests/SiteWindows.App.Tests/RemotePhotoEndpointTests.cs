using System.IO;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Authorization;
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
                    e.RoutePattern.RawText == "/photos/{**relative}");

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
}
