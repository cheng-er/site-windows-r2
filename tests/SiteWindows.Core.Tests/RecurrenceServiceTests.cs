using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SiteWindows.Core.Contracts;
using SiteWindows.Core.Models;
using SiteWindows.Core.Tests.Support;

namespace SiteWindows.Core.Tests;

[TestClass]
public sealed class RecurrenceServiceTests
{
    private const string WeeklyTemplate =
        "{\"text\":\"每周协调会\",\"biz_type\":\"会议\",\"priority\":\"跟进\",\"tags\":[\"周期\"]}";

    [TestMethod]
    public async Task CrudAsync_ValidatesContractsAndAuditsEveryWrite()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var service = OpenRecurrences(database);

        foreach (var invalidRule in new[]
                 {
                     "weekly:FUNDAY", "monthly:0", "monthly:32", "monthly:last-FUNDAY", "daily:MON",
                 })
        {
            await Assert.ThrowsExceptionAsync<ArgumentException>(() => service.CreateAsync(new RecurrenceDraft
            {
                Template = WeeklyTemplate,
                Rule = invalidRule,
                NextDue = "2026-08-10T09:00:00+08:00",
            }));
        }

        foreach (var invalidTemplate in new[]
                 {
                     "[]", "{}", "{\"text\":\"\"}", "{\"text\":\"任务\",\"tags\":{}}",
                     "{\"text\":\"任务\",\"priority\":\"最高\"}",
                 })
        {
            await Assert.ThrowsExceptionAsync<ArgumentException>(() => service.CreateAsync(new RecurrenceDraft
            {
                Template = invalidTemplate,
                Rule = "weekly:MON",
                NextDue = "2026-08-10T09:00:00+08:00",
            }));
        }

        await Assert.ThrowsExceptionAsync<ArgumentOutOfRangeException>(() => service.CreateAsync(new RecurrenceDraft
        {
            Template = WeeklyTemplate,
            Rule = "weekly:MON",
            LeadDays = -1,
            NextDue = "2026-08-10T09:00:00+08:00",
        }));

        var created = await service.CreateAsync(new RecurrenceDraft
        {
            Template = WeeklyTemplate,
            Rule = "weekly:MON",
            LeadDays = 1,
            NextDue = "2026-08-10T09:00:00+08:00",
        });
        var loaded = await service.GetByIdAsync(created.Id);
        var updated = await service.UpdateAsync(created.Id, new RecurrenceUpdate
        {
            Template = "{\"text\":\"每月复盘\",\"biz_type\":\"复盘\",\"priority\":\"督办\",\"tags\":[]}",
            Rule = "monthly:15",
            LeadDays = 2,
            NextDue = "2026-09-15T18:00:00+08:00",
        });
        var disabled = await service.SetEnabledAsync(created.Id, enabled: false);
        await service.DeleteAsync(created.Id);

        Assert.IsNotNull(loaded);
        Assert.AreEqual(created.Id, loaded.Id);
        Assert.AreEqual("monthly:15", updated.Rule);
        Assert.AreEqual(2, updated.LeadDays);
        Assert.AreEqual(0, disabled.Enabled);
        Assert.IsNull(await service.GetByIdAsync(created.Id));
        Assert.AreEqual(0, (await database.GetOutboxAsync()).Count);

        var audits = (await database.GetEditLogsAsync())
            .Where(log => log.Table == "recurrences" && log.ItemId == created.Id)
            .ToArray();
        Assert.AreEqual(4, audits.Length);
        Assert.IsTrue(audits.All(log => log.Source == "win" && log.Result == "success"));
        CollectionAssert.AreEqual(
            new[] { "create", "update", "update", "delete" },
            audits.Select(log => log.Operation).ToArray());
        var auditBatches = await ReadDistinctTextAsync(database,
            "SELECT DISTINCT batch_id FROM edit_log WHERE tbl='recurrences' AND item_id='" + created.Id + "' ORDER BY batch_id");
        var replicationBatches = await ReadDistinctTextAsync(database,
            "SELECT DISTINCT batch_id FROM replication_ops WHERE tbl='recurrences' AND item_id='" + created.Id + "' ORDER BY batch_id");
        Assert.AreEqual(4, auditBatches.Count, "每个 recurrence 写事务必须有独立非空审计批次。");
        Assert.IsTrue(auditBatches.All(batch => !string.IsNullOrWhiteSpace(batch)));
        CollectionAssert.AreEqual(replicationBatches, auditBatches, "Recurrence 审计批次必须对应同事务 replication_ops 批次。");
    }

    [TestMethod]
    public async Task SettleAsync_WeeklyCreatesOrdinaryTaskWithLeadReminderAndCreateOutbox()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var service = OpenRecurrences(database);
        var recurrence = await service.CreateAsync(new RecurrenceDraft
        {
            Template = WeeklyTemplate,
            Rule = "weekly:MON",
            LeadDays = 2,
            NextDue = "2026-08-10T09:00:00+08:00",
        });

        var first = await service.SettleAsync(DateTimeOffset.Parse("2026-08-10T09:00:00+08:00"));
        var second = await service.SettleAsync(DateTimeOffset.Parse("2026-08-10T12:00:00+08:00"));
        var advanced = await service.GetByIdAsync(recurrence.Id);

        Assert.AreEqual(1, first.GeneratedCount);
        Assert.AreEqual(0, second.GeneratedCount);
        Assert.AreEqual("2026-08-10T09:00:00+08:00", first.GeneratedItems[0].DueAt);
        Assert.AreEqual("2026-08-08T09:00:00+08:00", first.GeneratedItems[0].RemindAt);
        Assert.AreEqual("2026-08-17T09:00:00+08:00", advanced!.NextDue);
        Assert.AreEqual("会议", first.GeneratedItems[0].BizType);
        using var tags = JsonDocument.Parse(first.GeneratedItems[0].Tags);
        Assert.AreEqual("周期", tags.RootElement[0].GetString());

        var outbox = await database.GetOutboxAsync();
        Assert.AreEqual(1, outbox.Count(row => row.Event == "create"));
        using var payload = JsonDocument.Parse(outbox.Single(row => row.Event == "create").Payload);
        Assert.AreEqual("2026-08-10T09:00:00+08:00", payload.RootElement.GetProperty("due_at").GetString());
        Assert.AreEqual("2026-08-08T09:00:00+08:00", payload.RootElement.GetProperty("remind_at").GetString());
    }

    [TestMethod]
    public async Task SettleAsync_MonthlyDaySkipsMonthsWithoutTheThirtyFirstIncludingFebruary()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var service = OpenRecurrences(database);
        var recurrence = await service.CreateAsync(new RecurrenceDraft
        {
            Template = "{\"text\":\"月末盘点\",\"tags\":[]}",
            Rule = "monthly:31",
            NextDue = "2027-01-31T17:00:00+08:00",
        });

        var january = await service.SettleAsync(DateTimeOffset.Parse("2027-01-31T17:00:00+08:00"));
        var afterJanuary = await service.GetByIdAsync(recurrence.Id);
        var march = await service.SettleAsync(DateTimeOffset.Parse("2027-03-31T17:00:00+08:00"));
        var afterMarch = await service.GetByIdAsync(recurrence.Id);

        Assert.AreEqual(1, january.GeneratedCount);
        Assert.AreEqual("2027-03-31T17:00:00+08:00", afterJanuary!.NextDue);
        Assert.AreEqual(1, march.GeneratedCount);
        Assert.AreEqual("2027-05-31T17:00:00+08:00", afterMarch!.NextDue);
    }

    [TestMethod]
    public async Task SettleAsync_LastFridayAdvancesAcrossTheYearBoundary()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var service = OpenRecurrences(database);
        var recurrence = await service.CreateAsync(new RecurrenceDraft
        {
            Template = "{\"text\":\"月末复盘\",\"tags\":[]}",
            Rule = "monthly:last-FRI",
            NextDue = "2026-12-25T18:00:00+08:00",
        });

        var settled = await service.SettleAsync(DateTimeOffset.Parse("2026-12-25T18:00:00+08:00"));

        Assert.AreEqual(1, settled.GeneratedCount);
        Assert.AreEqual("2027-01-29T18:00:00+08:00", (await service.GetByIdAsync(recurrence.Id))!.NextDue);
    }

    [TestMethod]
    public async Task SettleAsync_AfterThreeMissedPeriodsCreatesOnlyLatestAndRecordsSkipTimeline()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var service = OpenRecurrences(database);
        var recurrence = await service.CreateAsync(new RecurrenceDraft
        {
            Template = "{\"text\":\"周四报表\",\"tags\":[]}",
            Rule = "weekly:THU",
            NextDue = "2026-01-01T18:00:00+08:00",
        });

        var settled = await service.SettleAsync(DateTimeOffset.Parse("2026-01-22T18:00:00+08:00"));
        var again = await service.SettleAsync(DateTimeOffset.Parse("2026-01-22T20:00:00+08:00"));
        var timeline = await OpenQueries(database).GetTimelineAsync(settled.GeneratedItems.Single().Id);

        Assert.AreEqual(1, settled.GeneratedCount);
        Assert.AreEqual(3, settled.SkippedPeriods);
        Assert.AreEqual("2026-01-22T18:00:00+08:00", settled.GeneratedItems[0].DueAt);
        Assert.AreEqual("2026-01-29T18:00:00+08:00", (await service.GetByIdAsync(recurrence.Id))!.NextDue);
        Assert.AreEqual(0, again.GeneratedCount);
        Assert.IsTrue(timeline.Any(entry => entry.Action == "note" && entry.Content == "结算跳过 3 期"));
        Assert.AreEqual(1L, await database.GetCountAsync("items"));
    }

    [TestMethod]
    public async Task SettleAsync_DisabledRuleDoesNotGenerateOrAdvance()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var service = OpenRecurrences(database);
        var recurrence = await service.CreateAsync(new RecurrenceDraft
        {
            Enabled = false,
            Template = WeeklyTemplate,
            Rule = "weekly:MON",
            NextDue = "2026-08-10T09:00:00+08:00",
        });

        var result = await service.SettleAsync(DateTimeOffset.Parse("2026-08-31T12:00:00+08:00"));

        Assert.AreEqual(0, result.GeneratedCount);
        Assert.AreEqual("2026-08-10T09:00:00+08:00", (await service.GetByIdAsync(recurrence.Id))!.NextDue);
        Assert.AreEqual(0L, await database.GetCountAsync("items"));
        Assert.AreEqual(0, (await database.GetOutboxAsync()).Count);
    }

    [TestMethod]
    public async Task SettleAsync_ConcurrentCallsStillGenerateThePeriodOnlyOnce()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var service = OpenRecurrences(database);
        await service.CreateAsync(new RecurrenceDraft
        {
            Template = WeeklyTemplate,
            Rule = "weekly:MON",
            NextDue = "2026-08-10T09:00:00+08:00",
        });
        var now = DateTimeOffset.Parse("2026-08-10T09:00:00+08:00");

        var results = await Task.WhenAll(service.SettleAsync(now), service.SettleAsync(now));

        Assert.AreEqual(1, results.Sum(result => result.GeneratedCount));
        Assert.AreEqual(1L, await database.GetCountAsync("items"));
        Assert.AreEqual(1, (await database.GetOutboxAsync()).Count(row => row.Event == "create"));
    }

    [TestMethod]
    public async Task SettleAsync_WhenSkipTimelineFails_RollsBackTaskAndNextDueTogether()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var service = OpenRecurrences(database);
        var recurrence = await service.CreateAsync(new RecurrenceDraft
        {
            Template = "{\"text\":\"周四报表\",\"tags\":[]}",
            Rule = "weekly:THU",
            NextDue = "2026-01-01T18:00:00+08:00",
        });
        await database.ExecuteAsync("""
            CREATE TRIGGER fail_recurrence_skip_note
            BEFORE INSERT ON timeline
            WHEN NEW.content LIKE '结算跳过 %'
            BEGIN
              SELECT RAISE(ABORT, 'simulated timeline failure');
            END;
            """);

        await Assert.ThrowsExceptionAsync<Microsoft.Data.Sqlite.SqliteException>(() =>
            service.SettleAsync(DateTimeOffset.Parse("2026-01-22T18:00:00+08:00")));

        Assert.AreEqual("2026-01-01T18:00:00+08:00", (await service.GetByIdAsync(recurrence.Id))!.NextDue);
        Assert.AreEqual(0L, await database.GetCountAsync("items"));
        Assert.AreEqual(0L, await database.GetCountAsync("timeline"));
        Assert.AreEqual(0L, await database.GetCountAsync("sync_outbox"));
    }

    [TestMethod]
    public async Task SettleAsync_MissedPeriodsWithLeadDays_PreWritesOnlyRemindLedgerAndKeepsTaskTimes()
    {
        // M6 窄集情形 1：SkippedPeriods > 0 且 lead_days > 0、remind_at < now。
        await using var database = await CreateMigratedDatabaseAsync();
        var service = OpenRecurrences(database);
        var recurrence = await service.CreateAsync(new RecurrenceDraft
        {
            Template = "{\"text\":\"周四报表\",\"tags\":[]}",
            Rule = "weekly:THU",
            LeadDays = 2,
            NextDue = "2026-01-01T18:00:00+08:00",
        });

        var settled = await service.SettleAsync(DateTimeOffset.Parse("2026-01-22T18:00:00+08:00"));

        Assert.AreEqual(1, settled.GeneratedCount);
        Assert.AreEqual(3, settled.SkippedPeriods);
        Assert.AreEqual(1, SuppressedReminderCountOf(settled));
        var item = settled.GeneratedItems.Single();
        Assert.AreEqual("2026-01-22T18:00:00+08:00", item.DueAt, "生成任务的 due_at 必须原样保留。");
        Assert.AreEqual("2026-01-20T18:00:00+08:00", item.RemindAt, "生成任务的 remind_at 必须原样保留。");
        Assert.AreEqual(1L, await database.GetCountAsync("reminder_fired"), "只应预写最新一期提醒台账。");
        var fired = await GetReminderFiredAsync(database);
        Assert.AreEqual("remind", fired.Single().Kind, "只能预写 kind='remind'，due 不得预写。");
        Assert.AreEqual("2026-01-20T18:00:00+08:00", fired.Single().At);
        var reminders = await ReminderScanProbe.ScanAsync(
            OpenReminders(database), DateTimeOffset.Parse("2026-01-22T18:00:00+08:00"));
        Assert.AreEqual(1, reminders.Candidates.Count, "扫描应只返回最新 due 提醒。");
        Assert.AreEqual(ReminderKind.Due, reminders.Candidates[0].Kind);
        Assert.AreEqual(item.Id, reminders.Candidates[0].ItemId);
        var audit = (await database.GetEditLogsAsync())
            .Where(log => log.Table == "reminder_fired" && log.ItemId == item.Id)
            .ToArray();
        Assert.AreEqual(1, audit.Length, "预写必须与结算同事务留下 reminder_fired 审计。");
        Assert.AreEqual("create", audit[0].Operation);
        Assert.AreEqual("2026-01-20T18:00:00+08:00", audit[0].NewValue);
    }

    [TestMethod]
    public async Task SettleAsync_SingleLatePeriod_SuppressesDueAndPreparationWithoutChangingTimes()
    {
        // R-2：单期迟开同样是补生成；due_at/remind_at 严格早于结算时刻时都预写台账。
        await using var database = await CreateMigratedDatabaseAsync();
        var service = OpenRecurrences(database);
        var recurrence = await service.CreateAsync(new RecurrenceDraft
        {
            Template = "{\"text\":\"周协调会\",\"tags\":[]}",
            Rule = "weekly:MON",
            LeadDays = 1,
            NextDue = "2026-08-10T09:00:00+08:00",
        });

        var settled = await service.SettleAsync(DateTimeOffset.Parse("2026-08-10T12:00:00+08:00"));

        Assert.AreEqual(1, settled.GeneratedCount);
        Assert.AreEqual(0, settled.SkippedPeriods);
        Assert.AreEqual(2, SuppressedReminderCountOf(settled));
        var item = settled.GeneratedItems.Single();
        Assert.AreEqual("2026-08-10T09:00:00+08:00", item.DueAt, "抑制提醒不得改写 due_at。");
        Assert.AreEqual("2026-08-09T09:00:00+08:00", item.RemindAt, "抑制提醒不得改写 remind_at。");
        Assert.AreEqual(2L, await database.GetCountAsync("reminder_fired"));
        CollectionAssert.AreEquivalent(
            new[] { "due", "remind" },
            (await GetReminderFiredAsync(database)).Select(row => row.Kind).ToArray());
        var reminders = await ReminderScanProbe.ScanAsync(
            OpenReminders(database), DateTimeOffset.Parse("2026-08-10T12:00:00+08:00"));
        Assert.AreEqual(0, reminders.Candidates.Count, "补生成的过期提醒不得首次扫描即触发，也不得显示‘今天到期’。");
    }

    [TestMethod]
    public async Task SettleAsync_MissedPeriodsWhenDueExactlyNow_SuppressesOnlyPreparationNotEquality()
    {
        // M6 窄集情形 3：跨多期且 due 恰好 == now；due 照常，仅 preparation 严格早于 now 被抑制。
        await using var database = await CreateMigratedDatabaseAsync();
        var service = OpenRecurrences(database);
        var recurrence = await service.CreateAsync(new RecurrenceDraft
        {
            Template = "{\"text\":\"月末盘点\",\"tags\":[]}",
            Rule = "monthly:31",
            LeadDays = 2,
            NextDue = "2027-01-31T17:00:00+08:00",
        });
        var now = DateTimeOffset.Parse("2027-03-31T17:00:00+08:00");

        var settled = await service.SettleAsync(now);

        Assert.AreEqual(1, settled.GeneratedCount);
        Assert.AreEqual(1, settled.SkippedPeriods);
        Assert.AreEqual(1, SuppressedReminderCountOf(settled), "只抑制严格早于 now 的 preparation。");
        var item = settled.GeneratedItems.Single();
        Assert.AreEqual("2027-03-31T17:00:00+08:00", item.DueAt, "due 恰好 == now，值不得改写。");
        var fired = await GetReminderFiredAsync(database);
        Assert.AreEqual(1, fired.Count);
        Assert.AreEqual("remind", fired[0].Kind, "due 恰好等于 now 时不得预写 due 台账。");
        Assert.AreEqual("2027-03-29T17:00:00+08:00", fired[0].At);
        var reminders = await ReminderScanProbe.ScanAsync(OpenReminders(database), now);
        Assert.AreEqual(1, reminders.Candidates.Count, "等号不得被抑制：due == now 的提醒必须照常返回。");
        Assert.AreEqual(ReminderKind.Due, reminders.Candidates[0].Kind);
        Assert.AreEqual(item.Id, reminders.Candidates[0].ItemId);
    }

    [TestMethod]
    public async Task SettleAsync_MissedPeriodsWithoutLeadDays_GeneratesWithoutSuppression()
    {
        // M6 窄集情形 4：跨多期但 lead_days=0（无 preparation），任务照常生成、抑制数 0、due 照常。
        await using var database = await CreateMigratedDatabaseAsync();
        var service = OpenRecurrences(database);
        var recurrence = await service.CreateAsync(new RecurrenceDraft
        {
            Template = "{\"text\":\"周四报表\",\"tags\":[]}",
            Rule = "weekly:THU",
            LeadDays = 0,
            NextDue = "2026-01-01T18:00:00+08:00",
        });

        var settled = await service.SettleAsync(DateTimeOffset.Parse("2026-01-22T18:00:00+08:00"));

        Assert.AreEqual(1, settled.GeneratedCount);
        Assert.AreEqual(3, settled.SkippedPeriods);
        Assert.AreEqual(0, SuppressedReminderCountOf(settled));
        Assert.AreEqual("", settled.GeneratedItems.Single().RemindAt);
        Assert.AreEqual(0L, await database.GetCountAsync("reminder_fired"));
        var reminders = await ReminderScanProbe.ScanAsync(
            OpenReminders(database), DateTimeOffset.Parse("2026-01-22T18:00:00+08:00"));
        Assert.AreEqual(1, reminders.Candidates.Count, "无 preparation 时 only due 照常返回。");
        Assert.AreEqual(ReminderKind.Due, reminders.Candidates[0].Kind);
    }

    // ── 月末/跨月/跨年/闰年 characterization（固定 +08；若既有产品已绿则保持诚实分类为初始绿）──

    [TestMethod]
    public async Task SettleAsync_LeapYearFebruaryTwentyNinth_AdvancesToMarchTwentyNinth()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var service = OpenRecurrences(database);
        var recurrence = await service.CreateAsync(new RecurrenceDraft
        {
            Template = "{\"text\":\"月度二十九号\",\"tags\":[]}",
            Rule = "monthly:29",
            NextDue = "2028-02-29T09:00:00+08:00",
        });

        var settled = await service.SettleAsync(DateTimeOffset.Parse("2028-02-29T09:00:00+08:00"));

        Assert.AreEqual(1, settled.GeneratedCount);
        Assert.AreEqual("2028-03-29T09:00:00+08:00", (await service.GetByIdAsync(recurrence.Id))!.NextDue);
    }

    [TestMethod]
    public async Task SettleAsync_NonLeapFebruary_WithMonthlyTwentyNinth_BackGeneratesLatestRealOccurrence()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var service = OpenRecurrences(database);
        var recurrence = await service.CreateAsync(new RecurrenceDraft
        {
            Template = "{\"text\":\"月度二十九号\",\"tags\":[]}",
            Rule = "monthly:29",
            NextDue = "2027-01-29T09:00:00+08:00",
        });

        var settled = await service.SettleAsync(DateTimeOffset.Parse("2027-03-01T09:00:00+08:00"));

        Assert.AreEqual(1, settled.GeneratedCount);
        Assert.AreEqual(1, settled.SkippedPeriods, "非闰年 2 月不存在 29 日，应跳过一期。");
        Assert.AreEqual("2027-01-29T09:00:00+08:00", settled.GeneratedItems[0].DueAt,
            "缺日月份不得吞掉最后一个真实逾期 occurrence，也不得提前生成未来任务。");
        Assert.AreEqual("2027-03-29T09:00:00+08:00", (await service.GetByIdAsync(recurrence.Id))!.NextDue);
        Assert.AreEqual(1, SuppressedReminderCountOf(settled), "无 preparation 时仍应抑制严格过期的 due 首次提醒。");
        var fired = await GetReminderFiredAsync(database);
        Assert.AreEqual(1, fired.Count);
        Assert.AreEqual("due", fired[0].Kind);
        Assert.AreEqual("2027-01-29T09:00:00+08:00", fired[0].At);
        var reminders = await ReminderScanProbe.ScanAsync(
            OpenReminders(database), DateTimeOffset.Parse("2027-03-01T09:00:00+08:00"));
        Assert.AreEqual(0, reminders.Candidates.Count);
    }

    [TestMethod]
    public async Task SettleAsync_WeeklyAcrossYearBoundary_AdvancesToJanuary()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var service = OpenRecurrences(database);
        var recurrence = await service.CreateAsync(new RecurrenceDraft
        {
            Template = "{\"text\":\"周一例会\",\"tags\":[]}",
            Rule = "weekly:MON",
            NextDue = "2026-12-28T18:00:00+08:00",
        });

        var settled = await service.SettleAsync(DateTimeOffset.Parse("2027-01-04T18:00:00+08:00"));

        Assert.AreEqual(1, settled.GeneratedCount);
        Assert.AreEqual("2027-01-04T18:00:00+08:00", settled.GeneratedItems[0].DueAt);
        Assert.AreEqual("2027-01-11T18:00:00+08:00", (await service.GetByIdAsync(recurrence.Id))!.NextDue);
    }

    [TestMethod]
    public async Task SettleAsync_LastWeekdayInLeapFebruary_AdvancesToMarchLastWeekday()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var service = OpenRecurrences(database);
        var recurrence = await service.CreateAsync(new RecurrenceDraft
        {
            Template = "{\"text\":\"月末复盘\",\"tags\":[]}",
            Rule = "monthly:last-FRI",
            NextDue = "2028-02-25T18:00:00+08:00",
        });

        var settled = await service.SettleAsync(DateTimeOffset.Parse("2028-02-25T18:00:00+08:00"));

        Assert.AreEqual(1, settled.GeneratedCount);
        Assert.AreEqual("2028-03-31T18:00:00+08:00", (await service.GetByIdAsync(recurrence.Id))!.NextDue);
    }

    private static int SuppressedReminderCountOf(RecurrenceSettlementResult settled)
    {
        var property = typeof(RecurrenceSettlementResult).GetProperty("SuppressedReminderCount");
        if (property is null || property.GetMethod is null || property.GetMethod.IsStatic ||
            property.PropertyType != typeof(int))
            Assert.Fail("RecurrenceSettlementResult 缺少 public int SuppressedReminderCount，冻结 API 未落地。");
        return (int)property.GetValue(settled)!;
    }

    private static async Task<IReadOnlyList<ReminderFiredRow>> GetReminderFiredAsync(TemporaryV11Database database)
    {
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection(
            $"Data Source={database.Path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT item_id, kind, at, fired_at FROM reminder_fired ORDER BY item_id, kind";
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<ReminderFiredRow>();
        while (await reader.ReadAsync())
        {
            rows.Add(new ReminderFiredRow(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3)));
        }

        return rows;
    }

    private sealed record ReminderFiredRow(string ItemId, string Kind, string At, string FiredAt);

    private static IReminderService OpenReminders(TemporaryV11Database database) =>
        new SiteWindows.Core.SiteWindowsCoreFactory().OpenReminderService(database.Path);

    private static IRecurrenceService OpenRecurrences(TemporaryV11Database database) =>
        new SiteWindows.Core.SiteWindowsCoreFactory().OpenRecurrenceService(database.Path);

    private static IQueryService OpenQueries(TemporaryV11Database database) =>
        new SiteWindows.Core.SiteWindowsCoreFactory().OpenReadOnly(database.Path);

    private static async Task<TemporaryV11Database> CreateMigratedDatabaseAsync()
    {
        var database = await TemporaryV11Database.CreateAsync(includeSample: false);
        await new SiteWindows.Core.SiteWindowsCoreFactory().CreateMigrator(database.Path).MigrateAsync();
        return database;
    }

    private static async Task<List<string>> ReadDistinctTextAsync(TemporaryV11Database database, string sql)
    {
        await using var connection = new SqliteConnection($"Data Source={database.Path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await using var reader = await command.ExecuteReaderAsync();
        var values = new List<string>();
        while (await reader.ReadAsync())
        {
            values.Add(reader.GetString(0));
        }

        return values;
    }
}
