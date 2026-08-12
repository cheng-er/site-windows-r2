using Microsoft.Data.Sqlite;

namespace SiteWindows.Core.Internal;

/// <summary>
/// R1：全局唯一写事务入口 —— 写门等待 → 开写连接 → 起事务 → 体 → 提交 → 异常回滚 → finally 释放。
/// 复制感知重载统一 collector 创建、审计 batch 绑定与 FlushAsync，禁止各服务再转录这段脚手架。
/// </summary>
internal static class SqliteWriteTransaction
{
    /// <summary>无复制记账的普通写事务（纯本地表路径）。</summary>
    public static async Task<T> RunAsync<T>(
        SqliteConnectionFactory connections,
        Func<SqliteConnection, SqliteTransaction, CancellationToken, Task<T>> body,
        CancellationToken cancellationToken)
    {
        await SqliteWriteGate.Instance.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await connections.OpenForWriteAsync(cancellationToken);
            using var transaction = connection.BeginTransaction(deferred: false);
            try
            {
                var result = await body(connection, transaction, cancellationToken);
                transaction.Commit();
                return result;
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

    /// <summary>复制感知写事务：collector + 审计 batch 绑定 + 提交前 FlushAsync，与 CR-031 记账口径一致。</summary>
    public static async Task<T> RunWithReplicationAsync<T>(
        SqliteConnectionFactory connections,
        Func<SqliteConnection, SqliteTransaction, ReplicationCollector, CancellationToken, Task<T>> body,
        CancellationToken cancellationToken)
    {
        await SqliteWriteGate.Instance.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await connections.OpenForWriteAsync(cancellationToken);
            using var transaction = connection.BeginTransaction(deferred: false);
            try
            {
                var collector = new ReplicationCollector();
                _ = SqliteReplicationJournal.GetOrCreateAuditBatchId(transaction, collector);
                var result = await body(connection, transaction, collector, cancellationToken);
                await SqliteReplicationJournal.FlushAsync(connection, transaction, collector, cancellationToken);
                transaction.Commit();
                return result;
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
}
