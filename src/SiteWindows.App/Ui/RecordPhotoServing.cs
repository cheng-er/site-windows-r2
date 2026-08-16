using System.IO;
using SiteWindows.App.Services;
using SiteWindows.App.ViewModels;

namespace SiteWindows.App.Ui;

/// <summary>
/// 设计/49 §3：单根则映射 photos.app；多根则不映射，Exists 的前
/// <see cref="MaxInlineExisting"/> 张读文件转 base64 data URI。
/// 设计/88：web 工厂 <c>Create("/photos")</c> 不占虚拟主机，改出
/// <c>/photos/&lt;encoded-relative&gt;</c> 相对 URL 并宣称 endpoint 可用。
/// </summary>
public sealed class RecordPhotoServing
{
    public const int MaxInlineExisting = 24;
    public const string VirtualHost = "photos.app";

    private readonly Dictionary<string, string?> _dataUri = new(StringComparer.OrdinalIgnoreCase);
    private int _inlined;

    public bool UsedVirtualHost { get; private init; }
    public string? PhotoRoot { get; private init; }
    public string PathTaken { get; private init; } = "none";
    /// <summary>web 工厂 + 唯一根为 true：可注册受鉴权的 /photos endpoint。</summary>
    public bool WebEndpointAvailable { get; private init; }
    public string? WebUrlPrefix { get; private init; }
    public int InlinedCount => _inlined;
    public int CappedExistingCount { get; private set; }

    public static RecordPhotoServing Create() => Create(urlPrefix: null);

    /// <summary>设计/88 §4.2：无 prefix = 桌面虚拟主机；有 prefix = web 相对 URL。</summary>
    public static RecordPhotoServing Create(string? urlPrefix)
    {
        if (!TryGetSinglePhotoRoot(out var root) || string.IsNullOrEmpty(root))
        {
            return CreateForRoot(urlPrefix, photoRoot: null);
        }
        return CreateForRoot(urlPrefix, root);
    }

    /// <summary>测试接缝（设计/88 §3.2）：注入「已决定的根」，绕开真实探根。</summary>
    internal static RecordPhotoServing CreateForRoot(string? urlPrefix, string? photoRoot)
    {
        if (string.IsNullOrWhiteSpace(photoRoot))
        {
            return new RecordPhotoServing
            {
                UsedVirtualHost = false,
                PhotoRoot = null,
                WebEndpointAvailable = false,
                PathTaken = "base64：ResolvePhotoPath 可落到现场记录镜像与 DataDirectory 两个根（或均未解析），按单走内联回退",
            };
        }

        if (string.IsNullOrWhiteSpace(urlPrefix))
        {
            return new RecordPhotoServing
            {
                UsedVirtualHost = true,
                PhotoRoot = photoRoot,
                WebEndpointAvailable = false,
                PathTaken = $"virtual-host：唯一根 {photoRoot} → https://{VirtualHost}/<relative>",
            };
        }

        return new RecordPhotoServing
        {
            UsedVirtualHost = false,
            PhotoRoot = photoRoot,
            WebUrlPrefix = urlPrefix,
            WebEndpointAvailable = true,
            PathTaken = $"web-endpoint：唯一根 {photoRoot} → {urlPrefix}/<relative>（GET/HEAD，需鉴权）",
        };
    }

    public string? ImgSrc(PhotoViewModel photo)
    {
        if (!photo.Exists || string.IsNullOrEmpty(photo.FullPath)) return null;

        if (PhotoRoot is not null && (UsedVirtualHost || WebEndpointAvailable))
        {
            var full = Path.GetFullPath(photo.FullPath);
            var root = Path.GetFullPath(PhotoRoot)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return null;
            var relative = full[root.Length..].Replace('\\', '/');
            // 桌面 photos.app 契约逐字兼容（不转义）；web URL 每段分别编码，保留 / 层级。
            return UsedVirtualHost
                ? $"https://{VirtualHost}/{relative}"
                : $"{WebUrlPrefix}/{EscapeSegments(relative)}";
        }

        if (_dataUri.TryGetValue(photo.FullPath, out var cached)) return cached;
        if (_inlined >= MaxInlineExisting)
        {
            CappedExistingCount++;
            _dataUri[photo.FullPath] = null;
            return null;
        }

        try
        {
            var bytes = File.ReadAllBytes(photo.FullPath);
            var mime = MimeOf(photo.FullPath);
            var uri = $"data:{mime};base64,{Convert.ToBase64String(bytes)}";
            _inlined++;
            _dataUri[photo.FullPath] = uri;
            return uri;
        }
        catch (IOException)
        {
            _dataUri[photo.FullPath] = null;
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            _dataUri[photo.FullPath] = null;
            return null;
        }
    }

    /// <summary>非空段分别 Uri.EscapeDataString，再以 / 拼接；空格、#、中文不形成坏 URL。</summary>
    private static string EscapeSegments(string relative)
    {
        var segments = relative.Split('/').Where(s => s.Length > 0);
        return string.Join("/", segments.Select(Uri.EscapeDataString));
    }

    private static string MimeOf(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        ".bmp" => "image/bmp",
        _ => "image/jpeg",
    };

    /// <summary>
    /// 用两条探针走现行 <see cref="AppEnvironment.ResolvePhotoPath"/>：普通相对路径 vs 附件/历史。
    /// 两根不同则不能映射单一虚拟主机。
    /// </summary>
    internal static bool TryGetSinglePhotoRoot(out string? root)
    {
        root = null;
        var current = ProbeRoot("b2-root-probe.jpg", up: 1);
        var legacy = ProbeRoot("附件/历史/b2-root-probe.jpg", up: 3);
        if (current is null && legacy is null) return false;
        if (current is not null && legacy is not null &&
            !string.Equals(current, legacy, StringComparison.OrdinalIgnoreCase))
            return false;
        root = current ?? legacy;
        return root is not null && Directory.Exists(root);
    }

    private static string? ProbeRoot(string stored, int up)
    {
        try
        {
            var full = AppEnvironment.ResolvePhotoPath(stored);
            if (string.IsNullOrEmpty(full)) return null;
            var dir = Path.GetFullPath(full);
            for (var i = 0; i < up; i++)
            {
                dir = Path.GetDirectoryName(dir) ?? "";
                if (dir.Length == 0) return null;
            }
            return Path.GetFullPath(dir);
        }
        catch (ArgumentException)
        {
            return null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }
}
