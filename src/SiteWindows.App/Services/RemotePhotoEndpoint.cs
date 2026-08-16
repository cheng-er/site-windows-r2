using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using SiteWindows.App.Ui;

namespace SiteWindows.App.Services;

/// <summary>
/// 设计/88 §4.3：受鉴权的 /photos 只读端点。仅注册 GET/HEAD；
/// handler 只经 <see cref="PhotoRequestPathPolicy"/> 判定，失败一律 404，
/// 不区分缺失/根外/非图片，不返回目录、异常明细或物理路径。
/// </summary>
public static class RemotePhotoEndpoint
{
    public const string RoutePattern = "/photos/{**relative}";

    public static void Map(IEndpointRouteBuilder endpoints, RecordPhotoServing photos)
    {
        if (photos.PhotoRoot is not { } root || !photos.WebEndpointAvailable) return;

        endpoints.MapMethods(RoutePattern, ["GET", "HEAD"], (string? relative) =>
                PhotoRequestPathPolicy.TryResolveExistingImage(root, relative, out var fullPath, out var contentType)
                    ? Results.File(fullPath, contentType, enableRangeProcessing: true)
                    : Results.NotFound())
            .RequireAuthorization();
    }
}
