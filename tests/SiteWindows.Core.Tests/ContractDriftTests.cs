using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SiteWindows.Core.Internal;
using SiteWindows.Core.Tests.Support;

namespace SiteWindows.Core.Tests;

[TestClass]
public sealed class ContractDriftTests
{
    [TestMethod]
    public void ItemPoolContract_MatchesCodeConstants()
    {
        using var document = JsonDocument.Parse(File.ReadAllText(ContractCatalog.ContractJsonPath));
        var contract = document.RootElement;

        // CR-099（设计\98）：契约 v2——三类 + 三状态定版，此后不再增减。
        Assert.AreEqual("2", contract.GetProperty("contract_version").GetString());
        Assert.AreEqual("1.0", contract.GetProperty("envelope_schema_version").GetString());
        Assert.AreEqual("1.1", contract.GetProperty("protocol_version").GetString());

        CollectionAssert.AreEquivalent(
            new[] { "canonical_three_types", "canonical_three_statuses", "field_presence", "tombstones" },
            ReadStringArray(contract, "capabilities"));
        CollectionAssert.AreEquivalent(
            new[] { "SITE_ISSUE", "WORK_TASK", "WORK_NOTE" },
            ReadStringArray(contract, "canonical_types"),
            "三类定版：问题 / 待办 / 记录，永久。");
        CollectionAssert.AreEquivalent(
            CanonicalItemContract.Types.ToArray(),
            ReadStringArray(contract, "canonical_types"));
        CollectionAssert.AreEquivalent(
            CanonicalItemContract.IssueCategories.ToArray(),
            ReadStringArray(contract, "issue_categories"),
            "问题四分类写进契约：安全 / 质量 / 进度 / 协调。");

        // 兼容别名只在读入口归一，代码与契约必须一致；旧能力位名视为同义。
        var typeAliases = contract.GetProperty("compat_type_aliases");
        foreach (var alias in typeAliases.EnumerateObject())
        {
            Assert.AreEqual(alias.Value.GetString(), CanonicalItemContract.NormalizeType(alias.Name),
                $"兼容别名 {alias.Name} 的归一结果须与契约一致。");
        }
        Assert.AreEqual(
            "canonical_three_types",
            contract.GetProperty("capability_aliases").GetProperty("canonical_five_types").GetString());
        using (var oldBit = JsonDocument.Parse("""{"canonical_five_types":true}"""))
        {
            Assert.IsTrue(ItemPoolProtocolCapabilities.FromWire(oldBit.RootElement).CanonicalTypes,
                "读到旧位名 canonical_five_types 必须视为已确认类型能力（升级顺序无关）。");
        }

        CollectionAssert.AreEquivalent(
            new[] { "OPEN", "FOLLOW_UP", "DONE" },
            ReadStringArray(contract, "canonical_statuses"),
            "三状态定版：未处理 / 跟进中 / 已闭环，永久。");
        CollectionAssert.AreEquivalent(
            CanonicalItemContract.Statuses.ToArray(),
            ReadStringArray(contract, "canonical_statuses"));
        CollectionAssert.AreEquivalent(
            new[] { "DONE" },
            ReadStringArray(contract, "terminal_statuses"),
            "「终止」是闭环模式不是状态，终态只有 DONE 一个。");

        var statusAliases = contract.GetProperty("compat_status_aliases");
        foreach (var alias in statusAliases.EnumerateObject())
        {
            Assert.AreEqual(alias.Value.GetString(), CanonicalItemContract.NormalizeStatus(alias.Name),
                $"兼容别名 {alias.Name} 的归一结果须与契约一致。");
        }
        Assert.AreEqual(
            "canonical_three_statuses",
            contract.GetProperty("capability_aliases").GetProperty("canonical_six_statuses").GetString());
        using (var oldBit = JsonDocument.Parse("""{"canonical_six_statuses":true}"""))
        {
            Assert.IsTrue(ItemPoolProtocolCapabilities.FromWire(oldBit.RootElement).CanonicalStatuses,
                "读到旧位名 canonical_six_statuses 必须视为已确认状态能力（升级顺序无关）。");
        }

        var statusLabels = contract.GetProperty("canonical_status_labels");
        Assert.AreEqual("未处理", statusLabels.GetProperty("OPEN").GetString());
        Assert.AreEqual("跟进中", statusLabels.GetProperty("FOLLOW_UP").GetString());
        Assert.AreEqual("已闭环", statusLabels.GetProperty("DONE").GetString());

        var typeProjection = contract.GetProperty("legacy_type_projection");
        foreach (var type in CanonicalItemContract.Types)
        {
            Assert.AreEqual(CanonicalItemContract.LegacyType(type), typeProjection.GetProperty(type).GetString());
        }

        var statusProjection = contract.GetProperty("legacy_status_projection");
        foreach (var status in CanonicalItemContract.Statuses)
        {
            Assert.AreEqual(CanonicalItemContract.LegacyStatus(status), statusProjection.GetProperty(status).GetString());
        }

        CollectionAssert.AreEquivalent(
            new[] { "create", "due", "close", "status", "promote", "remind", "delete" },
            ReadStringArray(contract, "downlink_events"));
        CollectionAssert.AreEquivalent(
            new[] { "id", "deleted_at", "deleted_at_ms", "origin", "last_known_type" },
            ReadStringArray(contract, "tombstone_fields"));

        var idRules = contract.GetProperty("id_rules");
        CollectionAssert.AreEquivalent(
            new[] { "record-", "sj-" },
            idRules.GetProperty("mobile_prefixes").EnumerateArray().Select(value => value.GetString()).ToArray());
        Assert.AreEqual("pc-", idRules.GetProperty("pc_prefix").GetString());
        Assert.IsTrue(idRules.GetProperty("pc_id_preserved_on_mobile").GetBoolean());

        using var capabilityWire = JsonDocument.Parse(
            JsonSerializer.Serialize(ItemPoolProtocolCapabilities.Full.ToWireObject()));
        CollectionAssert.AreEquivalent(
            ReadStringArray(contract, "capabilities"),
            capabilityWire.RootElement.EnumerateObject().Select(property => property.Name).ToArray());
    }

    private static string[] ReadStringArray(JsonElement root, string name) =>
        root.GetProperty(name).EnumerateArray().Select(value => value.GetString() ?? "").ToArray();
}
