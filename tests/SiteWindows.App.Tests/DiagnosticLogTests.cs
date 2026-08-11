using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SiteWindows.App.Services;

namespace SiteWindows.App.Tests;

[TestClass]
public sealed class DiagnosticLogTests
{
    [TestMethod]
    public void Write_AppendsLineContainingCategoryAndMessage()
    {
        using var workspace = Workspace();
        var log = new DiagnosticLog(workspace.Directory);

        log.Write("reminder", "测试消息");

        var lines = File.ReadAllLines(log.CurrentPath);
        Assert.AreEqual(1, lines.Length);
        StringAssert.Contains(lines[0], "reminder");
        StringAssert.Contains(lines[0], "测试消息");
        StringAssert.Contains(lines[0], " | ");
    }

    [TestMethod]
    public void Write_CreatesDirectoryOnDemand()
    {
        using var workspace = Workspace(createDirectory: false);
        var log = new DiagnosticLog(workspace.Directory);

        log.Write("reminder", "测试消息");

        Assert.IsTrue(Directory.Exists(workspace.Directory));
        Assert.IsTrue(File.Exists(log.CurrentPath));
    }

    [TestMethod]
    public void Write_WhenCapExceeded_RotatesToSingleArchive()
    {
        using var workspace = Workspace();
        var log = new DiagnosticLog(workspace.Directory, maxBytes: 500);

        for (var i = 0; i < 50; i++)
        {
            log.Write("reminder", $"第 {i} 行测试消息");
        }

        Assert.IsTrue(File.Exists(log.CurrentPath));
        Assert.IsTrue(File.Exists(log.ArchivePath));
        Assert.IsFalse(File.Exists(log.ArchivePath + ".2"), "二次轮换必须覆盖旧归档，不得累积 .2。");
        Assert.IsTrue(new FileInfo(log.CurrentPath).Length < 500, "当前文件必须低于上限。");

        var archiveBeforeSecondRotation = File.ReadAllText(log.ArchivePath);
        for (var i = 50; i < 80; i++)
        {
            log.Write("reminder", $"第 {i} 行测试消息");
        }

        Assert.IsFalse(File.Exists(log.ArchivePath + ".2"), "二次轮换必须覆盖旧归档，不得累积 .2。");
        Assert.AreNotEqual(
            archiveBeforeSecondRotation,
            File.ReadAllText(log.ArchivePath),
            "二次轮换必须用更新的内容替换旧归档。");
    }

    [TestMethod]
    public void Write_OnUnusablePath_DoesNotThrow()
    {
        var log = new DiagnosticLog(@"Z:\definitely-not-a-drive\logs");
        log.Write("reminder", "这条会被吞掉");

        using var workspace = Workspace();
        var healthy = new DiagnosticLog(workspace.Directory);
        healthy.Write("reminder", "健康路径");

        Assert.IsTrue(File.Exists(healthy.CurrentPath));
    }

    [TestMethod]
    public async Task Write_FromManyConcurrentWriters_LosesNoLineAndNeverThrows()
    {
        using var workspace = Workspace();
        var log = new DiagnosticLog(workspace.Directory, maxBytes: 100_000_000);
        var failures = 0;

        await Parallel.ForEachAsync(
            Enumerable.Range(0, 8),
            async (writer, _) =>
            {
                for (var i = 0; i < 100; i++)
                {
                    try
                    {
                        log.Write("writer", $"writer-{writer} line-{i}");
                    }
                    catch
                    {
                        Interlocked.Increment(ref failures);
                    }
                }

                await Task.CompletedTask;
            });

        var lines = File.ReadAllLines(log.CurrentPath);
        Assert.AreEqual(800, lines.Length, "并发写入不得丢行。");
        Assert.IsTrue(lines.All(line => line.Contains(" | ")), "行不得被撕裂。");
        Assert.AreEqual(0, failures, "任何一次写入都不得抛异常。");
    }

    [TestMethod]
    public void Default_WritesUnderLocalAppData_NotTheProductionDataDirectory()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        StringAssert.StartsWith(DiagnosticLog.Default.CurrentPath, localAppData);
        Assert.IsFalse(
            DiagnosticLog.Default.CurrentPath.Contains("site-console"),
            "默认日志不得指向生产数据目录。");
    }

    private static TempWorkspace Workspace(bool createDirectory = true)
    {
        var directory = Path.Combine(Path.GetTempPath(), "SiteWindows.App.Tests", Guid.NewGuid().ToString("N"));
        if (createDirectory) Directory.CreateDirectory(directory);
        return new TempWorkspace(directory);
    }

    private sealed class TempWorkspace : IDisposable
    {
        internal TempWorkspace(string directory) => Directory = directory;

        public string Directory { get; }

        public void Dispose()
        {
            if (System.IO.Directory.Exists(Directory))
            {
                System.IO.Directory.Delete(Directory, recursive: true);
            }
        }
    }
}
