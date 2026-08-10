using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using SiteWindows.Core.Contracts;

namespace SiteWindows.Core.Internal;

internal sealed class SqlitePeerDeviceService(SqliteConnectionFactory connections) : IPeerDeviceService
{
    public async Task<string> GetOrCreateDeviceIdAsync(CancellationToken ct = default)
    {
        await SqliteWriteGate.Instance.WaitAsync(ct);
        try
        {
            await using var connection = await connections.OpenForWriteAsync(ct);
            using var transaction = connection.BeginTransaction(deferred: false);
            try
            {
                var deviceId = await GetOrCreateDeviceIdAsync(connection, transaction, ct);
                transaction.Commit();
                return deviceId;
            }
            catch
            {
                transaction.Rollback();
                throw;
            }
        }
        finally
        {
            SqliteWriteGate.Instance.Release();
        }
    }

    internal static async Task<string> GetOrCreateDeviceIdAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken ct)
    {
        await using var selectCommand = connection.CreateCommand();
        selectCommand.Transaction = transaction;
        selectCommand.CommandText = "SELECT v FROM meta WHERE k='device_id'";
        var existing = await selectCommand.ExecuteScalarAsync(ct);
        if (existing is not null and not DBNull
            && !string.IsNullOrWhiteSpace(Convert.ToString(existing)))
        {
            return Convert.ToString(existing)!;
        }

        var deviceId = GenerateDeviceId();
        await using var insertCommand = connection.CreateCommand();
        insertCommand.Transaction = transaction;
        insertCommand.CommandText = """
            INSERT INTO meta(k, v) VALUES('device_id', $value)
              ON CONFLICT(k) DO UPDATE SET v=excluded.v
            """;
        insertCommand.Parameters.AddWithValue("$value", deviceId);
        await insertCommand.ExecuteNonQueryAsync(ct);
        return deviceId;
    }

    private static string GenerateDeviceId()
    {
        const string alphabet = "abcdefghijklmnopqrstuvwxyz0123456789";
        var suffix = new StringBuilder(8);
        for (var i = 0; i < 8; i++)
        {
            suffix.Append(alphabet[RandomNumberGenerator.GetInt32(alphabet.Length)]);
        }

        return $"pc-{suffix}";
    }
}
