using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using SiteWindows.App.Ui;

namespace SiteWindows.App.Services;

/// <summary>
/// 设计/88 §4.3、设计/91：受鉴权的 /photos 只读端点。仅注册 GET/HEAD；
/// 路由带根索引；handler 只经 <see cref="PhotoRequestPathPolicy"/> 判定，
/// 失败与越界一律 404，不区分缺失/根外/非图片，不返回目录、异常明细或物理路径。
/// </summary>
public static class RemotePhotoEndpoint
{
    public const string RoutePattern = "/photos/{rootIndex:int}/{**relative}";

    public static void Map(IEndpointRouteBuilder endpoints, RecordPhotoServing photos)
    {
        if (!photos.WebEndpointAvailable || photos.WebPhotoRoots.Count == 0) return;
        var roots = photos.WebPhotoRoots;

        endpoints.MapMethods(RoutePattern, ["GET", "HEAD"], (int rootIndex, string? relative) =>
                rootIndex >= 0 && rootIndex < roots.Count
                && PhotoRequestPathPolicy.TryResolveExistingImage(roots[rootIndex], relative, out var full, out var mime)
                    ? Results.File(full, mime, enableRangeProcessing: true)
                    : Results.NotFound())
            .RequireAuthorization();
    }
}
