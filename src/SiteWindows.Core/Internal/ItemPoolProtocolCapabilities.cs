using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace SiteWindows.Core.Internal;

/// <summary>
/// Additive item-pool protocol capabilities. The shared files intentionally remain
/// schema_version 1.0: an older endpoint can parse its established fields, while two upgraded
/// endpoints explicitly confirm the lossless five-type/six-status extension before using it.
/// </summary>
internal sealed record ItemPoolProtocolCapabilities(
    bool CanonicalFiveTypes = false,
    bool CanonicalSixStatuses = false,
    bool FieldPresence = false,
    bool Tombstones = false)
{
    internal const string MetaKey = "item_pool_peer_capabilities";

    internal static ItemPoolProtocolCapabilities Legacy { get; } = new();
    internal static ItemPoolProtocolCapabilities Full { get; } = new(true, true, true, true);

    public bool SupportsLosslessCanonicalRecord(string canonicalType, string canonicalStatus) =>
        (canonicalType is not "DAILY_REMINDER" and not "SITE_FACT" || CanonicalFiveTypes)
        && (canonicalStatus is not "IN_PROGRESS" and not "WAITING" and not "CANCELLED" || CanonicalSixStatuses);

    public object ToWireObject() => new
    {
        canonical_five_types = CanonicalFiveTypes,
        canonical_six_statuses = CanonicalSixStatuses,
        field_presence = FieldPresence,
        tombstones = Tombstones,
    };

    public static ItemPoolProtocolCapabilities FromWire(JsonElement root)
    {
        var raw = root;
        if (root.TryGetProperty("capabilities", out var nested))
        {
            raw = nested;
        }

        if (raw.ValueKind != JsonValueKind.Object)
        {
            return Legacy;
        }

        return new ItemPoolProtocolCapabilities(
            ReadBoolean(raw, "canonical_five_types"),
            ReadBoolean(raw, "canonical_six_statuses"),
            ReadBoolean(raw, "field_presence"),
            ReadBoolean(raw, "tombstones"));
    }

    public static async Task<ItemPoolProtocolCapabilities> ReadAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT v FROM meta WHERE k=$key";
        command.Parameters.AddWithValue("$key", MetaKey);
        var raw = Convert.ToString(await command.ExecuteScalarAsync(cancellationToken));
        if (string.IsNullOrWhiteSpace(raw))
        {
            return Legacy;
        }

        try
        {
            using var document = JsonDocument.Parse(raw);
            return FromWire(document.RootElement);
        }
        catch (JsonException)
        {
            // Capability state is a diagnostic cache, never authority for user data. A malformed
            // old cache therefore falls back to strict legacy handling instead of claiming success.
            return Legacy;
        }
    }

    public static async Task WriteAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        ItemPoolProtocolCapabilities capabilities,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO meta(k, v) VALUES($key, $value)
            ON CONFLICT(k) DO UPDATE SET v=excluded.v
            """;
        command.Parameters.AddWithValue("$key", MetaKey);
        command.Parameters.AddWithValue("$value", JsonSerializer.Serialize(capabilities.ToWireObject()));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static bool ReadBoolean(JsonElement objectElement, string name) =>
        objectElement.TryGetProperty(name, out var value)
        && value.ValueKind is JsonValueKind.True or JsonValueKind.False
        && value.GetBoolean();
}
