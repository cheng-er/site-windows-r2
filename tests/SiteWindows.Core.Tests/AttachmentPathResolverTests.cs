using Microsoft.VisualStudio.TestTools.UnitTesting;
using SiteWindows.Core.Models;

namespace SiteWindows.Core.Tests;

[TestClass]
public sealed class AttachmentPathResolverTests
{
    [TestMethod]
    public void Resolve_PrefersTheSiteRecordMirrorAndReportsExistingFile()
    {
        using var fixture = new TemporaryDirectories();
        var relative = "2026-08-16/原图/record-1/01_photo.jpg";
        var expected = fixture.Write(fixture.Mirror, relative);
        var resolver = new AttachmentPathResolver(new SyncOptions
        {
            SiteRecordDirectory = fixture.Mirror,
            DataDirectory = fixture.Data,
        });

        var resolved = resolver.Resolve(relative);

        Assert.AreEqual(relative, resolved.RelativePath);
        Assert.AreEqual(expected, resolved.LocalPath);
        Assert.AreEqual(AttachmentPathSource.SiteRecordDirectory, resolved.Source);
        Assert.IsTrue(resolved.Exists);
    }

    [TestMethod]
    public void Resolve_LegacyHistoryFallsBackToDataDirectoryOnlyWhenMirrorDoesNotContainIt()
    {
        using var fixture = new TemporaryDirectories();
        const string relative = "附件/历史/legacy/photo.jpg";
        var expected = fixture.Write(fixture.Data, relative);
        var resolver = new AttachmentPathResolver(new SyncOptions
        {
            SiteRecordDirectory = fixture.Mirror,
            DataDirectory = fixture.Data,
        });

        var resolved = resolver.Resolve(relative);

        Assert.AreEqual(expected, resolved.LocalPath);
        Assert.AreEqual(AttachmentPathSource.DataDirectoryLegacyFallback, resolved.Source);
        Assert.IsTrue(resolved.Exists);
    }

    [TestMethod]
    public void Resolve_ReturnsTheMirrorCandidateWhenTheFileIsMissing()
    {
        using var fixture = new TemporaryDirectories();
        const string relative = "2026-08-16/原图/record-1/missing.jpg";
        var resolver = new AttachmentPathResolver(new SyncOptions { SiteRecordDirectory = fixture.Mirror });

        var resolved = resolver.Resolve(relative);

        Assert.AreEqual(Path.Combine(fixture.Mirror, "2026-08-16", "原图", "record-1", "missing.jpg"), resolved.LocalPath);
        Assert.AreEqual(AttachmentPathSource.SiteRecordDirectory, resolved.Source);
        Assert.IsFalse(resolved.Exists, "A missing mirror file remains displayable as missing instead of being silently redirected to the DB folder.");
    }

    [DataTestMethod]
    [DataRow("../escape.jpg")]
    [DataRow("C:\\secret.jpg")]
    [DataRow("/absolute/photo.jpg")]
    public void Resolve_RejectsTraversalAndAbsolutePaths(string relative)
    {
        using var fixture = new TemporaryDirectories();
        var resolver = new AttachmentPathResolver(new SyncOptions { SiteRecordDirectory = fixture.Mirror });

        Assert.ThrowsException<ArgumentException>(() => resolver.Resolve(relative));
    }

    private sealed class TemporaryDirectories : IDisposable
    {
        private readonly string root = Path.Combine(Path.GetTempPath(), "SiteWindows.Core.Tests", Guid.NewGuid().ToString("N"));

        public TemporaryDirectories()
        {
            Mirror = Path.Combine(root, "mirror");
            Data = Path.Combine(root, "data");
            Directory.CreateDirectory(Mirror);
            Directory.CreateDirectory(Data);
        }

        public string Mirror { get; }
        public string Data { get; }

        public string Write(string rootDirectory, string relative)
        {
            var full = Path.Combine(rootDirectory, relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, "fixture");
            return full;
        }

        public void Dispose()
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }
}
