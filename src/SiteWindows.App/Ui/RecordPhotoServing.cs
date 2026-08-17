using System.IO;
using SiteWindows.App.Services;
using SiteWindows.App.ViewModels;
using SiteWindows.Core.Models;

namespace SiteWindows.App.Ui;

/// <summary>
/// 设计/49 §3：单根则映射 photos.app；多根则不映射，Exists 的前
/// <see cref="MaxInlineExisting"/> 张读文件转 base64 data URI。
/// 设计/88：web 工厂 <c>Create("/photos")</c> 不占虚拟主机，改出
/// <c>/photos/&lt;encoded-relative&gt;</c> 相对 URL 并宣称 endpoint 可用。
/// 设计/91：web 改为 <c>/photos/{index}/&lt;encoded-relative&gt;</c>，支持 N 个根。
/// 2026-08-17：桌面**每个根各注册一个虚拟主机**（根 0 仍是 <see cref="VirtualHost"/>，
/// 契约逐字不变；其余 <c>photos1.app</c>…）。此前多根一律退回 base64 且只内联前 24 张，
/// 而生产恰好是双根——第 25 张起在桌面上是空框，远程端却因 CR-095C 能看全，桌面反而更差。
/// base64 只剩"一个根都没解析出来"这一种兜底。
/// </summary>
public sealed class RecordPhotoServing
{
    /// <summary>仅用于"零根"兜底内联；有根时走虚拟主机，无上限。</summary>
    public const int MaxInlineExisting = 24;
    public const string VirtualHost = "photos.app";

    /// <summary>根 0 保持 photos.app（既有契约与测试逐字依赖），其余按序号派生。</summary>
    public static string VirtualHostFor(int index) => index == 0 ? VirtualHost : $"photos{index}.app";

    private readonly Dictionary<string, string?> _dataUri = new(StringComparer.OrdinalIgnoreCase);
    private int _inlined;

    public bool UsedVirtualHost { get; private init; }
    /// <summary>根 0；多根时仍是第一个，供既有单根调用方与测试。</summary>
    public string? PhotoRoot { get; private init; }
    /// <summary>桌面要注册虚拟主机的全部根，与 <see cref="VirtualHostFor"/> 的下标一一对应。</summary>
    public IReadOnlyList<string> DesktopPhotoRoots { get; private init; } = [];
    public IReadOnlyList<string> WebPhotoRoots { get; private init; } = [];
    public string PathTaken { get; private init; } = "none";
    /// <summary>web 工厂 + 至少一个 web 根为 true：可注册受鉴权的 /photos endpoint。</summary>
    public bool WebEndpointAvailable { get; private init; }
    public string? WebUrlPrefix { get; private init; }
    public int InlinedCount => _inlined;
    public int CappedExistingCount { get; private set; }

    public static RecordPhotoServing Create() => Create(urlPrefix: null);

    /// <summary>设计/88 §4.2：无 prefix = 桌面虚拟主机；有 prefix = web 相对 URL。</summary>
    public static RecordPhotoServing Create(string? urlPrefix)
    {
        if (string.IsNullOrWhiteSpace(urlPrefix))
            return CreateForDesktopRoots(GetPhotoRoots());

        return CreateForRoots(urlPrefix, GetPhotoRoots());
    }

    /// <summary>桌面：N 个根各占一个虚拟主机。零根才退回 base64 兜底。</summary>
    internal static RecordPhotoServing CreateForDesktopRoots(IReadOnlyList<string> roots)
    {
        var copy = roots is null
            ? Array.Empty<string>()
            : roots.Where(r => !string.IsNullOrWhiteSpace(r)).ToArray();

        if (copy.Length == 0)
        {
            return new RecordPhotoServing
            {
                UsedVirtualHost = false,
                PhotoRoot = null,
                DesktopPhotoRoots = [],
                WebPhotoRoots = [],
                WebEndpointAvailable = false,
                PathTaken = "base64：ResolvePhotoPath 可落到现场记录镜像与 DataDirectory 两个根（或均未解析），按单走内联回退",
            };
        }

        var hosts = string.Join(" | ", copy.Select((r, i) => $"https://{VirtualHostFor(i)} → {r}"));
        return new RecordPhotoServing
        {
            UsedVirtualHost = true,
            PhotoRoot = copy[0],
            DesktopPhotoRoots = copy,
            WebPhotoRoots = [],
            WebEndpointAvailable = false,
            PathTaken = $"virtual-host：{copy.Length} 根 {hosts}",
        };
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
                WebPhotoRoots = [],
                WebEndpointAvailable = false,
                PathTaken = "base64：ResolvePhotoPath 可落到现场记录镜像与 DataDirectory 两个根（或均未解析），按单走内联回退",
            };
        }

        if (string.IsNullOrWhiteSpace(urlPrefix))
            return CreateForDesktopRoots([photoRoot]);

        return CreateForRoots(urlPrefix, [photoRoot]);
    }

    /// <summary>测试接缝（设计/91）：注入已过滤的多根，供 web URL / endpoint。</summary>
    internal static RecordPhotoServing CreateForRoots(string? urlPrefix, IReadOnlyList<string> roots)
    {
        var copy = roots is null || roots.Count == 0
            ? Array.Empty<string>()
            : roots.Where(r => !string.IsNullOrWhiteSpace(r)).ToArray();
        var web = !string.IsNullOrWhiteSpace(urlPrefix) && copy.Length > 0;
        if (!web)
        {
            return new RecordPhotoServing
            {
                UsedVirtualHost = false,
                PhotoRoot = null,
                WebPhotoRoots = copy,
                WebEndpointAvailable = false,
                PathTaken = copy.Length == 0
                    ? "base64：ResolvePhotoPath 可落到现场记录镜像与 DataDirectory 两个根（或均未解析），按单走内联回退"
                    : $"base64：{copy.Length} 根但无 web 前缀，按单走内联回退",
            };
        }

        return new RecordPhotoServing
        {
            UsedVirtualHost = false,
            PhotoRoot = copy.Length == 1 ? copy[0] : null,
            WebPhotoRoots = copy,
            WebUrlPrefix = urlPrefix,
            WebEndpointAvailable = true,
            PathTaken = $"web-endpoint：{copy.Length} 根 {string.Join(" | ", copy)} → {urlPrefix}/{{index}}/<relative>（GET/HEAD，需鉴权）",
        };
    }

    public string? ImgSrc(PhotoViewModel photo)
    {
        if (!photo.Exists || string.IsNullOrEmpty(photo.FullPath)) return null;

        if (UsedVirtualHost && DesktopPhotoRoots.Count > 0)
        {
            var full = Path.GetFullPath(photo.FullPath);
            for (var i = 0; i < DesktopPhotoRoots.Count; i++)
            {
                var root = Path.GetFullPath(DesktopPhotoRoots[i])
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    + Path.DirectorySeparatorChar;
                if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue;
                var relative = full[root.Length..].Replace('\\', '/');
                // 桌面虚拟主机契约逐字兼容（不转义）；web URL 每段分别编码，保留 / 层级。
                return $"https://{VirtualHostFor(i)}/{relative}";
            }
            return null;
        }

        if (WebEndpointAvailable && WebPhotoRoots.Count > 0)
        {
            var full = Path.GetFullPath(photo.FullPath);
            for (var i = 0; i < WebPhotoRoots.Count; i++)
            {
                var root = Path.GetFullPath(WebPhotoRoots[i])
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    + Path.DirectorySeparatorChar;
                if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue;
                var relative = full[root.Length..].Replace('\\', '/');
                return $"{WebUrlPrefix}/{i}/{EscapeSegments(relative)}";
            }
            return null;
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

    /// <summary>CR-095C：两条探针各出一个根，去重后按【固定探针顺序】返回；桌面仍走单根契约。</summary>
    internal static IReadOnlyList<string> GetPhotoRoots() =>
        CollectPhotoRoots(stored => AppEnvironment.ResolvePhotoPath(stored));

    /// <summary>测试接缝：注入 SyncOptions，不改进程级配置。</summary>
    internal static IReadOnlyList<string> GetPhotoRoots(SyncOptions options) =>
        CollectPhotoRoots(stored => AppEnvironment.ResolvePhotoPath(stored, options));

    private static IReadOnlyList<string> CollectPhotoRoots(Func<string, string> resolve)
    {
        var roots = new List<string>(2);
        Add(ProbeRoot(resolve, "b2-root-probe.jpg", up: 1));
        Add(ProbeRoot(resolve, "附件/历史/b2-root-probe.jpg", up: 3));
        return roots;

        void Add(string? root)
        {
            if (string.IsNullOrEmpty(root)) return;
            if (!Directory.Exists(root)) return;
            foreach (var existing in roots)
            {
                if (string.Equals(existing, root, StringComparison.OrdinalIgnoreCase))
                    return;
            }
            roots.Add(root);
        }
    }

    /// <summary>
    /// 用两条探针走现行 <see cref="AppEnvironment.ResolvePhotoPath"/>：普通相对路径 vs 附件/历史。
    /// 两根不同则不能映射单一虚拟主机。
    /// </summary>
    internal static bool TryGetSinglePhotoRoot(out string? root)
    {
        root = null;
        var current = ProbeRoot(AppEnvironment.ResolvePhotoPath, "b2-root-probe.jpg", up: 1);
        var legacy = ProbeRoot(AppEnvironment.ResolvePhotoPath, "附件/历史/b2-root-probe.jpg", up: 3);
        if (current is null && legacy is null) return false;
        if (current is not null && legacy is not null &&
            !string.Equals(current, legacy, StringComparison.OrdinalIgnoreCase))
            return false;
        root = current ?? legacy;
        return root is not null && Directory.Exists(root);
    }

    private static string? ProbeRoot(Func<string, string> resolve, string stored, int up)
    {
        try
        {
            var full = resolve(stored);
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
