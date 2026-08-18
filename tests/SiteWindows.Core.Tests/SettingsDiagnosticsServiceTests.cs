using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SiteWindows.Core.Models;
using SiteWindows.Core.Tests.Support;

namespace SiteWindows.Core.Tests;

/// <summary>
/// B1/R3：设置页诊断四项中的 Core 只读部分——schema 版本原样显示数据库 meta 当前值；
/// 最近结算日必须取真实结算审计（edit_log 中 recurrences.next_due 的结算写），无记录为 null。
/// </summary>
[TestClass]
public sealed class SettingsDiagnosticsServiceTests
{
    [TestMethod]
    public async Task GetAsync_ReportsMigratedSchemaVersionAsIs()
    {
        await using var database = await CreateMigratedDatabaseAsync();

        var snapshot = await OpenDiagnosticsAsync(database);

        Assert.AreEqual(await database.GetMetaAsync("schema_version"), snapshot.SchemaVersion, "schema 必须原样显示数据库 meta 当前值。");
        Assert.AreEqual("2.4", snapshot.SchemaVersion);
        Assert.IsNull(snapshot.LastSettlementAt, "尚无结算记录时应返回 null。");
    }

    [TestMethod]
    public async Task GetAsync_WithoutAnySettlementAudit_ReportsNull()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var service = new SiteWindows.Core.SiteWindowsCoreFactory().OpenRecurrenceService(database.Path);
        await service.CreateAsync(new RecurrenceDraft
        {
            Template = "{\"text\":\"周会\",\"tags\":[]}",
            Rule = "weekly:MON",
            NextDue = "2026-08-10T09:00:00+08:00",
        });

        var snapshot = await OpenDiagnosticsAsync(database);

        Assert.IsNull(snapshot.LastSettlementAt, "只有创建/更新没有结算写时不得编造结算日。");
    }

    [TestMethod]
    public async Task GetAsync_ReportsLatestSettlementAuditAsLastSettlementDay()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var service = new SiteWindows.Core.SiteWindowsCoreFactory().OpenRecurrenceService(database.Path);
        await service.CreateAsync(new RecurrenceDraft
        {
            Template = "{\"text\":\"周会\",\"tags\":[]}",
            Rule = "weekly:MON",
            NextDue = "2026-08-10T09:00:00+08:00",
        });

        var settled = await service.SettleAsync(DateTimeOffset.Parse("2026-08-10T09:00:00+08:00"));

        Assert.AreEqual(1, settled.GeneratedCount);
        var snapshot = await OpenDiagnosticsAsync(database);
        Assert.IsNotNull(snapshot.LastSettlementAt, "结算写必须留下可读的最近结算日。");
        var expected = await LatestSettlementAuditAtAsync(database);
        Assert.AreEqual(expected, snapshot.LastSettlementAt.Value, "最近结算日必须来自真实结算审计。");
    }

    [TestMethod]
    public async Task GetAsync_PicksTheNewestSettlementAcrossMultipleRuns()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var service = new SiteWindows.Core.SiteWindowsCoreFactory().OpenRecurrenceService(database.Path);
        await service.CreateAsync(new RecurrenceDraft
        {
            Template = "{\"text\":\"周会\",\"tags\":[]}",
            Rule = "weekly:MON",
            NextDue = "2026-08-10T09:00:00+08:00",
        });

        // L-13：连续多轮结算（3 轮，毫秒级错开审计时刻），快照必须取最新一轮——
        // 若实现退化为 MIN/首行，多行场景下必然与 MAX 不一致。
        await service.SettleAsync(DateTimeOffset.Parse("2026-08-10T09:00:00+08:00"));
        await Task.Delay(15);
        await service.SettleAsync(DateTimeOffset.Parse("2026-08-17T09:00:00+08:00"));
        await Task.Delay(15);
        await service.SettleAsync(DateTimeOffset.Parse("2026-08-24T09:00:00+08:00"));

        var snapshot = await OpenDiagnosticsAsync(database);

        Assert.IsNotNull(snapshot.LastSettlementAt);
        var newest = await LatestSettlementAuditAtAsync(database);
        Assert.AreEqual(newest, snapshot.LastSettlementAt.Value);

        await using var auditConnection = new SqliteConnection($"Data Source={database.Path};Mode=ReadOnly;Pooling=False");
        await auditConnection.OpenAsync();
        await using var auditCommand = auditConnection.CreateCommand();
        auditCommand.CommandText = """
            SELECT COUNT(DISTINCT at) FROM edit_log
            WHERE tbl='recurrences' AND field='next_due' AND op='update'
            """;
        var distinctSettlementTimes = Convert.ToInt64(await auditCommand.ExecuteScalarAsync());
        Assert.IsTrue(distinctSettlementTimes >= 2, "多轮结算必须留下可区分的审计时刻，测试才有区分力。");
    }

    [TestMethod]
    public async Task GetAsync_IgnoresNonSettlementRecurrenceAuditRows()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        await database.ExecuteAsync(
            """
            INSERT INTO edit_log(at, source, tbl, item_id, field, op, old_value, new_value, result)
            VALUES('2026-08-09T09:00:00.000+08:00', 'win', 'recurrences', 'rec-manual', '', 'update',
                   '', '{"text":"手工"}', 'success')
            """);

        var snapshot = await OpenDiagnosticsAsync(database);

        Assert.IsNull(snapshot.LastSettlementAt, "手工 update（field=''）不是结算写，不得当作结算日。");
    }

    [TestMethod]
    public async Task GetAsync_ReadsSchemaVersionWithoutAnyWrites()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var before = await database.GetEditLogsAsync();

        var snapshot = await OpenDiagnosticsAsync(database);

        Assert.AreEqual("2.4", snapshot.SchemaVersion);
        Assert.AreEqual(before.Count, (await database.GetEditLogsAsync()).Count, "诊断查询必须只读。");
        Assert.AreEqual(0L, await database.GetCountAsync("reminder_fired"), "诊断查询不得产生任何写。");
    }

    private static async Task<DiagnosticsSnapshot> OpenDiagnosticsAsync(TemporaryV11Database database)
    {
        var factory = new SiteWindows.Core.SiteWindowsCoreFactory();
        var open = typeof(SiteWindows.Core.SiteWindowsCoreFactory).GetMethod(
            "OpenSettingsDiagnosticsService", new[] { typeof(string) });
        if (open is null)
            Assert.Fail("SiteWindowsCoreFactory.OpenSettingsDiagnosticsService(string) 缺失，冻结 API 未落地。");
        var service = open.Invoke(factory, new object[] { database.Path });
        Assert.IsNotNull(service, "OpenSettingsDiagnosticsService 不得返回 null。");
        var getAsync = service!.GetType().GetMethod("GetAsync", Type.EmptyTypes)
            ?? service.GetType().GetMethod("GetAsync", new[] { typeof(CancellationToken) });
        if (getAsync is null || getAsync.IsStatic || !typeof(Task).IsAssignableFrom(getAsync.ReturnType))
            Assert.Fail("诊断服务缺少返回 Task 的实例 GetAsync()（可选 CancellationToken 参数），冻结 API 未落地。");
        var parameters = getAsync.GetParameters().Length == 0 ? null : new object[] { CancellationToken.None };
        var invoked = getAsync.Invoke(service, parameters);
        Assert.IsNotNull(invoked, "GetAsync 不得返回 null。");
        var task = (Task)invoked!;
        await task;
        var result = task.GetType().GetProperty("Result")?.GetValue(task);
        Assert.IsNotNull(result, "GetAsync 结果不得为 null。");
        var schemaVersion = result!.GetType().GetProperty("SchemaVersion");
        if (schemaVersion is null || schemaVersion.GetMethod is null || schemaVersion.GetMethod.IsStatic ||
            schemaVersion.PropertyType != typeof(string))
            Assert.Fail("诊断结果缺少 string SchemaVersion，冻结 API 未落地。");
        var lastSettlementAt = result.GetType().GetProperty("LastSettlementAt");
        if (lastSettlementAt is null || lastSettlementAt.GetMethod is null || lastSettlementAt.GetMethod.IsStatic ||
            lastSettlementAt.PropertyType != typeof(DateTimeOffset?))
            Assert.Fail("诊断结果缺少 DateTimeOffset? LastSettlementAt，冻结 API 未落地。");
        return new DiagnosticsSnapshot(
            (string)schemaVersion.GetValue(result)!,
            (DateTimeOffset?)lastSettlementAt.GetValue(result));
    }

    private static async Task<DateTimeOffset> LatestSettlementAuditAtAsync(TemporaryV11Database database)
    {
        await using var connection = new SqliteConnection(
            $"Data Source={database.Path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT MAX(at) FROM edit_log
            WHERE tbl='recurrences' AND field='next_due' AND op='update'
            """;
        var raw = (string?)await command.ExecuteScalarAsync();
        if (string.IsNullOrWhiteSpace(raw))
            Assert.Fail("结算审计缺失：edit_log 中应有 tbl='recurrences' AND field='next_due' AND op='update' 的 MAX(at)。");
        return DateTimeOffset.Parse(raw, CultureInfo.InvariantCulture);
    }

    private sealed record DiagnosticsSnapshot(string SchemaVersion, DateTimeOffset? LastSettlementAt);

    private static async Task<TemporaryV11Database> CreateMigratedDatabaseAsync()
    {
        var database = await TemporaryV11Database.CreateAsync(includeSample: false);
        await new SiteWindows.Core.SiteWindowsCoreFactory().CreateMigrator(database.Path).MigrateAsync();
        return database;
    }
}
