using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace SiteWindows.Core.Internal;

/// <summary>
/// Additive item-pool protocol capabilities. The shared files intentionally remain
/// schema_version 1.0: an older endpoint can parse its established fields, while two upgraded
/// endpoints explicitly confirm the canonical-type / lifecycle-status extension before using it.
/// <para>
/// CR-099（契约 v2）：能力位改名 <c>canonical_three_types</c> / <c>canonical_three_statuses</c>；
/// 读取时把旧位名 <c>canonical_five_types</c> / <c>canonical_six_statuses</c> 视为同义
/// （capability_aliases），两端升级先后无关。
/// </para>
/// <para>
/// 同时删掉了 <c>SupportsLosslessCanonicalRecord</c>：三类型、三状态与 legacy 投影
/// （issue/task/note、未处理/跟进中/已闭环）已是 1:1 双向可逆，"投影会丢信息"这个前提不再存在，
/// 留一个恒真的闸门只会误导。能力位仍然守着**语义**扩展：升格关系（`CanonicalTypes`）、
/// 独立状态版本的 lifecycle 事件（`CanonicalStatuses`）、显式清空（`FieldPresence`）、墓碑。
/// </para>
/// </summary>
internal sealed record ItemPoolProtocolCapabilities(
    bool CanonicalTypes = false,
    bool CanonicalStatuses = false,
    bool FieldPresence = false,
    bool Tombstones = false)
{
    internal const string MetaKey = "item_pool_peer_capabilities";

    internal static ItemPoolProtocolCapabilities Legacy { get; } = new();
    internal static ItemPoolProtocolCapabilities Full { get; } = new(true, true, true, true);

    public object ToWireObject() => new
    {
        canonical_three_types = CanonicalTypes,
        canonical_three_statuses = CanonicalStatuses,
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
            ReadBoolean(raw, "canonical_three_types") || ReadBoolean(raw, "canonical_five_types"),
            ReadBoolean(raw, "canonical_three_statuses") || ReadBoolean(raw, "canonical_six_statuses"),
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
