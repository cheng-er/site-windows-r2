using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SiteWindows.Core.Contracts;
using SiteWindows.Core.Models;
using SiteWindows.Core.Tests.Support;

namespace SiteWindows.Core.Tests;

[TestClass]
public sealed class ReminderAndMaintenanceTests
{
    [TestMethod]
    public async Task ScanAsync_ReturnsDueAndPrepareRemindersThatHaveReachedTheirTime()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);
        var item = await writer.CreateAsync(new ItemDraft
        {
            ItemType = "task",
            Text = "协调会准备\r\n第二行不应出现在 Toast 正文",
            DueAt = "2026-08-08T10:00:00+08:00",
            RemindAt = "2026-08-08T08:00:00+08:00",
        });

        var reminders = await OpenReminders(database).ScanAsync(
            DateTimeOffset.Parse("2026-08-08T10:00:00+08:00"));

        Assert.AreEqual(2, reminders.Count);
        var prepare = reminders.Single(reminder => reminder.Kind == ReminderKind.Remind);
        Assert.AreEqual(item.Id, prepare.ItemId);
        Assert.AreEqual("2026-08-08T08:00:00+08:00", prepare.At);
        Assert.AreEqual("该开始准备", prepare.KindLabel);
        Assert.AreEqual("协调会准备", prepare.Summary);
        Assert.AreEqual("今天到期", reminders.Single(reminder => reminder.Kind == ReminderKind.Due).KindLabel);
    }

    [TestMethod]
    public async Task ScanAsync_TreatsLegacyOffsetlessTimesAsChinaTime()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var item = await OpenWriter(database).CreateAsync(new ItemDraft
        {
            ItemType = "task",
            Text = "未带时区的旧时间",
            DueAt = "2026-08-08 09:00",
        });

        var reminders = await OpenReminders(database).ScanAsync(
            DateTimeOffset.Parse("2026-08-08T10:00:00+08:00"));

        Assert.AreEqual(1, reminders.Count);
        Assert.AreEqual(item.Id, reminders[0].ItemId);
    }

    [TestMethod]
    public async Task MarkFiredAsync_IsIdempotentAndSuppressesOnlyTheMatchingReminder()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var item = await OpenWriter(database).CreateAsync(new ItemDraft
        {
            ItemType = "task",
            Text = "标记已弹",
            DueAt = "2026-08-08T10:00:00+08:00",
            RemindAt = "2026-08-08T08:00:00+08:00",
        });
        var reminders = OpenReminders(database);
        var now = DateTimeOffset.Parse("2026-08-08T10:00:00+08:00");
        var outboxCountBeforeMarking = (await database.GetOutboxAsync()).Count;

        await reminders.MarkFiredAsync(item.Id, ReminderKind.Remind, item.RemindAt);
        await reminders.MarkFiredAsync(item.Id, ReminderKind.Remind, item.RemindAt);
        var candidates = await reminders.ScanAsync(now);

        Assert.AreEqual(1L, await database.GetCountAsync("reminder_fired"));
        Assert.AreEqual(outboxCountBeforeMarking, (await database.GetOutboxAsync()).Count);
        Assert.AreEqual(1, candidates.Count);
        Assert.AreEqual(ReminderKind.Due, candidates[0].Kind);
        Assert.AreEqual(1, (await database.GetEditLogsAsync()).Count(log =>
            log.Source == "win"
            && log.Table == "reminder_fired"
            && log.ItemId == item.Id
            && log.Operation == "create"));
    }

    [TestMethod]
    public async Task ScanAsync_WhenTheReminderTimeChanges_UsesTheNewLedgerKeyAndReturnsItAgain()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);
        var item = await writer.CreateAsync(new ItemDraft
        {
            ItemType = "task",
            Text = "改期后再弹",
            DueAt = "2026-08-08T09:00:00+08:00",
        });
        var reminders = OpenReminders(database);
        await reminders.MarkFiredAsync(item.Id, ReminderKind.Due, item.DueAt);

        var changed = await writer.PatchAsync(item.Id, new ItemPatch(new Dictionary<string, object?>
        {
            ["due_at"] = "2026-08-08T11:00:00+08:00",
        }));
        var candidates = await reminders.ScanAsync(DateTimeOffset.Parse("2026-08-08T12:00:00+08:00"));

        Assert.AreEqual("2026-08-08T11:00:00+08:00", changed.DueAt);
        Assert.AreEqual(1, candidates.Count);
        Assert.AreEqual(ReminderKind.Due, candidates[0].Kind);
        Assert.AreEqual(changed.DueAt, candidates[0].At);
    }

    [TestMethod]
    public async Task ScanAsync_ExcludesClosedItemsAndNotesEvenIfLegacyRowsContainTimes()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);
        var closed = await writer.CreateAsync(new ItemDraft
        {
            ItemType = "issue",
            Text = "已闭环问题",
            DueAt = "2026-08-08T09:00:00+08:00",
        });
        await writer.CloseAsync(closed.Id, "已处理", CloseMode.Normal);
        await writer.CreateAsync(new ItemDraft
        {
            ItemType = "task",
            Text = "尚未到点",
            DueAt = "2026-08-08T18:00:00+08:00",
        });
        var note = await writer.CreateAsync(new ItemDraft { ItemType = "note", Text = "旧数据随手记" });
        await database.ExecuteAsync(
            "UPDATE items SET due_at=$dueAt WHERE id=$id",
            ("$dueAt", "2026-08-08T09:00:00+08:00"),
            ("$id", note.Id));

        var candidates = await OpenReminders(database).ScanAsync(
            DateTimeOffset.Parse("2026-08-08T12:00:00+08:00"));

        Assert.AreEqual(0, candidates.Count);
    }

    [TestMethod]
    public async Task BackupAsync_UsesConsistentSnapshotAuditsAndReportsLastBackup()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        await OpenWriter(database).CreateAsync(new ItemDraft { ItemType = "task", Text = "备份一致性" });
        var maintenance = OpenMaintenance(database);
        var outboxCountBeforeBackup = (await database.GetOutboxAsync()).Count;

        var backup = await maintenance.BackupAsync();
        var status = await maintenance.LastBackupAsync();

        Assert.IsTrue(File.Exists(backup.Path));
        Assert.AreEqual(1, backup.BackupCount);
        Assert.AreEqual(1, status.ExistingCount);
        Assert.IsNotNull(status.LastBackupAt);
        Assert.AreEqual(outboxCountBeforeBackup, (await database.GetOutboxAsync()).Count);
        await using var snapshot = new SqliteConnection($"Data Source={backup.Path};Mode=ReadOnly;Pooling=False");
        await snapshot.OpenAsync();
        await using var integrity = snapshot.CreateCommand();
        integrity.CommandText = "PRAGMA integrity_check";
        Assert.AreEqual("ok", (string?)await integrity.ExecuteScalarAsync());
        integrity.CommandText = "SELECT COUNT(*) FROM items";
        Assert.AreEqual(await database.GetCountAsync("items"), Convert.ToInt64(await integrity.ExecuteScalarAsync()));
        Assert.IsTrue((await database.GetEditLogsAsync()).Any(log =>
            log.Source == "win" && log.Table == "meta" && log.Operation == "backup"));
    }

    [TestMethod]
    public async Task BackupAsync_SameDayOverwritesAndRetentionPrunesTheFifteenthSnapshot()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);
        await writer.CreateAsync(new ItemDraft { ItemType = "task", Text = "第一份" });
        var backupDirectory = Path.Combine(Path.GetDirectoryName(database.Path)!, "备份");
        Directory.CreateDirectory(backupDirectory);
        for (var day = 1; day <= 14; day++)
        {
            await File.WriteAllTextAsync(
                Path.Combine(backupDirectory, $"win-console-2000-01-{day:00}.db"),
                "obsolete snapshot");
        }

        var maintenance = OpenMaintenance(database);
        var first = await maintenance.BackupAsync();
        await writer.CreateAsync(new ItemDraft { ItemType = "task", Text = "第二份" });
        var second = await maintenance.BackupAsync();

        Assert.AreEqual(first.Path, second.Path);
        Assert.AreEqual(14, (await maintenance.LastBackupAsync()).ExistingCount);
        Assert.IsFalse(File.Exists(Path.Combine(backupDirectory, "win-console-2000-01-01.db")));
        await using var snapshot = new SqliteConnection($"Data Source={second.Path};Mode=ReadOnly;Pooling=False");
        await snapshot.OpenAsync();
        await using var command = snapshot.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM items";
        Assert.AreEqual(2L, Convert.ToInt64(await command.ExecuteScalarAsync()));
        Assert.AreEqual(2, (await database.GetEditLogsAsync()).Count(log =>
            log.Source == "win" && log.Table == "meta" && log.Operation == "backup"));
    }

    private static IItemWriter OpenWriter(TemporaryV11Database database) =>
        new SiteWindows.Core.SiteWindowsCoreFactory().OpenWriter(database.Path);

    private static IReminderService OpenReminders(TemporaryV11Database database) =>
        new SiteWindows.Core.SiteWindowsCoreFactory().OpenReminderService(database.Path);

    private static IMaintenanceService OpenMaintenance(TemporaryV11Database database) =>
        new SiteWindows.Core.SiteWindowsCoreFactory().OpenMaintenanceService(database.Path);

    private static async Task<TemporaryV11Database> CreateMigratedDatabaseAsync()
    {
        var database = await TemporaryV11Database.CreateAsync(includeSample: false);
        await new SiteWindows.Core.SiteWindowsCoreFactory().CreateMigrator(database.Path).MigrateAsync();
        return database;
    }
}
