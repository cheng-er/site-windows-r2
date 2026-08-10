using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SiteWindows.App.Services;

namespace SiteWindows.App.Tests;

/// <summary>
/// M5-2：WebDAV 配置保存回归。
/// 夹具一律用**真实形态**的 config.json（已有 webdav 节 + 额外键），不许用空文件或不存在路径——
/// 正是"用空配置当夹具"让 `new JsonObject(oldWebdav)` 的重新挂载缺陷漏到了生产现场。
/// </summary>
[TestClass]
public sealed class SyncConfigServiceTests
{
    private string _path = "";

    [TestInitialize]
    public void Setup() =>
        _path = Path.Combine(Path.GetTempPath(), $"sync-config-{Guid.NewGuid():N}.json");

    [TestCleanup]
    public void Cleanup()
    {
        if (File.Exists(_path)) File.Delete(_path);
    }

    /// <summary>生产 config.json 的真实形态：webdav 节 6 个子键，三项凭据为空，另有路径键。</summary>
    private void WriteProductionShapedConfig(
        string url = "",
        string username = "",
        string password = "",
        bool enabled = false)
    {
        var root = new JsonObject
        {
            ["vault_dir"] = "E:/程环宇/Obsidian",
            ["site_record_dir"] = "D:/site-record",
            ["data_dir"] = "D:/CCSwitch/claude/site-console/data",
            ["port"] = 8765,
            ["listen_host"] = "127.0.0.1",
            ["webdav"] = new JsonObject
            {
                ["enabled"] = enabled,
                ["url"] = url,
                ["username"] = username,
                ["password"] = password,
                ["downlink_path"] = "工地记录/待办/下行.json",
                ["mobile_path"] = "工地记录/待办/上行.json",
            },
            ["ai"] = new JsonObject { ["model"] = "deepseek-chat" },
        };
        File.WriteAllText(_path, root.ToJsonString(), new UTF8Encoding(false));
    }

    private JsonObject ReadBack()
    {
        var parsed = JsonNode.Parse(File.ReadAllText(_path, Encoding.UTF8)) as JsonObject;
        Assert.IsNotNull(parsed);
        return parsed!;
    }

    [TestMethod]
    public void Save_WhenWebdavSectionAlreadyExists_DoesNotThrowAndPersists()
    {
        WriteProductionShapedConfig();
        var service = new SyncConfigService(_path);

        // 修复前这里抛 InvalidOperationException("The node already has a parent.")
        var snapshot = service.Save("https://webdav.example.com/dav", "user-1", "secret-1");

        Assert.AreEqual("https://webdav.example.com/dav", snapshot.Url);
        Assert.IsTrue(snapshot.HasStoredUsername);
        Assert.IsTrue(snapshot.HasStoredPassword);
        Assert.IsTrue(snapshot.IsEnabled, "三项齐全应自动启用。");

        var webdav = ReadBack()["webdav"]!.AsObject();
        Assert.AreEqual("https://webdav.example.com/dav", webdav["url"]!.GetValue<string>());
        Assert.AreEqual("user-1", webdav["username"]!.GetValue<string>());
        Assert.AreEqual("secret-1", webdav["password"]!.GetValue<string>());
        Assert.IsTrue(webdav["enabled"]!.GetValue<bool>());
    }

    [TestMethod]
    public void Save_PreservesUnrelatedKeysInsideAndOutsideWebdav()
    {
        WriteProductionShapedConfig();
        var service = new SyncConfigService(_path);

        service.Save("https://webdav.example.com/dav", "user-1", "secret-1");

        var root = ReadBack();
        Assert.AreEqual("E:/程环宇/Obsidian", root["vault_dir"]!.GetValue<string>());
        Assert.AreEqual(8765, root["port"]!.GetValue<int>());
        Assert.AreEqual("deepseek-chat", root["ai"]!["model"]!.GetValue<string>());

        var webdav = root["webdav"]!.AsObject();
        Assert.AreEqual("工地记录/待办/下行.json", webdav["downlink_path"]!.GetValue<string>());
        Assert.AreEqual("工地记录/待办/上行.json", webdav["mobile_path"]!.GetValue<string>());
        Assert.AreEqual(6, webdav.Count, "不得增删 webdav 子键。");
    }

    [TestMethod]
    public void Save_WithBlankCredentials_KeepsStoredOnes()
    {
        WriteProductionShapedConfig("https://old.example.com/dav", "old-user", "old-secret", enabled: true);
        var service = new SyncConfigService(_path);

        var snapshot = service.Save("https://new.example.com/dav", "", "");

        Assert.AreEqual("https://new.example.com/dav", snapshot.Url);
        Assert.IsTrue(snapshot.IsEnabled);
        var webdav = ReadBack()["webdav"]!.AsObject();
        Assert.AreEqual("old-user", webdav["username"]!.GetValue<string>(), "留空=保留原用户名。");
        Assert.AreEqual("old-secret", webdav["password"]!.GetValue<string>(), "留空=保留原密码。");
    }

    [TestMethod]
    public void Save_RepeatedSavesStayStable()
    {
        WriteProductionShapedConfig();
        var service = new SyncConfigService(_path);

        service.Save("https://webdav.example.com/dav", "user-1", "secret-1");
        service.Save("https://webdav.example.com/dav", "", "");
        var snapshot = service.Save("https://webdav.example.com/dav2", "", "");

        Assert.AreEqual("https://webdav.example.com/dav2", snapshot.Url);
        var webdav = ReadBack()["webdav"]!.AsObject();
        Assert.AreEqual("user-1", webdav["username"]!.GetValue<string>());
        Assert.AreEqual(6, webdav.Count);
    }

    [TestMethod]
    public void Save_IncompleteCredentials_DisablesSyncButStillWrites()
    {
        WriteProductionShapedConfig();
        var service = new SyncConfigService(_path);

        var snapshot = service.Save("https://webdav.example.com/dav", "user-1", "");

        Assert.IsFalse(snapshot.IsEnabled, "缺密码时不得自动启用。");
        Assert.AreEqual("https://webdav.example.com/dav", ReadBack()["webdav"]!["url"]!.GetValue<string>());
    }

    [TestMethod]
    public void Save_RejectsPlainHttpEndpointWhenEnabling()
    {
        WriteProductionShapedConfig();
        var service = new SyncConfigService(_path);

        var before = File.ReadAllText(_path, Encoding.UTF8);
        Assert.ThrowsException<InvalidOperationException>(
            () => service.Save("http://webdav.example.com/dav", "user-1", "secret-1"));
        Assert.AreEqual(before, File.ReadAllText(_path, Encoding.UTF8), "校验失败不得写文件。");
    }

    [TestMethod]
    public void Load_ReadsProductionShapedConfigWithoutExposingSecrets()
    {
        WriteProductionShapedConfig("https://old.example.com/dav", "old-user", "old-secret", enabled: true);

        var snapshot = new SyncConfigService(_path).Load();

        Assert.AreEqual("https://old.example.com/dav", snapshot.Url);
        Assert.IsTrue(snapshot.HasStoredUsername);
        Assert.IsTrue(snapshot.HasStoredPassword);
        Assert.IsTrue(snapshot.IsEnabled);
        var json = JsonSerializer.Serialize(snapshot);
        StringAssert.Contains(json, "old.example.com", "url 可暴露。");
        Assert.IsFalse(json.Contains("old-user", StringComparison.Ordinal), "快照不得携带用户名。");
        Assert.IsFalse(json.Contains("old-secret", StringComparison.Ordinal), "快照不得携带密码。");
    }
}
