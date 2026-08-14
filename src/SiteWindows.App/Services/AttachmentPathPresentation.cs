using SiteWindows.Core;
using SiteWindows.Core.Models;

namespace SiteWindows.App.Services;

/// <summary>
/// Thin App seam over Core's attachment resolver.  It is intentionally independent of the
/// process-wide AppEnvironment so path behavior can be verified without initializing database
/// command-line defaults.
/// </summary>
public static class AttachmentPathPresentation
{
    public static string Resolve(string stored, SyncOptions options) =>
        new AttachmentPathResolver(options).Resolve(stored).LocalPath;
}
