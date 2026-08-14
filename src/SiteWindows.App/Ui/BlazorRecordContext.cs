using System.IO;
using SiteWindows.App.Services;
using SiteWindows.App.ViewModels;

namespace SiteWindows.App.Ui;

/// <summary>B2：把主窗创建的活 TimeStreamViewModel 交给 Blazor 组件（同进程直引，无桥）。</summary>
public sealed class BlazorRecordContext
{
    public TimeStreamViewModel? Stream { get; set; }
    public RecordPhotoServing Photos { get; set; } = new();
}

/// <summary>
/// 设计/49 §3：单根则映射 photos.app；多根则不映射，Exists 的前
/// <see cref="MaxInlineExisting"/> 张读文件转 base64 data URI。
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
    public int InlinedCount => _inlined;
    public int CappedExistingCount { get; private set; }

    public static RecordPhotoServing Create()
    {
        if (!TryGetSinglePhotoRoot(out var root) || string.IsNullOrEmpty(root))
        {
            return new RecordPhotoServing
            {
                UsedVirtualHost = false,
                PhotoRoot = null,
                PathTaken = "base64：ResolvePhotoPath 可落到现场记录镜像与 DataDirectory 两个根（或均未解析），按单走内联回退",
            };
        }

        return new RecordPhotoServing
        {
            UsedVirtualHost = true,
            PhotoRoot = root,
            PathTaken = $"virtual-host：唯一根 {root} → https://{VirtualHost}/<relative>",
        };
    }

    public string? ImgSrc(PhotoViewModel photo)
    {
        if (!photo.Exists || string.IsNullOrEmpty(photo.FullPath)) return null;

        if (UsedVirtualHost && PhotoRoot is not null)
        {
            var full = Path.GetFullPath(photo.FullPath);
            var root = Path.GetFullPath(PhotoRoot)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return null;
            var relative = full[root.Length..].Replace('\\', '/');
            return $"https://{VirtualHost}/{relative}";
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
