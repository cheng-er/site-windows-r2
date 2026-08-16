using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SiteWindows.App.Services;

namespace SiteWindows.App.Tests;

/// <summary>
/// 设计/88 §3.1：/photos 路径安全边界 9 条。全部使用测试专属临时目录与小字节文件，
/// 不读取真实照片、生产配置或数据库；清理只删本测试创建的绝对目录。
/// </summary>
[TestClass]
public sealed class PhotoRequestPathPolicyTests
{
    private static readonly byte[] Payload = [0x89, 0x50, 0x4E, 0x47, 0x01, 0x02];

    private string _root = "";

    [TestInitialize]
    public void CreateRootDir()
    {
        _root = Path.Combine(Path.GetTempPath(), "cr095a-policy-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    [TestCleanup]
    public void DeleteRootDir()
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try { Directory.Delete(_root, recursive: true); return; }
            catch (IOException) { Thread.Sleep(50); }
            catch (UnauthorizedAccessException) { Thread.Sleep(50); }
        }
    }

    private string WriteFile(string relative)
    {
        var path = Path.Combine(_root, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, Payload);
        return path;
    }

    /// <summary>拒绝类用例的阳性对照：先证明根内普通图片能解析，避免环境问题伪装成安全拒绝。</summary>
    private void AssertBaselineAccepts(string relative)
    {
        WriteFile(relative);
        Assert.IsTrue(
            PhotoRequestPathPolicy.TryResolveExistingImage(_root, relative, out _, out var mime),
            $"对照用例 {relative} 应当被接受");
        Assert.AreEqual("image/jpeg", mime);
    }

    [TestMethod]
    public void ValidNestedJpeg_ResolvesInsideRootWithExpectedMime()
    {
        var expected = WriteFile("2026/08 现场/IMG_0001.jpg");

        Assert.IsTrue(PhotoRequestPathPolicy.TryResolveExistingImage(
            _root, "2026/08 现场/IMG_0001.jpg", out var fullPath, out var contentType));
        Assert.AreEqual(Path.GetFullPath(expected), fullPath);
        Assert.IsTrue(fullPath.StartsWith(
            Path.GetFullPath(_root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase));
        Assert.AreEqual("image/jpeg", contentType);
    }

    [TestMethod]
    public void SupportedImageExtensions_MapToFixedMimeTypes()
    {
        var cases = new (string Relative, string Mime)[]
        {
            ("a.jpg", "image/jpeg"),
            ("a.jpeg", "image/jpeg"),
            ("a.png", "image/png"),
            ("a.gif", "image/gif"),
            ("a.webp", "image/webp"),
            ("a.bmp", "image/bmp"),
            ("大写.JPG", "image/jpeg"),
        };
        foreach (var (relative, mime) in cases)
        {
            WriteFile(relative);
            Assert.IsTrue(
                PhotoRequestPathPolicy.TryResolveExistingImage(_root, relative, out _, out var contentType),
                $"{relative} 应被接受");
            Assert.AreEqual(mime, contentType, $"{relative} MIME 固定映射");
        }
    }

    [TestMethod]
    public void EmptyRelativePath_IsRejected()
    {
        AssertBaselineAccepts("ok.jpg");

        Assert.IsFalse(PhotoRequestPathPolicy.TryResolveExistingImage(_root, null, out _, out _));
        Assert.IsFalse(PhotoRequestPathPolicy.TryResolveExistingImage(_root, "", out _, out _));
        Assert.IsFalse(PhotoRequestPathPolicy.TryResolveExistingImage(_root, "   ", out _, out _));
        Assert.IsFalse(PhotoRequestPathPolicy.TryResolveExistingImage(_root, "///", out _, out _));
    }

    [TestMethod]
    public void RootedPath_IsRejected()
    {
        AssertBaselineAccepts("ok.jpg");

        Assert.IsFalse(PhotoRequestPathPolicy.TryResolveExistingImage(
            _root, Path.Combine(_root, "a.jpg"), out _, out _));
        Assert.IsFalse(PhotoRequestPathPolicy.TryResolveExistingImage(_root, "/a.jpg", out _, out _));
        Assert.IsFalse(PhotoRequestPathPolicy.TryResolveExistingImage(_root, "\\a.jpg", out _, out _));
        Assert.IsFalse(PhotoRequestPathPolicy.TryResolveExistingImage(
            _root, Path.GetPathRoot(_root) + "a.jpg", out _, out _));
    }

    [TestMethod]
    public void ForwardSlashParentTraversal_IsRejected()
    {
        AssertBaselineAccepts("ok.jpg");
        WriteFile("sub/inside.jpg");

        Assert.IsFalse(PhotoRequestPathPolicy.TryResolveExistingImage(_root, "../ok.jpg", out _, out _));
        Assert.IsFalse(PhotoRequestPathPolicy.TryResolveExistingImage(_root, "sub/../ok.jpg", out _, out _));
        Assert.IsFalse(PhotoRequestPathPolicy.TryResolveExistingImage(_root, "a/../../ok.jpg", out _, out _));
        Assert.IsFalse(PhotoRequestPathPolicy.TryResolveExistingImage(_root, "./ok.jpg", out _, out _));
        Assert.IsFalse(PhotoRequestPathPolicy.TryResolveExistingImage(_root, "sub/.", out _, out _));
    }

    [TestMethod]
    public void BackslashParentTraversal_IsRejected()
    {
        AssertBaselineAccepts("ok.jpg");
        WriteFile("sub/inside.jpg");

        Assert.IsFalse(PhotoRequestPathPolicy.TryResolveExistingImage(_root, "..\\ok.jpg", out _, out _));
        Assert.IsFalse(PhotoRequestPathPolicy.TryResolveExistingImage(_root, "sub\\..\\ok.jpg", out _, out _));
        Assert.IsFalse(PhotoRequestPathPolicy.TryResolveExistingImage(_root, ".\\ok.jpg", out _, out _));
    }

    [TestMethod]
    public void SiblingPrefixCollision_IsRejected()
    {
        // 根 <base>\<id>，相邻前缀目录 <base>\<id>-evil：解析结果落在裸前缀相同、
        // 实则根外的目录。段过滤与带尾分隔符的包含判断任一层都必须拒绝。
        AssertBaselineAccepts("ok.jpg");
        var baseDir = Path.GetDirectoryName(Path.GetFullPath(_root))!;
        var rootName = Path.GetFileName(Path.GetFullPath(_root));
        var sibling = Path.Combine(baseDir, rootName + "-evil");
        Directory.CreateDirectory(sibling);
        try
        {
            File.WriteAllBytes(Path.Combine(sibling, "evil.jpg"), Payload);

            Assert.IsFalse(PhotoRequestPathPolicy.TryResolveExistingImage(
                _root, "../" + rootName + "-evil/evil.jpg", out _, out _));
            Assert.IsFalse(PhotoRequestPathPolicy.TryResolveExistingImage(
                _root, "..\\" + rootName + "-evil\\evil.jpg", out _, out _));
        }
        finally
        {
            try { Directory.Delete(sibling, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    [TestMethod]
    public void MissingOrDirectoryPath_IsRejected()
    {
        AssertBaselineAccepts("ok.jpg");
        WriteFile("sub/inside.jpg");

        Assert.IsFalse(PhotoRequestPathPolicy.TryResolveExistingImage(_root, "missing.jpg", out _, out _));
        Assert.IsFalse(PhotoRequestPathPolicy.TryResolveExistingImage(_root, "sub", out _, out _));
        Assert.IsFalse(PhotoRequestPathPolicy.TryResolveExistingImage(_root, "sub/", out _, out _));

        var missingRoot = Path.Combine(Path.GetTempPath(), "cr095a-policy-missing-" + Guid.NewGuid().ToString("N"));
        Assert.IsFalse(PhotoRequestPathPolicy.TryResolveExistingImage(missingRoot, "ok.jpg", out _, out _));
    }

    [TestMethod]
    public void NonImageOrReparsePointFile_IsRejected()
    {
        AssertBaselineAccepts("ok.jpg");
        WriteFile("note.txt");
        WriteFile("noext");
        WriteFile("vector.svg");
        WriteFile("a.jpg.txt");

        Assert.IsFalse(PhotoRequestPathPolicy.TryResolveExistingImage(_root, "note.txt", out _, out _));
        Assert.IsFalse(PhotoRequestPathPolicy.TryResolveExistingImage(_root, "noext", out _, out _));
        Assert.IsFalse(PhotoRequestPathPolicy.TryResolveExistingImage(_root, "vector.svg", out _, out _));
        Assert.IsFalse(PhotoRequestPathPolicy.TryResolveExistingImage(_root, "a.jpg.txt", out _, out _));

        // 最终 reparse point：根内符号链接指向根外真实图片也必须拒绝；
        // 平台拒绝创建符号链接（无特权）时该项无法落地，仅验证创建失败本身。
        var outside = Path.Combine(Path.GetTempPath(), "cr095a-outside-" + Guid.NewGuid().ToString("N") + ".jpg");
        File.WriteAllBytes(outside, Payload);
        var link = Path.Combine(_root, "link.jpg");
        try
        {
            File.CreateSymbolicLink(link, outside);
            Assert.IsFalse(PhotoRequestPathPolicy.TryResolveExistingImage(_root, "link.jpg", out _, out _),
                "符号链接文件不得作为普通图片放行");
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
        finally
        {
            try { if (File.Exists(link)) File.Delete(link); } catch (IOException) { }
            try { File.Delete(outside); } catch (IOException) { }
        }
    }
}
