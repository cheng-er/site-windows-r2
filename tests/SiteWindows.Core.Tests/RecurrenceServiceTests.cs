using System.Text.Json;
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
}
