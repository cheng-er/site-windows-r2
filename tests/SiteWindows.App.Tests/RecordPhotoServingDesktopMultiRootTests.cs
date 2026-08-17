using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SiteWindows.App.Services;
using SiteWindows.App.Ui;
using SiteWindows.App.ViewModels;

namespace SiteWindows.App.Tests;

/// <summary>
/// 2026-08-17：桌面多根改走"每根一个虚拟主机"。
/// 此前多根一律退回 base64 且只内联前 <see cref="RecordPhotoServing.MaxInlineExisting"/> 张，
/// 而生产恰好是双根——第 25 张起在桌面上是空框，远程端却能看全（CR-095C）。
/// </summary>
[TestClass]
public sealed class RecordPhotoServingDesktopMultiRootTests
{
    [TestMethod]
    public void Desktop_SingleRoot_KeepsPhotosAppUrl_Verbatim()
    {
        WpfTestHost.Run(() =>
        {
            WithResolvedBase(baseDir =>
            {
                WritePng(baseDir, "IMG 0001.png");
                var serving = RecordPhotoServing.CreateForDesktopRoots([baseDir]);

                Assert.IsTrue(serving.UsedVirtualHost);
                Assert.AreEqual(1, serving.DesktopPhotoRoots.Count);
                Assert.AreEqual(
                    "https://photos.app/IMG 0001.png",
                    serving.ImgSrc(PhotoUnder(baseDir, "IMG 0001.png")),
                    "单根契约必须逐字不变（含空格不转义）。");
            });
        });
    }

    [TestMethod]
    public void Desktop_TwoRoots_EachRootGetsItsOwnVirtualHost()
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

                var serving = RecordPhotoServing.CreateForDesktopRoots([root0, root1]);

                Assert.IsTrue(serving.UsedVirtualHost, "多根不得再退回 base64。");
                Assert.IsFalse(serving.WebEndpointAvailable, "桌面工厂不得宣称 web endpoint。");
                Assert.AreEqual(2, serving.DesktopPhotoRoots.Count);

                Assert.AreEqual("https://photos.app/a.png",
                    serving.ImgSrc(PhotoUnder(baseDir, "root0/a.png")));
                Assert.AreEqual("https://photos1.app/b.png",
                    serving.ImgSrc(PhotoUnder(baseDir, "root1/b.png")));
                Assert.IsNull(serving.ImgSrc(PhotoUnder(baseDir, "outside.png")),
                    "两个根都不含的文件必须返回 null。");
            });
        });
    }

    [TestMethod]
    public void Desktop_TwoRoots_NoInlineCap_BeyondTwentyFour()
    {
        WpfTestHost.Run(() =>
        {
            WithResolvedBase(baseDir =>
            {
                var root0 = Path.Combine(baseDir, "many");
                Directory.CreateDirectory(root0);
                var root1 = Path.Combine(baseDir, "other");
                Directory.CreateDirectory(root1);

                const int count = RecordPhotoServing.MaxInlineExisting + 6;
                for (var i = 0; i < count; i++) WritePng(root0, $"p{i:D2}.png");

                var serving = RecordPhotoServing.CreateForDesktopRoots([root0, root1]);
                for (var i = 0; i < count; i++)
                {
                    var src = serving.ImgSrc(PhotoUnder(baseDir, $"many/p{i:D2}.png"));
                    Assert.AreEqual($"https://photos.app/p{i:D2}.png", src,
                        $"第 {i + 1} 张必须仍有 URL；旧实现在第 25 张起返回 null（空框）。");
                }

                Assert.AreEqual(0, serving.CappedExistingCount, "虚拟主机路径不应发生任何内联截断。");
                Assert.AreEqual(0, serving.InlinedCount, "虚拟主机路径不应读文件转 base64。");
            });
        });
    }

    [TestMethod]
    public void Desktop_NoRoot_StillFallsBackToBase64()
    {
        WpfTestHost.Run(() =>
        {
            var serving = RecordPhotoServing.CreateForDesktopRoots([]);
            Assert.IsFalse(serving.UsedVirtualHost);
            Assert.AreEqual(0, serving.DesktopPhotoRoots.Count);
            StringAssert.Contains(serving.PathTaken, "base64");
        });
    }

    [TestMethod]
    public void VirtualHostFor_IsStableAndDistinct()
    {
        Assert.AreEqual("photos.app", RecordPhotoServing.VirtualHostFor(0), "根 0 必须保持既有主机名。");
        Assert.AreEqual("photos1.app", RecordPhotoServing.VirtualHostFor(1));
        Assert.AreEqual("photos2.app", RecordPhotoServing.VirtualHostFor(2));
    }

    private static void WithResolvedBase(Action<string> body)
    {
        var seed = AppEnvironment.ResolvePhotoPath("附件/历史/desktop-multiroot-seed.png");
        var baseDir = Path.Combine(Path.GetDirectoryName(seed)!, "desktop-mr-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(baseDir);
        try { body(baseDir); }
        finally { TryDelete(baseDir); }
    }

    private static PhotoViewModel PhotoUnder(string baseDir, string relative)
    {
        var stored = "附件/历史/" + Path.GetFileName(baseDir) + "/" + relative.Replace('\\', '/');
        return new PhotoViewModel(stored);
    }

    /// <summary>必须是能真解码的 PNG：PhotoViewModel 解码失败会把 Exists 置 false。</summary>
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

    private static void TryDelete(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
