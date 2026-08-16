using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SiteWindows.App.Services;
using SiteWindows.App.Ui;
using SiteWindows.App.ViewModels;

namespace SiteWindows.App.Tests;

/// <summary>
/// 设计/88 §3.2：桌面 photos.app 零回归 + web /photos URL 契约 4 条。
/// 经 internal factory 注入「已决定的根」，不新增测试后门环境变量；
/// 照片文件落在现行 附件/历史 旧路径解析可达的临时目录内，真实解码（STA）。
/// </summary>
[TestClass]
public sealed class RecordPhotoServingWebTests
{
    private string _base = "";

    [TestInitialize]
    public void CreateBaseDir()
    {
        // 从现行解析器推导 附件/历史 的实际落点，保证与 PhotoViewModel 同一坐标系。
        var seed = AppEnvironment.ResolvePhotoPath("附件/历史/cr095a-base-seed.png");
        _base = Path.Combine(Path.GetDirectoryName(seed)!, "cr095a-serving-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_base);
    }

    [TestCleanup]
    public void DeleteBaseDir()
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try { Directory.Delete(_base, recursive: true); return; }
            catch (IOException) { Thread.Sleep(50); }
            catch (UnauthorizedAccessException) { Thread.Sleep(50); }
        }
    }

    private string RelativeOf(string fileName) => "附件/历史/" + Path.GetFileName(_base) + "/" + fileName;

    /// <summary>在 STA 线程写一个可解码的 1×1 PNG 并构造真实 PhotoViewModel。</summary>
    private PhotoViewModel CreatePhoto(string fileName) =>
        new(RelativeOf(fileName));

    private void WritePng(string fileName)
    {
        var path = Path.Combine(_base, fileName.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var bitmap = new WriteableBitmap(1, 1, 96, 96, PixelFormats.Pbgra32, null);
        bitmap.WritePixels(new System.Windows.Int32Rect(0, 0, 1, 1), new byte[] { 0x10, 0x82, 0xF0, 0xFF }, 4, 0);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }

    [TestMethod]
    public void DesktopFactory_KeepsPhotosAppVirtualHostUrl()
    {
        WpfTestHost.Run(() =>
        {
            WritePng("IMG 0001.png");
            var photo = CreatePhoto("IMG 0001.png");
            Assert.IsTrue(photo.Exists, "前置：照片应真实存在");

            var serving = RecordPhotoServing.CreateForRoot(urlPrefix: null, photoRoot: _base);
            Assert.IsTrue(serving.UsedVirtualHost);
            Assert.IsFalse(serving.WebEndpointAvailable);

            // 桌面 URL 契约逐字兼容：不做分段转义，空格保持原样。
            Assert.AreEqual("https://photos.app/IMG 0001.png", serving.ImgSrc(photo));
        });
    }

    [TestMethod]
    public void WebFactory_UsesRelativePhotosPrefixAndEscapesEachSegment()
    {
        WpfTestHost.Run(() =>
        {
            WritePng("图 1#甲.png");
            WritePng("a b/c d.png");

            var serving = RecordPhotoServing.CreateForRoot("/photos", _base);
            Assert.IsFalse(serving.UsedVirtualHost, "web 工厂不得占用虚拟主机");
            Assert.IsTrue(serving.WebEndpointAvailable);

            Assert.AreEqual("/photos/0/%E5%9B%BE%201%23%E7%94%B2.png", serving.ImgSrc(CreatePhoto("图 1#甲.png")));
            // 分段编码但保留 / 层级。
            Assert.AreEqual("/photos/0/a%20b/c%20d.png", serving.ImgSrc(CreatePhoto("a b/c d.png")));
        });
    }

    [TestMethod]
    public void WebSource_RejectsFullPathOutsidePhotoRoot()
    {
        WpfTestHost.Run(() =>
        {
            var otherRoot = Path.Combine(_base, "other-root");
            Directory.CreateDirectory(otherRoot);
            WritePng("outside.png");

            var serving = RecordPhotoServing.CreateForRoot("/photos", otherRoot);
            Assert.IsTrue(serving.WebEndpointAvailable);
            Assert.IsNull(serving.ImgSrc(CreatePhoto("outside.png")),
                "根外 FullPath 必须返回 null，不得拼出 URL");
        });
    }

    [TestMethod]
    public void NoUniqueRoot_KeepsExistingBase64FallbackAndDoesNotAdvertiseEndpoint()
    {
        WpfTestHost.Run(() =>
        {
            WritePng("fallback.png");
            var photo = CreatePhoto("fallback.png");
            Assert.IsTrue(photo.Exists, "前置：照片应真实存在");

            var serving = RecordPhotoServing.CreateForRoot("/photos", photoRoot: null);
            Assert.IsFalse(serving.UsedVirtualHost);
            Assert.IsFalse(serving.WebEndpointAvailable);
            Assert.IsNull(serving.PhotoRoot);

            var src = serving.ImgSrc(photo);
            Assert.IsNotNull(src, "现存照片仍应走 base64 内联回退");
            StringAssert.StartsWith(src, "data:image/png;base64,");
            Assert.IsFalse(src.StartsWith("/photos"), "无根不得宣传 web endpoint URL");
            Assert.AreEqual(1, serving.InlinedCount);
        });
    }
}
