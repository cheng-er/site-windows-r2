using System.Text.Json;
using System.Text.RegularExpressions;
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

        var reminders = await ReminderScanProbe.ScanAsync(
            OpenReminders(database), DateTimeOffset.Parse("2026-08-08T10:00:00+08:00"));

        Assert.AreEqual(2, reminders.Candidates.Count);
        var prepare = reminders.Candidates.Single(reminder => reminder.Kind == ReminderKind.Remind);
        Assert.AreEqual(item.Id, prepare.ItemId);
        Assert.AreEqual("2026-08-08T08:00:00+08:00", prepare.At);
        Assert.AreEqual("该开始准备", prepare.KindLabel);
        Assert.AreEqual("协调会准备", prepare.Summary);
        Assert.AreEqual("今天到期", reminders.Candidates.Single(reminder => reminder.Kind == ReminderKind.Due).KindLabel);
        Assert.AreEqual(0, reminders.Skipped.Count);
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

        var reminders = await ReminderScanProbe.ScanAsync(
            OpenReminders(database), DateTimeOffset.Parse("2026-08-08T10:00:00+08:00"));

        Assert.AreEqual(1, reminders.Candidates.Count);
        Assert.AreEqual(item.Id, reminders.Candidates[0].ItemId);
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
        var candidates = await ReminderScanProbe.ScanAsync(reminders, now);

        Assert.AreEqual(1L, await database.GetCountAsync("reminder_fired"));
        Assert.AreEqual(outboxCountBeforeMarking, (await database.GetOutboxAsync()).Count);
        Assert.AreEqual(1, candidates.Candidates.Count);
        Assert.AreEqual(ReminderKind.Due, candidates.Candidates[0].Kind);
        Assert.AreEqual(1, (await database.GetEditLogsAsync()).Count(log =>
            log.Source == "win"
            && log.Table == "reminder_fired"
            && log.ItemId == item.Id
            && log.Operation == "create"));
        Assert.IsFalse(string.IsNullOrWhiteSpace(await ScalarTextAsync(
            database.Path,
            "SELECT batch_id FROM edit_log WHERE tbl='reminder_fired' AND item_id='" + item.Id + "' ORDER BY id DESC LIMIT 1")),
            "Reminder 审计行必须有非空 batch_id。");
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
        var candidates = await ReminderScanProbe.ScanAsync(
            reminders, DateTimeOffset.Parse("2026-08-08T12:00:00+08:00"));

        Assert.AreEqual("2026-08-08T11:00:00+08:00", changed.DueAt);
        Assert.AreEqual(1, candidates.Candidates.Count);
        Assert.AreEqual(ReminderKind.Due, candidates.Candidates[0].Kind);
        Assert.AreEqual(changed.DueAt, candidates.Candidates[0].At);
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

        var candidates = await ReminderScanProbe.ScanAsync(
            OpenReminders(database), DateTimeOffset.Parse("2026-08-08T12:00:00+08:00"));

        Assert.AreEqual(0, candidates.Candidates.Count);
    }

    [TestMethod]
    public async Task ScanAsync_BadDueTimestampSkipsOnlyThatRowAndReportsIt()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);
        var good = await writer.CreateAsync(new ItemDraft
        {
            ItemType = "task",
            Text = "时间正常的任务",
            DueAt = "2026-08-08T09:00:00+08:00",
        });
        await writer.CreateAsync(new ItemDraft
        {
            ItemType = "task",
            Text = "脏 due 的任务",
        });
        await database.ExecuteAsync(
            "UPDATE items SET due_at=$dueAt WHERE text=$text",
            ("$dueAt", "不是合法时间"),
            ("$text", "脏 due 的任务"));

        var result = await ReminderScanProbe.ScanAsync(
            OpenReminders(database), DateTimeOffset.Parse("2026-08-08T12:00:00+08:00"));

        Assert.AreEqual(1, result.Candidates.Count, "坏行只跳过该条，不能中断整轮扫描。");
        Assert.AreEqual(good.Id, result.Candidates[0].ItemId);
        var skipped = result.Skipped.Single(report => report.Kind == ReminderKind.Due);
        Assert.AreEqual(ReminderKind.Due, skipped.Kind);
        Assert.IsFalse(string.IsNullOrWhiteSpace(skipped.Reason), "跳过必须携带可定位的安全原因。");
        Assert.IsFalse(result.Skipped.Any(report => report.ItemId == good.Id), "正常行不得误报跳过。");
    }

    [TestMethod]
    public async Task ScanAsync_BadRemindTimestampSkipsOnlyThatRowAndReportsIt()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);
        var good = await writer.CreateAsync(new ItemDraft
        {
            ItemType = "task",
            Text = "时间正常的任务",
            DueAt = "2026-08-08T09:00:00+08:00",
        });
        await writer.CreateAsync(new ItemDraft
        {
            ItemType = "task",
            Text = "脏 remind 的任务",
        });
        await database.ExecuteAsync(
            "UPDATE items SET remind_at=$remindAt WHERE text=$text",
            ("$remindAt", "完全无效"),
            ("$text", "脏 remind 的任务"));

        var result = await ReminderScanProbe.ScanAsync(
            OpenReminders(database), DateTimeOffset.Parse("2026-08-08T12:00:00+08:00"));

        Assert.AreEqual(1, result.Candidates.Count);
        Assert.AreEqual(good.Id, result.Candidates[0].ItemId);
        var skipped = result.Skipped.Single(report => report.Kind == ReminderKind.Remind);
        Assert.AreEqual(ReminderKind.Remind, skipped.Kind);
        Assert.IsFalse(string.IsNullOrWhiteSpace(skipped.Reason));
        Assert.IsFalse(result.Skipped.Any(report => report.ItemId == good.Id));
    }

    [TestMethod]
    public async Task ScanAsync_MultipleBadRows_AllReportedAndGoodRowsStillReturned()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);
        var good = await writer.CreateAsync(new ItemDraft
        {
            ItemType = "task",
            Text = "时间正常的任务",
            DueAt = "2026-08-08T09:00:00+08:00",
        });
        var badDue = await writer.CreateAsync(new ItemDraft { ItemType = "task", Text = "坏 due 一" });
        var badRemind = await writer.CreateAsync(new ItemDraft { ItemType = "task", Text = "坏 remind 一" });
        await database.ExecuteAsync(
            "UPDATE items SET due_at=$bad WHERE text=$text",
            ("$bad", "完全无效"),
            ("$text", "坏 due 一"));
        await database.ExecuteAsync(
            "UPDATE items SET remind_at=$bad WHERE text=$text",
            ("$bad", "完全无效"),
            ("$text", "坏 remind 一"));

        var result = await ReminderScanProbe.ScanAsync(
            OpenReminders(database), DateTimeOffset.Parse("2026-08-08T12:00:00+08:00"));

        Assert.AreEqual(1, result.Candidates.Count, "好行不受任何坏行影响。");
        Assert.AreEqual(good.Id, result.Candidates[0].ItemId);
        Assert.AreEqual(2, result.Skipped.Count, "每条坏时间戳都必须各自上报。");
        CollectionAssert.AreEquivalent(
            new[] { badDue.Id, badRemind.Id },
            result.Skipped.Select(report => report.ItemId).ToArray());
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
        Assert.IsFalse(string.IsNullOrWhiteSpace(await ScalarTextAsync(
            database.Path,
            "SELECT batch_id FROM edit_log WHERE tbl='meta' AND op='backup' ORDER BY id DESC LIMIT 1")),
            "Maintenance 审计行必须有非空 batch_id。");
    }

    [TestMethod]
    public async Task BackupAsync_SameDayOverwritesAndRetentionPrunesWithinChain()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);
        await writer.CreateAsync(new ItemDraft { ItemType = "task", Text = "第一份" });
        var maintenance = OpenMaintenance(database);

        // CR-024A：先跑一次备份落地链目录（备份\{chainId}\），再往链目录内种旧文件。
        var first = await maintenance.BackupAsync();
        var chainDirectory = Path.GetDirectoryName(first.Path)!;
        for (var day = 1; day <= 14; day++)
        {
            await File.WriteAllTextAsync(
                Path.Combine(chainDirectory, $"win-console-2000-01-{day:00}.db"),
                "obsolete snapshot");
        }

        await writer.CreateAsync(new ItemDraft { ItemType = "task", Text = "第二份" });
        var second = await maintenance.BackupAsync();

        // 同日覆盖：两次备份落同一路径，不新增文件。
        Assert.AreEqual(first.Path, second.Path);
        // 保留策略只在本链内：链内今日 1 份 + 种入 14 份 = 15，裁到 14，最旧的被清。
        Assert.AreEqual(14, (await maintenance.LastBackupAsync()).ExistingCount);
        Assert.IsFalse(File.Exists(Path.Combine(chainDirectory, "win-console-2000-01-01.db")));
        Assert.IsTrue(File.Exists(Path.Combine(chainDirectory, "win-console-2000-01-02.db")));
        await using var snapshot = new SqliteConnection($"Data Source={second.Path};Mode=ReadOnly;Pooling=False");
        await snapshot.OpenAsync();
        await using var command = snapshot.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM items";
        Assert.AreEqual(2L, Convert.ToInt64(await command.ExecuteScalarAsync()));
        Assert.AreEqual(2, (await database.GetEditLogsAsync()).Count(log =>
            log.Source == "win" && log.Table == "meta" && log.Operation == "backup"));
    }

    [TestMethod]
    public async Task BackupAsync_WritesIntoAPerChainSubdirectory()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var rootBackupDirectory = Path.Combine(Path.GetDirectoryName(database.Path)!, "备份");

        var backup = await OpenMaintenance(database).BackupAsync();

        var relative = Path.GetRelativePath(rootBackupDirectory, backup.Path);
        var segments = relative.Split(Path.DirectorySeparatorChar);
        Assert.AreEqual(2, segments.Length, "备份必须落在备份目录下的链子目录中。");
        Assert.IsTrue(Regex.IsMatch(segments[0], "^[0-9a-f]{16}$"), $"链目录名应为 16 位小写十六进制：{segments[0]}");
        var expectedDate = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd");
        StringAssert.Contains(segments[1], expectedDate);
        Assert.IsTrue(File.Exists(backup.Path));
        Assert.AreEqual(0, Directory.EnumerateFiles(rootBackupDirectory).Count(), "根备份目录不得出现任何直接文件。");
    }

    [TestMethod]
    public async Task BackupAsync_TwoDatabasesInOneDirectoryDoNotShareAChain()
    {
        using var workspace = new TempDirectory();
        var firstPath = Path.Combine(workspace.Path, "a.db");
        var secondPath = Path.Combine(workspace.Path, "b.db");
        await CreateMinimalDatabaseAsync(firstPath);
        await CreateMinimalDatabaseAsync(secondPath);
        var factory = new SiteWindows.Core.SiteWindowsCoreFactory();

        var firstBackup = await factory.OpenMaintenanceService(firstPath).BackupAsync();
        var secondBackup = await factory.OpenMaintenanceService(secondPath).BackupAsync();

        Assert.AreNotEqual(
            Path.GetDirectoryName(firstBackup.Path),
            Path.GetDirectoryName(secondBackup.Path),
            "同目录下的两个库必须各自独立成链，互不覆盖。");
        Assert.IsTrue(File.Exists(firstBackup.Path));
        Assert.IsTrue(File.Exists(secondBackup.Path));
    }

    [TestMethod]
    public async Task BackupAsync_ReusesTheSameChainAcrossServiceInstances()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var first = await OpenMaintenance(database).BackupAsync();
        var seedBefore = await database.GetMetaAsync("backup_chain_seed");
        var second = await OpenMaintenance(database).BackupAsync();

        Assert.AreEqual(
            Path.GetDirectoryName(first.Path),
            Path.GetDirectoryName(second.Path),
            "同一库的新服务实例必须沿用同一链。");
        Assert.AreEqual(seedBefore, await database.GetMetaAsync("backup_chain_seed"), "种子必须一次生成、永不改写。");
        Assert.AreEqual(1L, await SeedRowCountAsync(database.Path));
    }

    [TestMethod]
    public async Task BackupAsync_IgnoresLegacyFilesInTheRootBackupDirectory()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var rootBackupDirectory = Path.Combine(Path.GetDirectoryName(database.Path)!, "备份");
        Directory.CreateDirectory(rootBackupDirectory);
        var legacyPaths = new[]
        {
            Path.Combine(rootBackupDirectory, "console-2026-08-08.db"),
            Path.Combine(rootBackupDirectory, "win-console-2026-08-08.db"),
            Path.Combine(rootBackupDirectory, "console-2026-08-08.db-wal"),
        };
        foreach (var path in legacyPaths)
        {
            await File.WriteAllTextAsync(path, "legacy");
        }

        var backup = await OpenMaintenance(database).BackupAsync();

        Assert.AreEqual(1, backup.BackupCount, "计数只在本链目录内生效。");
        foreach (var path in legacyPaths)
        {
            Assert.IsTrue(File.Exists(path), $"历史文件不得被移动、改名或删除：{path}");
        }
    }

    [TestMethod]
    public async Task BackupAsync_RetentionAppliesWithinTheChainOnly()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var rootBackupDirectory = Path.Combine(Path.GetDirectoryName(database.Path)!, "备份");
        Directory.CreateDirectory(rootBackupDirectory);
        var legacyPaths = new[]
        {
            Path.Combine(rootBackupDirectory, "console-2026-08-08.db"),
            Path.Combine(rootBackupDirectory, "win-console-2026-08-08.db"),
            Path.Combine(rootBackupDirectory, "console-2026-08-08.db-wal"),
        };
        foreach (var path in legacyPaths)
        {
            await File.WriteAllTextAsync(path, "legacy");
        }
        var maintenance = OpenMaintenance(database);
        var first = await maintenance.BackupAsync();
        var chainDirectory = Path.GetDirectoryName(first.Path)!;
        for (var day = 1; day <= 14; day++)
        {
            await File.WriteAllTextAsync(
                Path.Combine(chainDirectory, $"win-console-2000-01-{day:00}.db"),
                "obsolete snapshot");
        }

        var second = await maintenance.BackupAsync();

        Assert.AreEqual(14, Directory.GetFiles(chainDirectory, "win-console-*.db").Length, "保留只在本链目录内生效。");
        Assert.IsFalse(File.Exists(Path.Combine(chainDirectory, "win-console-2000-01-01.db")), "最旧链内快照应被清理。");
        Assert.AreEqual(1, second.PrunedCount);
        foreach (var path in legacyPaths)
        {
            Assert.IsTrue(File.Exists(path), "根目录历史文件不得被清理。");
        }
    }

    [TestMethod]
    public async Task LastBackupAsync_WithoutAnyBackupReportsNothingAndWritesNothing()
    {
        await using var database = await CreateMigratedDatabaseAsync();

        var status = await OpenMaintenance(database).LastBackupAsync();

        Assert.IsNull(status.LastBackupAt);
        Assert.AreEqual(0, status.ExistingCount);
        Assert.AreEqual(0L, await SeedRowCountAsync(database.Path), "只读路径不得写入种子。");
    }

    [TestMethod]
    public async Task BackupAsync_LeavesNoManifestAndAuditCarriesRunId()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var backup = await OpenMaintenance(database).BackupAsync();
        var chainDirectory = Path.GetDirectoryName(backup.Path)!;

        Assert.IsFalse(
            Directory.EnumerateFiles(chainDirectory).Any(p =>
                Path.GetFileName(p).EndsWith(".manifest.json", StringComparison.Ordinal)),
            "备份成功后不得留下 manifest。");
        var audit = (await database.GetEditLogsAsync()).Single(log =>
            log.Source == "win" && log.Table == "meta" && log.Operation == "backup");
        StringAssert.Contains(audit.NewValue, "\"run\":", "审计必须带 backup_run_id。");
        Assert.AreEqual("success", audit.Result);
    }

    [TestMethod]
    public async Task ReconcileBackupsAsync_BackfillsAnOrphanBackup()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var maintenance = OpenMaintenance(database);
        var first = await maintenance.BackupAsync();
        var chainDirectory = Path.GetDirectoryName(first.Path)!;

        // 模拟「文件已落地、审计未提交」的崩溃：手工种一份 manifest + 对应备份文件。
        var orphanRunId = Guid.NewGuid().ToString("N");
        const string orphanFile = "win-console-2000-01-02.db";
        await File.WriteAllTextAsync(Path.Combine(chainDirectory, orphanFile), "orphan snapshot");
        await SeedManifestAsync(chainDirectory, orphanRunId, orphanFile);

        var result = await maintenance.ReconcileBackupsAsync();

        Assert.AreEqual(1, result.Backfilled);
        Assert.AreEqual(0, result.Cleaned);
        Assert.IsFalse(
            Directory.EnumerateFiles(chainDirectory).Any(p =>
                Path.GetFileName(p).EndsWith(".manifest.json", StringComparison.Ordinal)),
            "补记后 manifest 应被清除。");
        var reconciled = (await database.GetEditLogsAsync())
            .Where(log => log.Operation == "backup" && log.Result == "reconciled")
            .ToArray();
        Assert.AreEqual(1, reconciled.Length, "应恰好补记一条 reconciled 审计。");
        StringAssert.Contains(reconciled[0].NewValue, orphanRunId);
        StringAssert.Contains(reconciled[0].NewValue, "\"reconciled\":true");
    }

    [TestMethod]
    public async Task ReconcileBackupsAsync_IsIdempotent()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var maintenance = OpenMaintenance(database);
        var first = await maintenance.BackupAsync();
        var chainDirectory = Path.GetDirectoryName(first.Path)!;
        var orphanRunId = Guid.NewGuid().ToString("N");
        const string orphanFile = "win-console-2000-01-02.db";
        await File.WriteAllTextAsync(Path.Combine(chainDirectory, orphanFile), "orphan snapshot");
        await SeedManifestAsync(chainDirectory, orphanRunId, orphanFile);

        var firstPass = await maintenance.ReconcileBackupsAsync();
        var secondPass = await maintenance.ReconcileBackupsAsync();

        Assert.AreEqual(1, firstPass.Backfilled);
        Assert.AreEqual(0, secondPass.Backfilled);
        Assert.AreEqual(0, secondPass.Cleaned);
    }

    [TestMethod]
    public async Task ReconcileBackupsAsync_DropsManifestWithoutAFile()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var maintenance = OpenMaintenance(database);
        var first = await maintenance.BackupAsync();
        var chainDirectory = Path.GetDirectoryName(first.Path)!;
        var before = (await database.GetEditLogsAsync()).Count(log => log.Operation == "backup");

        // 崩溃在「manifest 已写、File.Move 未发生」之间：只有 manifest，没有对应文件。
        await SeedManifestAsync(chainDirectory, Guid.NewGuid().ToString("N"), "win-console-2000-01-05.db");

        var result = await maintenance.ReconcileBackupsAsync();

        Assert.AreEqual(0, result.Backfilled);
        Assert.AreEqual(1, result.Cleaned);
        Assert.AreEqual(before, (await database.GetEditLogsAsync()).Count(log => log.Operation == "backup"),
            "无对应文件不得补记。");
        Assert.IsFalse(
            Directory.EnumerateFiles(chainDirectory).Any(p =>
                Path.GetFileName(p).EndsWith(".manifest.json", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task ReconcileBackupsAsync_DropsManifestForAlreadyAuditedRun()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var maintenance = OpenMaintenance(database);
        var backup = await maintenance.BackupAsync();
        var chainDirectory = Path.GetDirectoryName(backup.Path)!;
        var audit = (await database.GetEditLogsAsync()).Single(log => log.Operation == "backup");
        var run = JsonDocument.Parse(audit.NewValue).RootElement.GetProperty("run").GetString()!;

        // 崩溃在「审计已提交、manifest 未删」之间：重新种回该 run 的 manifest（文件仍在）。
        await SeedManifestAsync(chainDirectory, run, Path.GetFileName(backup.Path));
        var before = (await database.GetEditLogsAsync()).Count(log => log.Operation == "backup");

        var result = await maintenance.ReconcileBackupsAsync();

        Assert.AreEqual(0, result.Backfilled);
        Assert.AreEqual(1, result.Cleaned);
        Assert.AreEqual(before, (await database.GetEditLogsAsync()).Count(log => log.Operation == "backup"),
            "不得重复插入审计。");
    }

    [TestMethod]
    public async Task ReconcileBackupsAsync_WithoutAnySeedIsNoOp()
    {
        await using var database = await CreateMigratedDatabaseAsync();

        var result = await OpenMaintenance(database).ReconcileBackupsAsync();

        Assert.AreEqual(0, result.Backfilled);
        Assert.AreEqual(0, result.Cleaned);
        Assert.AreEqual(0L, await SeedRowCountAsync(database.Path), "对账不得创建种子。");
    }

    private static async Task SeedManifestAsync(string chainDirectory, string backupRunId, string fileName)
    {
        var manifest = new SiteWindows.Core.Internal.BackupManifest(
            backupRunId,
            Path.GetFileName(chainDirectory),
            fileName,
            "0",
            0,
            "2000-01-02T00:00:00.000+08:00");
        await File.WriteAllTextAsync(
            Path.Combine(chainDirectory, $".{backupRunId}.manifest.json"),
            JsonSerializer.Serialize(manifest));
    }

    private static async Task<long> SeedRowCountAsync(string path)
    {
        await using var connection = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM meta WHERE k='backup_chain_seed'";
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private static async Task<string> ScalarTextAsync(string path, string sql)
    {
        await using var connection = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(await command.ExecuteScalarAsync()) ?? "";
    }

    private static async Task CreateMinimalDatabaseAsync(string path)
    {
        await using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE meta (k TEXT PRIMARY KEY, v TEXT NOT NULL);
            CREATE TABLE edit_log (
              id INTEGER PRIMARY KEY AUTOINCREMENT, at TEXT NOT NULL,
              source TEXT NOT NULL, tbl TEXT NOT NULL, item_id TEXT NOT NULL,
              field TEXT NOT NULL DEFAULT '', op TEXT NOT NULL DEFAULT 'update',
              old_value TEXT NOT NULL DEFAULT '', new_value TEXT NOT NULL DEFAULT '',
              result TEXT NOT NULL DEFAULT 'success',
              batch_id TEXT NOT NULL DEFAULT ''
            );
            INSERT INTO meta(k, v) VALUES('schema_version', '1.1');
            """;
        await command.ExecuteNonQueryAsync();
    }

    private sealed class TempDirectory : IDisposable
    {
        public TempDirectory()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "SiteWindows.Core.Tests",
                "BackupChain",
                Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            if (Directory.Exists(Path))
            {
                Directory.Delete(Path, recursive: true);
            }
        }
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

/// <summary>
/// B1/R5 统一 scan probe：对实例实际 public ScanAsync(DateTimeOffset, CancellationToken) 反射调用并真实 await；
/// 结果必须有 public Candidates 与 Skipped，缺任一立即失败，绝不默认 0/空。
/// </summary>
internal static class ReminderScanProbe
{
    public static async Task<ScanOutcome> ScanAsync(IReminderService service, DateTimeOffset now)
    {
        var method = service.GetType().GetMethod(
            "ScanAsync", new[] { typeof(DateTimeOffset), typeof(CancellationToken) });
        if (method is null || !method.IsPublic || method.IsStatic)
            Assert.Fail("IReminderService.ScanAsync(DateTimeOffset, CancellationToken) 缺失，冻结 API 未落地。");
        var invoked = method.Invoke(service, new object[] { now, CancellationToken.None });
        Assert.IsNotNull(invoked, "ScanAsync 不得返回 null。");
        var task = (Task)invoked!;
        await task;
        var result = task.GetType().GetProperty("Result")?.GetValue(task);
        Assert.IsNotNull(result, "ScanAsync 结果不得为 null。");
        var candidatesProperty = result!.GetType().GetProperty("Candidates");
        var skippedProperty = result.GetType().GetProperty("Skipped");
        if (candidatesProperty is null || candidatesProperty.GetMethod is null || candidatesProperty.GetMethod.IsStatic ||
            skippedProperty is null || skippedProperty.GetMethod is null || skippedProperty.GetMethod.IsStatic)
            Assert.Fail("ScanAsync 结果缺少 public Candidates/Skipped，冻结 API 未落地。");
        var candidatesValue = candidatesProperty.GetValue(result);
        Assert.IsInstanceOfType(candidatesValue, typeof(IReadOnlyList<ReminderCandidate>),
            "ScanAsync 结果的 Candidates 必须是 IReadOnlyList<ReminderCandidate>。");
        var candidates = (IReadOnlyList<ReminderCandidate>)candidatesValue!;
        var skippedValue = skippedProperty.GetValue(result);
        Assert.IsInstanceOfType(skippedValue, typeof(System.Collections.IEnumerable),
            "ScanAsync 结果的 Skipped 必须是可枚举列表。");
        var reports = new List<SkippedReport>();
        foreach (var element in (System.Collections.IEnumerable)skippedValue!)
        {
            var itemIdProperty = element.GetType().GetProperty("ItemId");
            var kindProperty = element.GetType().GetProperty("Kind");
            var reasonProperty = element.GetType().GetProperty("Reason");
            if (itemIdProperty is null || kindProperty is null || reasonProperty is null ||
                itemIdProperty.GetMethod is null || kindProperty.GetMethod is null || reasonProperty.GetMethod is null)
                Assert.Fail("ScanAsync 的 Skipped 元素缺少 public ItemId/Kind/Reason，冻结 API 未落地。");
            reports.Add(new SkippedReport(
                (string)itemIdProperty.GetValue(element)!,
                (ReminderKind)kindProperty.GetValue(element)!,
                (string)reasonProperty.GetValue(element)!));
        }

        return new ScanOutcome(candidates, reports);
    }

    public sealed record ScanOutcome(
        IReadOnlyList<ReminderCandidate> Candidates,
        IReadOnlyList<SkippedReport> Skipped);

    public sealed record SkippedReport(string ItemId, ReminderKind Kind, string Reason);
}
