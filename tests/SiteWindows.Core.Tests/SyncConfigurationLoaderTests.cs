using System.Text;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SiteWindows.Core.Internal;
using SiteWindows.Core.Models;

namespace SiteWindows.Core.Tests;

[TestClass]
public sealed class SyncConfigurationLoaderTests
{
    [TestMethod]
    public void Load_WhenConfigFileMissing_ThrowsSyncConfigurationException()
    {
        using var workspace = TempWorkspace.Create();
        var configPath = Path.Combine(workspace.Directory, "missing.json");

        var exception = Assert.ThrowsException<SyncConfigurationException>(
            () => SyncConfigurationLoader.Load(configPath, workspace.Directory));

        Assert.AreEqual(typeof(SyncConfigurationException), exception.GetType());
        StringAssert.Contains(exception.Message, configPath);
    }

    [TestMethod]
    public void Load_WhenDirectoryMissing_ThrowsSyncConfigurationException()
    {
        using var workspace = TempWorkspace.Create();
        var configPath = Path.Combine(workspace.Directory, "no-such-dir", "config.json");

        var exception = Assert.ThrowsException<SyncConfigurationException>(
            () => SyncConfigurationLoader.Load(configPath, workspace.Directory));

        Assert.AreEqual(typeof(SyncConfigurationException), exception.GetType());
    }

    [TestMethod]
    public void Load_WhenJsonIsMalformed_ThrowsSyncConfigurationExceptionWithInnerException()
    {
        using var workspace = TempWorkspace.Create();
        var configPath = Path.Combine(workspace.Directory, "config.json");
        File.WriteAllText(configPath, "{ not json", Encoding.UTF8);

        var exception = Assert.ThrowsException<SyncConfigurationException>(
            () => SyncConfigurationLoader.Load(configPath, workspace.Directory));

        Assert.IsInstanceOfType<JsonException>(exception.InnerException);
        StringAssert.Contains(exception.Message, configPath);
    }

    [TestMethod]
    public void Load_WhenRootIsNotAnObject_StillThrowsInvalidOperation()
    {
        using var workspace = TempWorkspace.Create();
        var configPath = Path.Combine(workspace.Directory, "config.json");
        File.WriteAllText(configPath, "[]", Encoding.UTF8);

        var exception = Assert.ThrowsException<InvalidOperationException>(
            () => SyncConfigurationLoader.Load(configPath, workspace.Directory));

        Assert.AreEqual("同步配置格式无效。", exception.Message);
    }

    [TestMethod]
    public void Load_WhenConfigIsValid_ReturnsConfiguredService()
    {
        using var workspace = TempWorkspace.Create();
        var configPath = Path.Combine(workspace.Directory, "config.json");
        File.WriteAllText(configPath, """{"site_record_dir":"records","data_dir":"data"}""", Encoding.UTF8);

        var service = SyncConfigurationLoader.Load(configPath, workspace.Directory);

        Assert.IsNotNull(service);
        Assert.IsFalse(string.IsNullOrWhiteSpace(service.Options.DataDirectory));
    }

    private sealed class TempWorkspace : IDisposable
    {
        private TempWorkspace(string directory) => Directory = directory;

        public string Directory { get; }

        public static TempWorkspace Create()
        {
            var directory = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "SiteWindows.Core.Tests",
                "SyncConfig",
                Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(directory);
            return new TempWorkspace(directory);
        }

        public void Dispose()
        {
            if (System.IO.Directory.Exists(Directory))
            {
                System.IO.Directory.Delete(Directory, recursive: true);
            }
        }
    }
}
