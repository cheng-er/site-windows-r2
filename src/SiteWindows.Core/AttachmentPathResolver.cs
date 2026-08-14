using SiteWindows.Core.Models;

namespace SiteWindows.Core;

/// <summary>
/// Resolves the shared relative attachment namespace onto a local cloud-mirror path without
/// coupling Core to the WPF environment.  A result is returned even when the file is absent so a
/// caller can render a deliberate missing-state instead of pretending the DB directory owns the
/// current photo.
/// </summary>
public sealed class AttachmentPathResolver
{
    private readonly SyncOptions _options;

    public AttachmentPathResolver(SyncOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
    }

    public AttachmentPathResolution Resolve(string storedRelativePath)
    {
        var relative = NormalizeRelativePath(storedRelativePath);
        var mirrorCandidate = TryCombine(_options.SiteRecordDirectory, relative);
        if (mirrorCandidate is not null)
        {
            if (File.Exists(mirrorCandidate))
            {
                return new AttachmentPathResolution(
                    relative,
                    mirrorCandidate,
                    AttachmentPathSource.SiteRecordDirectory,
                    Exists: true);
            }

            if (!IsLegacyHistoryPath(relative) || string.IsNullOrWhiteSpace(_options.DataDirectory))
            {
                return new AttachmentPathResolution(
                    relative,
                    mirrorCandidate,
                    AttachmentPathSource.SiteRecordDirectory,
                    Exists: false);
            }
        }

        if (IsLegacyHistoryPath(relative))
        {
            var legacyCandidate = TryCombine(_options.DataDirectory, relative);
            if (legacyCandidate is not null)
            {
                return new AttachmentPathResolution(
                    relative,
                    legacyCandidate,
                    AttachmentPathSource.DataDirectoryLegacyFallback,
                    File.Exists(legacyCandidate));
            }
        }

        throw new InvalidOperationException("未配置现场记录云盘镜像目录，无法解析当前附件路径。");
    }

    private static string NormalizeRelativePath(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException("附件路径不能为空。", nameof(value));
        }

        var normalized = value.Trim().Replace('\\', '/');
        if (normalized.StartsWith("/", StringComparison.Ordinal)
            || Path.IsPathRooted(normalized)
            || Uri.TryCreate(normalized, UriKind.Absolute, out _))
        {
            throw new ArgumentException("附件必须使用安全相对路径。", nameof(value));
        }

        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0
            || segments.Any(segment => string.IsNullOrWhiteSpace(segment) || segment is "." or ".."))
        {
            throw new ArgumentException("附件必须使用安全相对路径。", nameof(value));
        }

        return string.Join('/', segments);
    }

    private static string? TryCombine(string root, string relative)
    {
        if (string.IsNullOrWhiteSpace(root))
        {
            return null;
        }

        var rootFull = Path.GetFullPath(root);
        var candidate = Path.GetFullPath(Path.Combine(
            rootFull,
            relative.Replace('/', Path.DirectorySeparatorChar)));
        var rootWithSeparator = rootFull.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        if (!candidate.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("附件路径越过了解析根目录。", nameof(relative));
        }

        return candidate;
    }

    private static bool IsLegacyHistoryPath(string relative) =>
        relative.StartsWith("附件/历史/", StringComparison.Ordinal);
}

public enum AttachmentPathSource
{
    SiteRecordDirectory,
    DataDirectoryLegacyFallback,
}

public sealed record AttachmentPathResolution(
    string RelativePath,
    string LocalPath,
    AttachmentPathSource Source,
    bool Exists);
