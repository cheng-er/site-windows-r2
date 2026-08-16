using System.IO;

namespace SiteWindows.App.Services;

/// <summary>
/// 设计/88 §4.1：/photos 请求路径的唯一安全边界。固定顺序：根存在 →
/// 相对段无 ./.. /rooted/NUL → GetFullPath 后带尾分隔符包含判断 →
/// 现存普通文件（非目录、非最终 reparse point）→ 扩展名白名单固定 MIME。
/// 任何失败一律 false，不抛异常、不在返回值外泄露物理路径；
/// 不再调用 AppEnvironment.ResolvePhotoPath 重新解释 URL。
/// </summary>
public static class PhotoRequestPathPolicy
{
    public static bool TryResolveExistingImage(
        string root,
        string? relative,
        out string fullPath,
        out string contentType)
    {
        fullPath = "";
        contentType = "";
        try
        {
            if (string.IsNullOrWhiteSpace(root)) return false;
            var rootFull = Path.GetFullPath(root)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            if (!Directory.Exists(rootFull)) return false;

            if (string.IsNullOrWhiteSpace(relative) || relative.Contains('\0')) return false;
            if (Path.IsPathRooted(relative)) return false;
            var segments = relative.Split(
                [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length == 0) return false;
            foreach (var segment in segments)
            {
                if (segment is "." or "..") return false;
            }

            var candidate = Path.GetFullPath(Path.Combine(rootFull, relative));
            // 必须带尾分隔符比较：裸前缀会把 <root>-evil 相邻目录误判为根内。
            if (!candidate.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase)) return false;

            var info = new FileInfo(candidate);
            if (!info.Exists) return false;
            var attributes = info.Attributes;
            if (attributes.HasFlag(FileAttributes.ReparsePoint)) return false;

            if (!TryMapContentType(info.Extension, out contentType)) return false;
            fullPath = candidate;
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (NotSupportedException)
        {
            return false;
        }
        catch (PathTooLongException)
        {
            return false;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>仅 §一 白名单六扩展；目录 / 缺失 / 根外已在前序步骤拒绝。</summary>
    private static bool TryMapContentType(string extension, out string contentType) =>
        (contentType = extension.ToLowerInvariant() switch
        {
            ".jpg" or ".jpeg" => "image/jpeg",
            ".png" => "image/png",
            ".gif" => "image/gif",
            ".webp" => "image/webp",
            ".bmp" => "image/bmp",
            _ => "",
        }).Length > 0;
}
