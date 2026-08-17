using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SiteWindows.Core.Contracts;
using SiteWindows.Core.Models;
using SiteWindows.Core.Tests.Support;

namespace SiteWindows.Core.Tests;

[TestClass]
public sealed class WritePathTests
{
    [DataTestMethod]
    [DataRow("due_at")]
    [DataRow("remind_at")]
    [DataRow("planned_date")]
    public async Task CreateAsync_NoteWithAnyForbiddenTimeField_Rejects(string field)
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);

        var draft = field switch
        {
            "due_at" => new ItemDraft
            {
                ItemType = "note",
                Text = "现场随手记",
                DueAt = "2026-08-10T09:00:00+08:00",
            },
            "remind_at" => new ItemDraft
            {
                ItemType = "note",
                Text = "现场随手记",
                RemindAt = "2026-08-10T09:00:00+08:00",
            },
            "planned_date" => new ItemDraft
            {
                ItemType = "note",
                Text = "现场随手记",
                PlannedDate = "2026-08-10",
            },
            _ => throw new ArgumentOutOfRangeException(nameof(field)),
        };

        var exception = await Assert.ThrowsExceptionAsync<ArgumentException>(() => writer.CreateAsync(draft));

        StringAssert.Contains(exception.Message, field);
        Assert.AreEqual(0L, await database.GetCountAsync("items"));
    }

    [DataTestMethod]
    [DataRow("status", "跟进中")]
    [DataRow("priority", "跟进")]
    [DataRow("result", "已处理")]
    [DataRow("owner", "施工单位")]
    [DataRow("pending_decision", "1")]
    public async Task PatchAsync_NoteForbiddenOrRemovedFields_Rejects(string field, string value)
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);
        var note = await writer.CreateAsync(new ItemDraft { ItemType = "note", Text = "原始记录" });

        var exception = await Assert.ThrowsExceptionAsync<ArgumentException>(() => writer.PatchAsync(
            note.Id,
            new ItemPatch(new Dictionary<string, object?> { [field] = value })));

        StringAssert.Contains(exception.Message, field);
    }

    [DataTestMethod]
    [DataRow("issue", "due_updated_at")]
    [DataRow("issue", "remind_updated_at")]
    [DataRow("task", "due_updated_at")]
    [DataRow("task", "remind_updated_at")]
    [DataRow("note", "due_updated_at")]
    [DataRow("note", "remind_updated_at")]
    public async Task PatchAsync_DerivedTimestampDirectWrite_RejectsForEveryItemType(
        string itemType,
        string field)
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);
        var item = await writer.CreateAsync(new ItemDraft
        {
            ItemType = itemType,
            Text = "测试事项",
        });

        var exception = await Assert.ThrowsExceptionAsync<ArgumentException>(() => writer.PatchAsync(
            item.Id,
            new ItemPatch(new Dictionary<string, object?> { [field] = "2026-08-08T09:00:00+08:00" })));

        StringAssert.Contains(exception.Message, field);
    }

    [DataTestMethod]
    [DataRow("item_type", "note")]
    [DataRow("canonical_type", "WORK_NOTE")]
    public async Task PatchAsync_CanonicalTypeMutationIsRejectedWithoutWritingAnyPartialChange(
        string field,
        string value)
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);
        var task = await writer.CreateAsync(new ItemDraft
        {
            ItemType = "task",
            CanonicalType = "WORK_TASK",
            Text = "不可变类型",
        });
        var outboxBefore = (await database.GetOutboxAsync()).Count;

        var exception = await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => writer.PatchAsync(
            task.Id,
            new ItemPatch(new Dictionary<string, object?> { [field] = value })));

        StringAssert.Contains(exception.Message, "immutable");
        var unchanged = (await OpenQueries(database).GetAllAsync()).Single(item => item.Id == task.Id);
        Assert.AreEqual("task", unchanged.ItemType);
        Assert.AreEqual("WORK_TASK", unchanged.CanonicalType);
        Assert.AreEqual("不可变类型", unchanged.Text);
        Assert.AreEqual(outboxBefore, (await database.GetOutboxAsync()).Count);
    }

    [TestMethod]
    public async Task PatchAsync_ClosingWithoutResult_RejectsWithContractMessage()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);
        var task = await writer.CreateAsync(new ItemDraft { ItemType = "task", Text = "待闭环任务" });

        var exception = await Assert.ThrowsExceptionAsync<ArgumentException>(() => writer.PatchAsync(
            task.Id,
            new ItemPatch(new Dictionary<string, object?> { ["status"] = "已闭环" })));

        Assert.AreEqual("闭环必须写结果", exception.Message);
    }

    [TestMethod]
    public async Task Issue_DefaultsCategoryAndSeverity_AndRejectsEmptyCategoryOnPatch()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);

        var issue = await writer.CreateAsync(new ItemDraft { ItemType = "issue", Text = "安全问题" });

        Assert.AreEqual("安全", issue.Category);
        Assert.AreEqual("一般", issue.Severity);
        var exception = await Assert.ThrowsExceptionAsync<ArgumentException>(() => writer.PatchAsync(
            issue.Id,
            new ItemPatch(new Dictionary<string, object?> { ["category"] = "" })));
        StringAssert.Contains(exception.Message, "category");

        var invalidCategory = await Assert.ThrowsExceptionAsync<ArgumentException>(() => writer.PatchAsync(
            issue.Id,
            new ItemPatch(new Dictionary<string, object?> { ["category"] = "待确认" })));
        StringAssert.Contains(invalidCategory.Message, "category");
    }

    [TestMethod]
    public async Task CreateAsync_GeneratesPcIdAndContractDefaults()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var task = await OpenWriter(database).CreateAsync(new ItemDraft
        {
            ItemType = "task",
            Text = "默认值任务",
        });

        Assert.IsTrue(Regex.IsMatch(task.Id, "^pc-\\d{13}-[a-z0-9]{5}$"), task.Id);
        Assert.AreEqual("pc", task.CreatedBy);
        Assert.AreEqual("未处理", task.Status);
        Assert.AreEqual("跟进", task.Priority);
        Assert.AreEqual(1, task.SyncRev);
        StringAssert.EndsWith(task.CreatedAt, "+08:00");
    }

    [TestMethod]
    public async Task CreateAsync_SiteIssueOutboxCarriesCategoryLifecycleAndInitialVersions()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var issue = await OpenWriter(database).CreateAsync(new ItemDraft
        {
            ItemType = "issue",
            CanonicalType = "SITE_ISSUE",
            CanonicalStatus = "FOLLOW_UP",
            Text = "issue created on PC",
            Category = "\u5b89\u5168",
            BusinessDate = "2026-08-13",
            DueAt = "2026-08-14T09:00:00+08:00",
            RemindAt = "2026-08-14T08:00:00+08:00",
        });

        var create = (await database.GetOutboxAsync()).Single(row => row.Event == "create");
        using var document = JsonDocument.Parse(create.Payload);
        var payload = document.RootElement;

        Assert.AreEqual(issue.Id, create.ItemId);
        Assert.AreEqual("issue", payload.GetProperty("item_type").GetString());
        Assert.AreEqual("SITE_ISSUE", payload.GetProperty("canonical_type").GetString());
        Assert.AreEqual("FOLLOW_UP", payload.GetProperty("canonical_status").GetString());
        Assert.AreEqual("\u8ddf\u8fdb\u4e2d", payload.GetProperty("status").GetString());
        Assert.AreEqual("\u5b89\u5168", payload.GetProperty("category").GetString());
        Assert.AreEqual("2026-08-13", payload.GetProperty("business_date").GetString());
        Assert.AreEqual("pc", payload.GetProperty("created_by").GetString());
        Assert.AreEqual(issue.CreatedAt, payload.GetProperty("created_at").GetString());
        Assert.IsTrue(payload.GetProperty("created_at_ms").GetInt64() > 0);
        Assert.IsTrue(payload.GetProperty("updated_at_ms").GetInt64() > 0);
        Assert.AreEqual(issue.DueAt, payload.GetProperty("due_at").GetString());
        Assert.IsTrue(payload.GetProperty("due_updated_at_ms").GetInt64() > 0);
        Assert.AreEqual(issue.RemindAt, payload.GetProperty("remind_at").GetString());
        Assert.IsTrue(payload.GetProperty("remind_updated_at_ms").GetInt64() > 0);
    }

    [TestMethod]
    public async Task CreateAsync_EmptyScheduleStillCarriesAnExplicitMillisecondBaseline()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var task = await OpenWriter(database).CreateAsync(new ItemDraft
        {
            ItemType = "task",
            Text = "empty schedule baseline",
        });
        var create = (await database.GetOutboxAsync()).Single(row => row.Event == "create");
        using var payload = JsonDocument.Parse(create.Payload);

        Assert.AreEqual("", payload.RootElement.GetProperty("due_at").GetString());
        Assert.AreEqual("", payload.RootElement.GetProperty("remind_at").GetString());
        Assert.AreEqual(task.CreatedAtMillis, payload.RootElement.GetProperty("due_updated_at_ms").GetInt64());
        Assert.AreEqual(task.CreatedAtMillis, payload.RootElement.GetProperty("remind_updated_at_ms").GetInt64());
        Assert.IsTrue(payload.RootElement.GetProperty("due_updated_at").GetString()!.Length > 0);
        Assert.IsTrue(payload.RootElement.GetProperty("remind_updated_at").GetString()!.Length > 0);
    }

    [TestMethod]
    public async Task CreateAsync_PurePhotoRejectsForeignRecordPathsAndPromoteCarriesTheGoldenArray()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);
        using var golden = JsonDocument.Parse(ReadGoldenPurePhotoCreateFixture());
        var expected = golden.RootElement.GetProperty("events").EnumerateArray()
            .Single(entry => entry.GetProperty("item_id").GetString() == "pc-photo-note")
            .GetProperty("payload");
        var goldenPhotos = expected.GetProperty("photos").EnumerateArray()
            .Select(photo => photo.GetString()!)
            .ToArray();
        var businessDate = expected.GetProperty("business_date").GetString()!;

        // The golden paths name pc-photo-note, which is never this generated record's id.
        // Android's create parser rejects such a wrong-record path as malformed, so Windows
        // must not write that outbox in the first place.
        var rejected = await Assert.ThrowsExceptionAsync<ArgumentException>(() => writer.CreateAsync(new ItemDraft
        {
            ItemType = "note",
            CanonicalType = "WORK_NOTE",
            Text = "",
            Photos = JsonSerializer.Serialize(goldenPhotos),
            BusinessDate = businessDate,
        }));
        StringAssert.Contains(rejected.Message, "原图");
        Assert.AreEqual(0L, await database.GetCountAsync("items"));
        Assert.AreEqual(0L, await database.GetCountAsync("sync_outbox"));

        // The same pure-photo golden is accepted when the paths name the record's own downlink
        // identity (the origin_ref Android sees for a mobile-linked record).
        var item = await writer.CreateAsync(new ItemDraft
        {
            ItemType = "note",
            CanonicalType = "WORK_NOTE",
            Text = "",
            Photos = JsonSerializer.Serialize(goldenPhotos),
            BusinessDate = businessDate,
            OriginRef = "pc-photo-note",
        });
        CollectionAssert.AreEqual(
            goldenPhotos,
            JsonDocument.Parse(item.Photos).RootElement.EnumerateArray().Select(photo => photo.GetString()!).ToArray());

        // The array contract then reaches the wire unchanged through the promote payload.
        var promotion = await writer.PromoteAsync(item.Id, new PromotionDraft());
        var promote = (await database.GetOutboxAsync()).Single(row => row.Event == "promote");
        using var payloadDocument = JsonDocument.Parse(promote.Payload);
        Assert.AreEqual(promotion.Task.Id, promote.ItemId);
        Assert.AreEqual("", payloadDocument.RootElement.GetProperty("text").GetString());
        Assert.AreEqual(businessDate, payloadDocument.RootElement.GetProperty("business_date").GetString());
        CollectionAssert.AreEqual(
            goldenPhotos,
            payloadDocument.RootElement.GetProperty("photos").EnumerateArray().Select(photo => photo.GetString()!).ToArray());
    }

    [TestMethod]
    public async Task CreateAsync_RejectsAnEmptyBodyWithoutAnyPhoto()
    {
        await using var database = await CreateMigratedDatabaseAsync();

        var exception = await Assert.ThrowsExceptionAsync<ArgumentException>(() => OpenWriter(database)
            .CreateAsync(new ItemDraft { ItemType = "note", Text = "", Photos = "[]" }));

        StringAssert.Contains(exception.Message, "text");
        Assert.AreEqual(0L, await database.GetCountAsync("items"));
    }

    [DataTestMethod]
    [DataRow("[1]", "非空字符串")]
    [DataRow("[null]", "非空字符串")]
    [DataRow("[\"../escape.jpg\"]", "路径")]
    [DataRow("[\"2026-08-13/原图/other-record/01.jpg\"]", "路径")]
    [DataRow("[\"工地记录/2026-08-13/原图/x/01.jpg\"]", "路径")]
    [DataRow("[\"/absolute/2026-08-13/原图/x/01.jpg\"]", "路径")]
    [DataRow("[\"http://evil/x.jpg\"]", "路径")]
    [DataRow("[\"2026-08-13/原图/record/01.jpg/extra\"]", "路径")]
    public async Task CreateAsync_RejectsNonStringTraversalAndNonCanonicalPhotoElements(string photos, string marker)
    {
        await using var database = await CreateMigratedDatabaseAsync();

        var exception = await Assert.ThrowsExceptionAsync<ArgumentException>(() => OpenWriter(database)
            .CreateAsync(new ItemDraft
            {
                ItemType = "issue",
                CanonicalType = "SITE_ISSUE",
                Text = "",
                Photos = photos,
                BusinessDate = "2026-08-13",
                OriginRef = "sj-record",
            }));

        StringAssert.Contains(exception.Message, marker);
        Assert.AreEqual(0L, await database.GetCountAsync("items"), "拒绝的照片路径不得留下任何行。");
        Assert.AreEqual(0L, await database.GetCountAsync("sync_outbox"), "拒绝的照片路径不得写出 outbox。");
    }

    [TestMethod]
    public async Task PromoteAsync_RejectsMalformedSourcePhotoReferencesWithoutCreatingATask()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);
        var note = await writer.CreateAsync(new ItemDraft
        {
            ItemType = "note",
            Text = "源随手记",
            Photos = "[\"2026-08-13/原图/sj-traversal-source/01.jpg\"]",
            OriginRef = "sj-traversal-source",
            BusinessDate = "2026-08-13",
        });
        // Legacy/corrupt rows bypass the writer; a promotion must still refuse to copy a
        // traversal reference into the new task's payload.
        await database.ExecuteAsync(
            "UPDATE items SET photos=$photos WHERE id=$id",
            ("$photos", "[\"../traversal.jpg\"]"),
            ("$id", note.Id));

        var exception = await Assert.ThrowsExceptionAsync<ArgumentException>(() =>
            writer.PromoteAsync(note.Id, new PromotionDraft()));

        StringAssert.Contains(exception.Message, "photos");
        Assert.AreEqual(1L, await database.GetCountAsync("items"));
        Assert.AreEqual(0L, await database.GetCountAsync("sync_outbox"));
        var retained = (await OpenQueries(database).GetAllAsync()).Single();
        Assert.AreEqual(0, retained.Archived, "失败事务不得归档源随手记。");
        Assert.AreEqual("", retained.PromotedTo);
    }

    [TestMethod]
    public async Task PatchAsync_TaskWithInvalidStatus_Rejects()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);
        var task = await writer.CreateAsync(new ItemDraft { ItemType = "task", Text = "状态校验" });

        var exception = await Assert.ThrowsExceptionAsync<ArgumentException>(() => writer.PatchAsync(
            task.Id,
            new ItemPatch(new Dictionary<string, object?> { ["status"] = "DONE" })));

        StringAssert.Contains(exception.Message, "status");
    }

    [TestMethod]
    public async Task PatchAsync_DueChange_RefreshesDerivedTimestampAndNeverLetsCallerSetIt()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);
        var task = await writer.CreateAsync(new ItemDraft
        {
            ItemType = "task",
            Text = "排期任务",
            DueAt = "2026-08-09T09:00:00+08:00",
        });
        await database.ExecuteAsync(
            "UPDATE items SET due_updated_at='old-stamp' WHERE id=$id",
            ("$id", task.Id));

        var changed = await writer.PatchAsync(
            task.Id,
            new ItemPatch(new Dictionary<string, object?>
            {
                ["due_at"] = "2026-08-10T09:00:00+08:00",
            }));

        Assert.AreEqual("2026-08-10T09:00:00+08:00", changed.DueAt);
        Assert.AreNotEqual("old-stamp", changed.DueUpdatedAt);
        StringAssert.EndsWith(changed.DueUpdatedAt, "+08:00");
    }

    [TestMethod]
    public async Task PatchAsync_RemindChange_RefreshesItsDerivedTimestamp()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);
        var task = await writer.CreateAsync(new ItemDraft
        {
            ItemType = "task",
            Text = "提醒任务",
            RemindAt = "2026-08-09T08:00:00+08:00",
        });
        await database.ExecuteAsync(
            "UPDATE items SET remind_updated_at='old-remind-stamp' WHERE id=$id",
            ("$id", task.Id));

        var changed = await writer.PatchAsync(
            task.Id,
            new ItemPatch(new Dictionary<string, object?>
            {
                ["remind_at"] = "2026-08-10T08:00:00+08:00",
            }));

        Assert.AreEqual("2026-08-10T08:00:00+08:00", changed.RemindAt);
        Assert.AreNotEqual("old-remind-stamp", changed.RemindUpdatedAt);
        StringAssert.EndsWith(changed.RemindUpdatedAt, "+08:00");
    }

    [TestMethod]
    public async Task PatchAsync_DueAndRemindVersionsRemainStrictlyMonotonicWhenWallClockIsBehind()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);
        var task = await writer.CreateAsync(new ItemDraft
        {
            ItemType = "task",
            Text = "同毫秒排程版本",
            DueAt = "2026-08-09T09:00:00+08:00",
            RemindAt = "2026-08-09T08:00:00+08:00",
        });
        var futureVersion = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 86_400_000L;
        await database.ExecuteAsync(
            "UPDATE items SET due_updated_at_ms=$version, remind_updated_at_ms=$version WHERE id=$id",
            ("$version", futureVersion), ("$id", task.Id));

        var dueFirst = await writer.PatchAsync(task.Id, new ItemPatch(new Dictionary<string, object?>
        {
            ["due_at"] = "2026-08-10T09:00:00+08:00",
        }));
        var dueSecond = await writer.PatchAsync(task.Id, new ItemPatch(new Dictionary<string, object?>
        {
            ["due_at"] = "2026-08-11T09:00:00+08:00",
        }));
        var remindFirst = await writer.PatchAsync(task.Id, new ItemPatch(new Dictionary<string, object?>
        {
            ["remind_at"] = "2026-08-10T08:00:00+08:00",
        }));
        var remindSecond = await writer.PatchAsync(task.Id, new ItemPatch(new Dictionary<string, object?>
        {
            ["remind_at"] = "",
        }));

        Assert.AreEqual(futureVersion + 1L, dueFirst.DueUpdatedAtMillis);
        Assert.AreEqual(futureVersion + 2L, dueSecond.DueUpdatedAtMillis);
        Assert.AreEqual(futureVersion + 1L, remindFirst.RemindUpdatedAtMillis);
        Assert.AreEqual(futureVersion + 2L, remindSecond.RemindUpdatedAtMillis);
        Assert.AreEqual("", remindSecond.RemindAt);
    }

    [TestMethod]
    public async Task DeleteAsync_UsesADeleteVersionStrictlyAfterTheLiveUpdatedVersion()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);
        var task = await writer.CreateAsync(new ItemDraft
        {
            ItemType = "task",
            CanonicalType = "WORK_TASK",
            Text = "delete after local write",
        });
        var liveVersion = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 86_400_000L;
        await database.ExecuteAsync(
            "UPDATE items SET updated_at_ms=$version WHERE id=$id",
            ("$version", liveVersion), ("$id", task.Id));

        var deleted = await writer.DeleteAsync(task.Id);
        var delete = (await database.GetOutboxAsync()).Single(row => row.Event == "delete");
        using var payload = JsonDocument.Parse(delete.Payload);

        Assert.AreEqual(liveVersion + 1L, deleted.UpdatedAtMillis);
        Assert.AreEqual(liveVersion + 1L, payload.RootElement.GetProperty("deleted_at_ms").GetInt64());
    }

    /// <summary>
    /// CR-099（契约 v2）：「终止闭环」保留为闭环模式（绕过未完成下一步的硬拦），但落库与下行
    /// 的 canonical_status 与正常闭环一样是 DONE——终止这件事记在 result 与时间线里，不占状态位。
    /// </summary>
    [TestMethod]
    public async Task CloseAsync_TerminateQueuesDoneLifecycleWithResultAndMillisecondTimestamp()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var task = await OpenWriter(database).CreateAsync(new ItemDraft
        {
            ItemType = "task",
            Text = "terminate lifecycle",
            OriginRef = "sj-terminate-wire",
        });

        var cancelled = await OpenWriter(database).CloseAsync(task.Id, "取消原因", CloseMode.Terminate);
        var outbox = (await database.GetOutboxAsync()).Single(row => row.Event == "close");
        using var payload = JsonDocument.Parse(outbox.Payload);

        Assert.AreEqual("DONE", cancelled.CanonicalStatus);
        Assert.AreEqual("已闭环", cancelled.Status);
        Assert.IsTrue(cancelled.ClosedAtMillis > 0);
        Assert.AreEqual("DONE", payload.RootElement.GetProperty("canonical_status").GetString());
        Assert.AreEqual("取消原因", payload.RootElement.GetProperty("result").GetString());
        var timeline = await OpenQueries(database).GetTimelineAsync(task.Id);
        Assert.IsTrue(
            timeline.Any(entry => entry.Action == "status" && entry.Content.Contains("终止闭环", StringComparison.Ordinal)),
            "终止的事实必须留在时间线上。");
        Assert.AreEqual(cancelled.ClosedAtMillis, payload.RootElement.GetProperty("closed_at_ms").GetInt64());
        Assert.IsFalse(string.IsNullOrWhiteSpace(payload.RootElement.GetProperty("closed_at").GetString()));
    }

    [TestMethod]
    public async Task DeleteAsync_ArchivesTheSharedItemWritesTheC2CTombstoneAndQueuesMobileDelete()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);
        var item = await writer.CreateAsync(new ItemDraft
        {
            ItemType = "task",
            CanonicalType = "WORK_TASK",
            Text = "delete wire contract",
            OriginRef = "sj-delete-wire",
        });

        await writer.DeleteAsync(item.Id);
        var repeated = await writer.DeleteAsync(item.Id);

        var archived = (await OpenQueries(database).GetAllAsync()).Single(row => row.Id == item.Id);
        var delete = (await database.GetOutboxAsync()).Single(row => row.Event == "delete");
        using var payload = JsonDocument.Parse(delete.Payload);

        Assert.AreEqual(1, archived.Archived);
        Assert.AreEqual(1, repeated.Archived, "已存在 mobile tombstone 的重复删除必须幂等成功。");
        Assert.AreEqual("sj-delete-wire", delete.ItemId);
        Assert.AreEqual("pc", payload.RootElement.GetProperty("origin").GetString());
        Assert.AreEqual("WORK_TASK", payload.RootElement.GetProperty("last_known_type").GetString());
        Assert.IsTrue(payload.RootElement.GetProperty("deleted_at_ms").GetInt64() > 0);
        Assert.AreEqual(1L, await database.GetCountAsync("mobile_tombstones"));
        Assert.AreEqual(1L, await database.GetCountAsync("tombstones"));
        Assert.AreEqual(1, (await database.GetOutboxAsync()).Count(row => row.Event == "delete"), "重复删除不得重复排队。");
        CollectionAssert.Contains(
            await ReadDistinctTextAsync(database,
                $"SELECT kind || '|' || field FROM replication_ops WHERE tbl='items' AND item_id='{item.Id}'"),
            "delete|$entity");
    }

    [TestMethod]
    public async Task DeleteAsync_C2CJournalEncodesNullEntityDeleteAndAppliesOnPeer()
    {
        // Use the real writer journal as the segment source.  A DB-row-only assertion would
        // miss a value_json shape which the strict V2 codec rejects before any peer can apply it.
        await using var source = await CreateMigratedDatabaseAsync();
        await using var peer = await CreateMigratedDatabaseAsync();
        await source.ExecuteAsync("UPDATE meta SET v='pc-abcdefgh' WHERE k='device_id'");
        var writer = OpenWriter(source);
        var item = await writer.CreateAsync(new ItemDraft
        {
            ItemType = "task",
            CanonicalType = "WORK_TASK",
            Text = "C2C delete wire contract",
        });

        await writer.DeleteAsync(item.Id);

        var segment = ReplicationV2SegmentBuilder.BuildSegment(await ReadJournalBuildOpsAsync(source.Path));
        using (var encoded = JsonDocument.Parse(segment))
        {
            var delete = encoded.RootElement.GetProperty("operations").EnumerateArray().Single(operation =>
                operation.GetProperty("item_id").GetString() == item.Id
                && operation.GetProperty("field").GetString() == "$entity"
                && operation.GetProperty("kind").GetString() == "delete");
            Assert.AreEqual(JsonValueKind.Null, delete.GetProperty("value_json").ValueKind,
                "C2C $entity/delete 必须编码 JSON null，才能通过严格 segment codec。");
        }

        var result = await new SiteWindows.Core.SiteWindowsCoreFactory()
            .OpenReplicationV2MergeService(peer.Path)
            .ApplySegmentAsync(ReplicationV2SegmentBuilder.Request(segment));

        Assert.IsFalse(result.Skipped);
        Assert.AreEqual(
            "1",
            await ScalarTextAsync(peer.Path, "SELECT archived FROM items WHERE id='" + item.Id + "'"));
        Assert.AreEqual(
            "1",
            await ScalarTextAsync(peer.Path, "SELECT COUNT(*) FROM tombstones WHERE tbl='items' AND id='" + item.Id + "'"));
    }

    [TestMethod]
    public async Task PromoteAsync_ArchivesSourceWithoutEmittingMobileDeleteOrTombstone()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);
        var source = await writer.CreateAsync(new ItemDraft
        {
            ItemType = "note",
            CanonicalType = "WORK_NOTE",
            Text = "promotion is not deletion",
            OriginRef = "sj-promote-not-delete",
        });

        var promotion = await writer.PromoteAsync(source.Id, new PromotionDraft());

        Assert.AreEqual(1, promotion.SourceNote.Archived);
        Assert.IsFalse(string.IsNullOrWhiteSpace(promotion.SourceNote.PromotedTo));
        Assert.AreEqual(0L, await database.GetCountAsync("mobile_tombstones"));
        Assert.AreEqual(0L, await database.GetCountAsync("tombstones"));
        Assert.AreEqual(0, (await database.GetOutboxAsync()).Count(row => row.Event == "delete"));
        await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => writer.DeleteAsync(source.Id));
    }

    [TestMethod]
    public async Task PatchAsync_ValidNextSteps_ReplacesTheWholeChecklist()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);
        var task = await writer.CreateAsync(new ItemDraft { ItemType = "task", Text = "Checklist task" });

        var changed = await writer.PatchAsync(task.Id, new ItemPatch(new Dictionary<string, object?>
        {
            ["next_steps"] = "[{\"text\":\"First step\",\"done\":0,\"done_at\":\"\"}]",
        }));

        using var document = JsonDocument.Parse(changed.NextSteps);
        Assert.AreEqual(1, document.RootElement.GetArrayLength());
        Assert.AreEqual("First step", document.RootElement[0].GetProperty("text").GetString());
        Assert.AreEqual(0, document.RootElement[0].GetProperty("done").GetInt32());
        Assert.AreEqual("", document.RootElement[0].GetProperty("done_at").GetString());
    }

    [TestMethod]
    public async Task PatchAsync_TextAppendsTimelineAndPreservesOriginalText()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);
        var queries = OpenQueries(database);
        var note = await writer.CreateAsync(new ItemDraft { ItemType = "note", Text = "原始原文" });

        var changed = await writer.PatchAsync(
            note.Id,
            new ItemPatch(new Dictionary<string, object?> { ["text"] = "补充文字" }));
        var timeline = await queries.GetTimelineAsync(note.Id);

        Assert.AreEqual("原始原文", changed.Text);
        CollectionAssert.AreEqual(new[] { "create", "append_text" }, timeline.Select(entry => entry.Action).ToArray());
        Assert.AreEqual("补充文字", timeline[^1].Content);
    }

    [TestMethod]
    public async Task AppendTimelineAsync_RejectsActionOutsideTheContractVocabulary()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);
        var task = await writer.CreateAsync(new ItemDraft { ItemType = "task", Text = "动作词表" });

        await Assert.ThrowsExceptionAsync<ArgumentException>(() => writer.AppendTimelineAsync(
            task.Id,
            new TimelineAppendRequest("remind", "不在时间线动作词表内")));
    }

    [TestMethod]
    public async Task PromoteAsync_CreatesBackLinkedTaskAndMakesSourceNoteIrreversible()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);
        var queries = OpenQueries(database);
        var note = await writer.CreateAsync(new ItemDraft
        {
            ItemType = "note",
            Text = "需升级的原文",
            Photos = "[\"2026-08-12/原图/sj-source-note/01_photo.jpg\"]",
            Tags = "[\"协调\"]",
            SiteArea = "主厂房",
            LinkedNode = "1.1",
            OriginRef = "sj-source-note",
            BusinessDate = "2026-08-12",
        });

        await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => writer.PatchAsync(
            note.Id,
            new ItemPatch(new Dictionary<string, object?> { ["item_type"] = "task" })));

        var promotion = await writer.PromoteAsync(note.Id, new PromotionDraft
        {
            DueAt = "2026-08-12T09:00:00+08:00",
            Priority = "督办",
            NextAction = "联系施工单位",
            BizType = "进度",
        });

        Assert.AreEqual(1, promotion.SourceNote.Archived);
        Assert.AreEqual(promotion.Task.Id, promotion.SourceNote.PromotedTo);
        Assert.AreEqual(note.Id, promotion.Task.PromotedFrom);
        Assert.AreEqual(note.Text, promotion.Task.Text);
        Assert.AreEqual(note.Photos, promotion.Task.Photos);
        Assert.AreEqual("未处理", promotion.Task.Status);
        Assert.AreEqual("", promotion.Task.OriginRef);
        var promoteOutbox = (await database.GetOutboxAsync()).Single(row => row.Event == "promote");
        Assert.AreEqual(promotion.Task.Id, promoteOutbox.ItemId);
        AssertPayloadContains(promoteOutbox.Payload, new Dictionary<string, string>
        {
            ["from_note"] = note.OriginRef,
            ["text"] = note.Text,
            ["due_at"] = promotion.Task.DueAt,
        });
        var taskTimeline = await queries.GetTimelineAsync(promotion.Task.Id);
        Assert.AreEqual("create", taskTimeline[0].Action);
        Assert.AreEqual(note.Text, taskTimeline[0].Content);

        await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => writer.PromoteAsync(note.Id, new PromotionDraft()));
        await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => writer.PatchAsync(
            note.Id,
            new ItemPatch(new Dictionary<string, object?> { ["site_area"] = "不可修改" })));
    }

    [TestMethod]
    public async Task PromoteAsync_QueuesLosslessCanonicalRelationAttachmentAndMillisecondPayload()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);
        var source = await writer.CreateAsync(new ItemDraft
        {
            ItemType = "note",
            CanonicalType = "SITE_FACT",
            Text = "Golden source fact body",
            Photos = "[\"2026-08-12/原图/sj-golden-fact/01_aa.jpg\"]",
            RectifyPhotos = "[]",
            BusinessDate = "2026-08-12",
            OriginRef = "sj-golden-fact",
        });
        var promotion = await writer.PromoteAsync(source.Id, new PromotionDraft
        {
            DueAt = "2026-08-14T09:00:00+08:00",
            RemindAt = "2026-08-14T08:00:00+08:00",
        });
        var outbox = (await database.GetOutboxAsync()).Single(row => row.Event == "promote");
        using var document = JsonDocument.Parse(outbox.Payload);
        using var goldenDocument = JsonDocument.Parse(ReadGoldenPromoteFixture());
        var payload = document.RootElement;
        var goldenPayload = goldenDocument.RootElement.GetProperty("events")[0].GetProperty("payload");

        foreach (var field in new[]
                 {
                     "from_note", "source_item_type", "source_canonical_type", "item_type",
                     "canonical_type", "canonical_status", "text", "photos", "rectify_photos",
                     "business_date", "created_at", "created_at_ms", "updated_at", "updated_at_ms",
                     "due_at", "due_at_ms", "due_updated_at", "due_updated_at_ms",
                     "remind_at", "remind_at_ms", "remind_updated_at", "remind_updated_at_ms",
                 })
        {
            Assert.IsTrue(goldenPayload.TryGetProperty(field, out _), $"Golden fixture omits {field}.");
            Assert.IsTrue(payload.TryGetProperty(field, out _), $"Promotion payload omits {field}.");
        }

        Assert.AreEqual(promotion.Task.Id, outbox.ItemId);
        Assert.AreEqual("sj-golden-fact", payload.GetProperty("from_note").GetString());
        Assert.AreEqual("note", payload.GetProperty("source_item_type").GetString());
        Assert.AreEqual("WORK_NOTE", payload.GetProperty("source_canonical_type").GetString());
        Assert.AreEqual("task", payload.GetProperty("item_type").GetString());
        Assert.AreEqual("WORK_TASK", payload.GetProperty("canonical_type").GetString());
        Assert.AreEqual(promotion.Task.CanonicalStatus, payload.GetProperty("canonical_status").GetString());
        Assert.AreEqual(source.Text, payload.GetProperty("text").GetString());
        CollectionAssert.AreEqual(
            new[] { "2026-08-12/原图/sj-golden-fact/01_aa.jpg" },
            payload.GetProperty("photos").EnumerateArray().Select(value => value.GetString()).ToArray());
        Assert.AreEqual(0, payload.GetProperty("rectify_photos").GetArrayLength());
        Assert.AreEqual("2026-08-12", payload.GetProperty("business_date").GetString());
        Assert.AreEqual(promotion.Task.CreatedAtMillis, payload.GetProperty("created_at_ms").GetInt64());
        Assert.AreEqual(promotion.Task.UpdatedAtMillis, payload.GetProperty("updated_at_ms").GetInt64());
        Assert.AreEqual(promotion.Task.DueAt, payload.GetProperty("due_at").GetString());
        Assert.IsTrue(payload.GetProperty("due_at_ms").GetInt64() > 0);
        Assert.AreEqual(promotion.Task.DueUpdatedAtMillis, payload.GetProperty("due_updated_at_ms").GetInt64());
        Assert.AreEqual(promotion.Task.RemindAt, payload.GetProperty("remind_at").GetString());
        Assert.IsTrue(payload.GetProperty("remind_at_ms").GetInt64() > 0);
        Assert.AreEqual(promotion.Task.RemindUpdatedAtMillis, payload.GetProperty("remind_updated_at_ms").GetInt64());
    }

    [TestMethod]
    public async Task PromoteAsync_PurePhotoGoldenUsesAnExplicitEmptyTextAndRemotePhotoReference()
    {
        // The fixture is owned by Android's real downlink codec.  Windows loads these exact
        // bytes, then verifies that its writer produces the same pure-photo promote contract.
        using var fixture = JsonDocument.Parse(ReadGoldenPurePhotoPromoteFixture());
        var fixturePayload = fixture.RootElement.GetProperty("events")[0].GetProperty("payload");
        Assert.AreEqual("", fixturePayload.GetProperty("text").GetString());
        Assert.AreEqual(1, fixturePayload.GetProperty("photos").GetArrayLength());
        Assert.AreEqual(
            "2026-08-16/原图/sj-pure-photo-note/01_source.jpg",
            fixturePayload.GetProperty("photos")[0].GetString());

        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);
        var source = await writer.CreateAsync(new ItemDraft
        {
            ItemType = "note",
            CanonicalType = "WORK_NOTE",
            Text = "",
            Photos = "[\"2026-08-16/原图/sj-pure-photo-note/01_source.jpg\"]",
            BusinessDate = "2026-08-16",
            OriginRef = "sj-pure-photo-note",
        });

        var promotion = await writer.PromoteAsync(source.Id, new PromotionDraft());
        var outbox = (await database.GetOutboxAsync()).Single(row => row.Event == "promote");
        using var payloadDocument = JsonDocument.Parse(outbox.Payload);
        var payload = payloadDocument.RootElement;

        Assert.AreEqual("", payload.GetProperty("text").GetString());
        CollectionAssert.AreEqual(
            new[] { "2026-08-16/原图/sj-pure-photo-note/01_source.jpg" },
            payload.GetProperty("photos").EnumerateArray().Select(value => value.GetString()).ToArray());
        Assert.AreEqual("WORK_TASK", payload.GetProperty("canonical_type").GetString());
        Assert.AreEqual(source.Id, promotion.Task.PromotedFrom);
    }

    [TestMethod]
    public async Task Writer_QueuesPcWorkNoteCreateWithLegacyProjectionAndCanonicalType()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);
        var newPcTask = await writer.CreateAsync(new ItemDraft
        {
            ItemType = "task",
            Text = "电脑新建任务",
        });
        var task = await writer.CreateAsync(new ItemDraft
        {
            ItemType = "task",
            Text = "同步任务",
            DueAt = "2026-08-10T10:00:00+08:00",
            RemindAt = "2026-08-10T08:00:00+08:00",
            OriginRef = "sj-origin-1",
        });
        var dueChanged = await writer.PatchAsync(task.Id, new ItemPatch(new Dictionary<string, object?>
        {
            ["due_at"] = "2026-08-11T10:00:00+08:00",
        }));
        var remindChanged = await writer.PatchAsync(task.Id, new ItemPatch(new Dictionary<string, object?>
        {
            ["remind_at"] = "2026-08-11T08:00:00+08:00",
        }));
        var closed = await writer.CloseAsync(task.Id, "已完成复查", CloseMode.Normal);
        var note = await writer.CreateAsync(new ItemDraft { ItemType = "note", Text = "升级来源" });
        var promotion = await writer.PromoteAsync(note.Id, new PromotionDraft
        {
            DueAt = "2026-08-13T10:00:00+08:00",
        });

        var rows = await database.GetOutboxAsync();
        Assert.AreEqual(6, rows.Count);
        CollectionAssert.AreEquivalent(
            new[] { "create", "due", "remind", "close", "promote" },
            rows.Select(row => row.Event).Distinct().ToArray());

        var create = rows.Single(row => row.Event == "create" && row.ItemId == newPcTask.Id);
        Assert.AreEqual(newPcTask.Id, create.ItemId);
        AssertPayloadContains(create.Payload, new Dictionary<string, string>
        {
            ["text"] = newPcTask.Text,
            ["item_type"] = "task",
            ["canonical_type"] = "WORK_TASK",
            ["due_at"] = newPcTask.DueAt,
            ["remind_at"] = newPcTask.RemindAt,
        });
        var noteCreate = rows.Single(row => row.Event == "create" && row.ItemId == note.Id);
        AssertPayloadContains(noteCreate.Payload, new Dictionary<string, string>
        {
            ["text"] = note.Text,
            ["item_type"] = "note",
            ["canonical_type"] = "WORK_NOTE",
        });
        var due = rows.Last(row => row.Event == "due");
        Assert.AreEqual(task.OriginRef, due.ItemId);
        AssertPayloadContains(due.Payload, new Dictionary<string, string>
        {
            ["due_at"] = dueChanged.DueAt,
            ["due_updated_at"] = dueChanged.DueUpdatedAt,
        });
        var remind = rows.Last(row => row.Event == "remind");
        Assert.AreEqual(task.OriginRef, remind.ItemId);
        AssertPayloadContains(remind.Payload, new Dictionary<string, string>
        {
            ["remind_at"] = remindChanged.RemindAt,
            ["remind_updated_at"] = remindChanged.RemindUpdatedAt,
        });
        var close = rows.Single(row => row.Event == "close");
        Assert.AreEqual(task.OriginRef, close.ItemId);
        AssertPayloadContains(close.Payload, new Dictionary<string, string>
        {
            ["closed_at"] = closed.ClosedAt,
            ["result"] = "已完成复查",
        });
        var promote = rows.Single(row => row.Event == "promote");
        Assert.AreEqual(promotion.Task.Id, promote.ItemId);
        AssertPayloadContains(promote.Payload, new Dictionary<string, string>
        {
            ["from_note"] = note.Id,
            ["text"] = note.Text,
            ["due_at"] = promotion.Task.DueAt,
        });
    }

    [TestMethod]
    public async Task CreateAsync_ClosedTaskQueuesCreateThenCloseForTheSameDownlinkTarget()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var task = await OpenWriter(database).CreateAsync(new ItemDraft
        {
            ItemType = "task",
            Text = "新建即闭环任务",
            DueAt = "2026-08-10T10:00:00+08:00",
            Status = "已闭环",
            Result = "无需继续办理",
        });

        var rows = await database.GetOutboxAsync();
        CollectionAssert.AreEqual(new[] { "create", "close" }, rows.Select(row => row.Event).ToArray());
        Assert.AreEqual(task.Id, rows[0].ItemId);
        Assert.AreEqual(task.Id, rows[1].ItemId);
        AssertPayloadContains(rows[1].Payload, new Dictionary<string, string>
        {
            ["closed_at"] = task.ClosedAt,
            ["result"] = task.Result,
        });
    }

    [TestMethod]
    public async Task Writer_ProducesAuditAndTimelineForEachWrite()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);
        var queries = OpenQueries(database);
        var task = await writer.CreateAsync(new ItemDraft { ItemType = "task", Text = "审计任务" });

        await writer.PatchAsync(task.Id, new ItemPatch(new Dictionary<string, object?>
        {
            ["site_area"] = "拌和楼",
        }));
        await writer.AppendTimelineAsync(task.Id, new TimelineAppendRequest("note", "补充说明"));

        var item = (await queries.GetAllAsync()).Single(current => current.Id == task.Id);
        var timeline = await queries.GetTimelineAsync(task.Id);
        Assert.AreEqual(3, item.SyncRev);
        Assert.AreEqual(3, timeline.Count);
        Assert.AreEqual(3L, await database.GetCountAsync("edit_log"));
        Assert.IsTrue(timeline.All(entry => entry.ByEnd == "pc"));
        Assert.IsTrue((await database.GetEditLogsAsync()).All(log => log.Source == "win"));

        var auditBatches = await ReadDistinctTextAsync(database, "SELECT DISTINCT batch_id FROM edit_log ORDER BY batch_id");
        var replicationBatches = await ReadDistinctTextAsync(database, "SELECT DISTINCT batch_id FROM replication_ops ORDER BY batch_id");
        Assert.AreEqual(3, auditBatches.Count, "三个本地写事务的审计批次必须各自非空且稳定。");
        Assert.IsTrue(auditBatches.All(batch => !string.IsNullOrWhiteSpace(batch)));
        CollectionAssert.AreEqual(replicationBatches, auditBatches, "每个 ItemWriter 审计批次必须与同一事务的复制批一致。");
    }

    [TestMethod]
    public async Task CloseAsync_ClearsPendingDecisionAndLeavesAuditTrail()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);
        var queries = OpenQueries(database);
        var task = await writer.CreateAsync(new ItemDraft { ItemType = "task", Text = "待决策任务" });
        await database.ExecuteAsync("UPDATE items SET pending_decision=1 WHERE id=$id", ("$id", task.Id));

        var closed = await writer.CloseAsync(task.Id, "已形成结论", CloseMode.Normal);

        Assert.AreEqual(0, closed.PendingDecision);
        var timeline = await queries.GetTimelineAsync(task.Id);
        StringAssert.Contains(timeline.Single(entry => entry.Action == "status").Content, "已清除待决策标记");
        var pendingAudit = (await database.GetEditLogsAsync())
            .Single(log => log.Field == "pending_decision");
        Assert.AreEqual("win", pendingAudit.Source);
        Assert.AreEqual("1", pendingAudit.OldValue);
        Assert.AreEqual("0", pendingAudit.NewValue);
    }

    [TestMethod]
    public async Task Writer_SerializesConcurrentWritesWhileReadersRemainAvailable()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);
        var queries = OpenQueries(database);
        var task = await writer.CreateAsync(new ItemDraft { ItemType = "task", Text = "并发写入任务" });

        var writes = Enumerable.Range(1, 6)
            .Select(index => writer.AppendTimelineAsync(task.Id, new TimelineAppendRequest("note", $"补充 {index}")));
        var reads = Enumerable.Range(1, 6).Select(_ => queries.GetAllAsync());
        await Task.WhenAll(writes.Cast<Task>().Concat(reads));

        var current = (await queries.GetAllAsync()).Single(item => item.Id == task.Id);
        var timeline = await queries.GetTimelineAsync(task.Id);
        Assert.AreEqual(7, current.SyncRev);
        Assert.AreEqual(7, timeline.Count);
    }

    private static IItemWriter OpenWriter(TemporaryV11Database database) =>
        new SiteWindows.Core.SiteWindowsCoreFactory().OpenWriter(database.Path);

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

    private static async Task<IReadOnlyList<ReplicationV2SegmentBuilder.BuildOp>> ReadJournalBuildOpsAsync(string path)
    {
        await using var connection = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT op_id, origin_device_id, origin_seq, batch_id, tbl, item_id,
                   field, kind, value_json, logical_version, base_op_id, created_at
            FROM replication_ops
            ORDER BY relay_seq
            """;
        await using var reader = await command.ExecuteReaderAsync();
        var operations = new List<ReplicationV2SegmentBuilder.BuildOp>();
        while (await reader.ReadAsync())
        {
            operations.Add(new ReplicationV2SegmentBuilder.BuildOp(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetInt64(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetString(5),
                reader.GetString(6),
                reader.GetString(7),
                reader.GetString(8),
                reader.GetInt64(9),
                reader.GetString(10),
                reader.GetString(11)));
        }

        return operations;
    }

    private static async Task<string> ScalarTextAsync(string path, string sql)
    {
        await using var connection = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(await command.ExecuteScalarAsync()) ?? "";
    }

    private static void AssertPayloadContains(string payload, IReadOnlyDictionary<string, string> expected)
    {
        using var document = JsonDocument.Parse(payload);
        var actual = document.RootElement;
        foreach (var (name, expectedValue) in expected)
        {
            Assert.IsTrue(actual.TryGetProperty(name, out var property), $"Missing payload field: {name}");
            Assert.AreEqual(expectedValue, property.GetString(), $"Unexpected payload field: {name}");
        }
    }

    private static string ReadGoldenPromoteFixture() => File.ReadAllText(
        Path.Combine(AppContext.BaseDirectory, "Fixtures", "promote-v1.1.json"));

    private static string ReadGoldenPurePhotoCreateFixture() => File.ReadAllText(
        Path.Combine(AppContext.BaseDirectory, "Fixtures", "pure-photo-create-v1.1.json"));

    private static string ReadGoldenPurePhotoPromoteFixture() => File.ReadAllText(
        Path.Combine(AppContext.BaseDirectory, "Fixtures", "promote-pure-photo-v1.1.json"));
}
