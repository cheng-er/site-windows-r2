using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SiteWindows.App.Services;
using SiteWindows.App.Ui;
using SiteWindows.App.ViewModels;
using SiteWindows.Core.Models;

namespace SiteWindows.App.Tests;

/// <summary>
/// CR-095C: multi-root probe, dedup, ImgSrc index. Temp dirs created and deleted here.
/// </summary>
[TestClass]
public sealed class RecordPhotoServingMultiRootTests
{
    [TestMethod]
    public void GetPhotoRoots_TwoExistingDirectories_ReturnsProbeOrder()
    {
        WithTwoDirs((site, data) =>
        {
            var roots = RecordPhotoServing.GetPhotoRoots(new SyncOptions
            {
                SiteRecordDirectory = site,
                DataDirectory = data,
            });
            Assert.AreEqual(2, roots.Count);
            Assert.AreEqual(Path.GetFullPath(site), roots[0], "[0] must be ordinary relative-path probe root");
            Assert.AreEqual(Path.GetFullPath(data), roots[1], "[1] must be attachment/history probe root");
        });
    }

    [TestMethod]
    public void GetPhotoRoots_SameDirectory_DedupsToOneKeepingFirst()
    {
        var dir = Path.Combine(Path.GetTempPath(), "cr095c-same-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var roots = RecordPhotoServing.GetPhotoRoots(new SyncOptions
            {
                SiteRecordDirectory = dir,
                DataDirectory = dir,
            });
            Assert.AreEqual(1, roots.Count);
            Assert.AreEqual(Path.GetFullPath(dir), roots[0]);
        }
        finally
        {
            TryDelete(dir);
        }
    }

    [TestMethod]
    public void GetPhotoRoots_OneMissing_ReturnsOnlyExisting()
    {
        var site = Path.Combine(Path.GetTempPath(), "cr095c-one-" + Guid.NewGuid().ToString("N"));
        var missing = Path.Combine(Path.GetTempPath(), "cr095c-missing-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(site);
        try
        {
            Assert.IsFalse(Directory.Exists(missing));
            var roots = RecordPhotoServing.GetPhotoRoots(new SyncOptions
            {
                SiteRecordDirectory = site,
                DataDirectory = missing,
            });
            Assert.AreEqual(1, roots.Count);
            Assert.AreEqual(Path.GetFullPath(site), roots[0]);
        }
        finally
        {
            TryDelete(site);
        }
    }

    [TestMethod]
    public void GetPhotoRoots_NoneExist_ReturnsEmptyAndWebEndpointUnavailable()
    {
        var site = Path.Combine(Path.GetTempPath(), "cr095c-none-a-" + Guid.NewGuid().ToString("N"));
        var data = Path.Combine(Path.GetTempPath(), "cr095c-none-b-" + Guid.NewGuid().ToString("N"));
        Assert.IsFalse(Directory.Exists(site));
        Assert.IsFalse(Directory.Exists(data));
        var roots = RecordPhotoServing.GetPhotoRoots(new SyncOptions
        {
            SiteRecordDirectory = site,
            DataDirectory = data,
        });
        Assert.AreEqual(0, roots.Count);
        var serving = RecordPhotoServing.CreateForRoots("/photos", roots);
        Assert.IsFalse(serving.WebEndpointAvailable);
        Assert.AreEqual(0, serving.WebPhotoRoots.Count);
    }

    [TestMethod]
    public void ImgSrc_Web_UsesRootIndexForContainingRoot()
    {
        WpfTestHost.Run(() =>
        {
            WithResolvedBase(baseDir =>
            {
                var root0 = Path.Combine(baseDir, "root0");
                var root1 = Path.Combine(baseDir, "root1");
                Directory.CreateDirectory(root0);
                Directory.CreateDirectory(root1);
                WritePng(root0, "a.png");
                WritePng(root1, "b.png");
                WritePng(baseDir, "outside.png");

                var serving = RecordPhotoServing.CreateForRoots("/photos", [root0, root1]);
                Assert.IsTrue(serving.WebEndpointAvailable);
                Assert.AreEqual(2, serving.WebPhotoRoots.Count);

                var photo0 = PhotoUnder(baseDir, "root0/a.png");
                var photo1 = PhotoUnder(baseDir, "root1/b.png");
                var outside = PhotoUnder(baseDir, "outside.png");
                Assert.IsTrue(photo0.Exists);
                Assert.IsTrue(photo1.Exists);
                Assert.IsTrue(outside.Exists);

                Assert.AreEqual("/photos/0/a.png", serving.ImgSrc(photo0));
                Assert.AreEqual("/photos/1/b.png", serving.ImgSrc(photo1));
                Assert.IsNull(serving.ImgSrc(outside), "file in neither root must be null");
            });
        });
    }

    [TestMethod]
    public void ImgSrc_Desktop_CreateForRoot_UnchangedPhotosAppUrl()
    {
        WpfTestHost.Run(() =>
        {
            WithResolvedBase(baseDir =>
            {
                WritePng(baseDir, "IMG 0001.png");
                var photo = PhotoUnder(baseDir, "IMG 0001.png");
                Assert.IsTrue(photo.Exists);
                var serving = RecordPhotoServing.CreateForRoot(urlPrefix: null, photoRoot: baseDir);
                Assert.IsTrue(serving.UsedVirtualHost);
                Assert.IsFalse(serving.WebEndpointAvailable);
                Assert.AreEqual("https://photos.app/IMG 0001.png", serving.ImgSrc(photo));
            });
        });
    }

    private static void WithTwoDirs(Action<string, string> body)
    {
        var site = Path.Combine(Path.GetTempPath(), "cr095c-site-" + Guid.NewGuid().ToString("N"));
        var data = Path.Combine(Path.GetTempPath(), "cr095c-data-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(site);
        Directory.CreateDirectory(data);
        try { body(site, data); }
        finally
        {
            TryDelete(site);
            TryDelete(data);
        }
    }

    private static void WithResolvedBase(Action<string> body)
    {
        var seed = AppEnvironment.ResolvePhotoPath("\u9644\u4ef6/\u5386\u53f2/cr095c-base-seed.png");
        var baseDir = Path.Combine(Path.GetDirectoryName(seed)!, "cr095c-serving-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(baseDir);
        try { body(baseDir); }
        finally { TryDelete(baseDir); }
    }

    private static PhotoViewModel PhotoUnder(string baseDir, string relative)
    {
        var stored = "\u9644\u4ef6/\u5386\u53f2/" + Path.GetFileName(baseDir) + "/" + relative.Replace('\\', '/');
        return new PhotoViewModel(stored);
    }

    private static void WritePng(string directory, string relative)
    {
        var path = Path.Combine(directory, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var bitmap = new WriteableBitmap(1, 1, 96, 96, PixelFormats.Pbgra32, null);
        bitmap.WritePixels(new System.Windows.Int32Rect(0, 0, 1, 1), new byte[] { 0x10, 0x82, 0xF0, 0xFF }, 4, 0);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }

    private static void TryDelete(string path)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); return; }
            catch (IOException) { Thread.Sleep(50); }
            catch (UnauthorizedAccessException) { Thread.Sleep(50); }
        }
    }
}