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

        Assert.AreEqual("1", contract.GetProperty("contract_version").GetString());
        Assert.AreEqual("1.0", contract.GetProperty("envelope_schema_version").GetString());
        Assert.AreEqual("1.1", contract.GetProperty("protocol_version").GetString());

        CollectionAssert.AreEquivalent(
            new[] { "canonical_five_types", "canonical_six_statuses", "field_presence", "tombstones" },
            ReadStringArray(contract, "capabilities"));
        CollectionAssert.AreEquivalent(
            CanonicalItemContract.Types.ToArray(),
            ReadStringArray(contract, "canonical_types"));
        CollectionAssert.AreEquivalent(
            CanonicalItemContract.Statuses.ToArray(),
            ReadStringArray(contract, "canonical_statuses"));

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
