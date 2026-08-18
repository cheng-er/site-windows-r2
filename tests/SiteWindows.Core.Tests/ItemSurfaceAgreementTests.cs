using Microsoft.VisualStudio.TestTools.UnitTesting;
using SiteWindows.Core.Contracts;
using SiteWindows.Core.Internal;
using SiteWindows.Core.Models;
using SiteWindows.Core.Tests.Support;

namespace SiteWindows.Core.Tests;

/// <summary>
/// R2：ItemSurface 单一来源的协议测试 —— 派生清单必须互相一致，
/// 未来加列时任何一个 op 路径漏列都会在这里响而不是静默漂移。
/// </summary>
[TestClass]
public sealed class ItemSurfaceAgreementTests
{
    [TestMethod]
    public void AllColumns_AndReplicatedFields_HaveTheFrozenShape()
    {
        var canonicalAndMillisecondFields = new[]
        {
            "canonical_type", "canonical_status", "business_date", "created_at_ms",
            "updated_at_ms", "status_updated_at_ms", "due_updated_at_ms", "remind_updated_at_ms", "closed_at_ms",
        };

        Assert.AreEqual(46, ItemSurface.AllColumns.Count,
            "items 冻结列数 = 原 36 列 + canonical/毫秒九列 + CR-100 的本地列 completion_ignored。");
        Assert.AreEqual(40, ItemSurface.ReplicatedFields.Count,
            "items 冻结复制面必须包含 canonical/毫秒九列（含独立状态版本）。");

        var all = ItemSurface.AllColumns.ToHashSet(StringComparer.Ordinal);
        foreach (var field in ItemSurface.ReplicatedFields)
        {
            Assert.IsTrue(all.Contains(field), $"复制面字段 {field} 必须存在于全列表中。");
        }
        CollectionAssert.AreEquivalent(
            canonicalAndMillisecondFields,
            canonicalAndMillisecondFields.Where(ItemSurface.ReplicatedFields.Contains).ToArray(),
            "canonical 类型、业务日期和毫秒版本必须全部进入复制面。");

        // CR-100：completion_ignored 是电脑端「待补全」队列的本地豁免标记，手机端没有这个概念，
        // 故与 id/派生时间戳/sync_rev 一样留在复制面之外。
        var expectedLocalFields = new[]
        {
            "id", "updated_at", "due_updated_at", "remind_updated_at", "sync_rev", "completion_ignored",
        };
        Assert.IsTrue(
            all.SetEquals(ItemSurface.ReplicatedFields.Concat(expectedLocalFields)),
            "全列 = 复制面 + 五个派生/本地字段，不得多不得少。");
    }

    [TestMethod]
    public void ReplicationSurface_ConsumesTheSameItemFieldSet()
    {
        CollectionAssert.AreEquivalent(
            ItemSurface.ReplicatedFields.Order(StringComparer.Ordinal).ToArray(),
            ReplicationSurface.ItemFields.Order(StringComparer.Ordinal).ToArray(),
            "ReplicationSurface.ItemFields 必须与 ItemSurface.ReplicatedFields 逐字段一致。");
    }

    [TestMethod]
    public void ToValues_ProducesExactlyTheFrozenColumns()
    {
        var item = new SiteItem
        {
            Id = "pc-test",
            ItemType = "task",
            Text = "全列值",
            Photos = "[\"原图/a.jpg\"]",
            CreatedAt = "2026-08-12T09:00:00+08:00",
            CreatedBy = "pc",
            SiteArea = "北区",
            LinkedNode = "N.1",
            Tags = "[\"a\"]",
            UpdatedAt = "2026-08-12T09:05:00+08:00",
            Status = "跟进中",
            DueAt = "2026-08-13T18:00:00+08:00",
            DueUpdatedAt = "2026-08-12T09:05:00+08:00",
            RemindAt = "2026-08-13T08:00:00+08:00",
            RemindUpdatedAt = "2026-08-12T09:05:00+08:00",
            Priority = "督办",
            Owner = "王工",
            Assigner = "李工",
            NextAction = "复核图纸",
            NextSteps = "[{\"text\":\"s1\",\"done\":0,\"done_at\":\"\"}]",
            NeedsReport = 1,
            Result = "",
            ClosedAt = "",
            ClosedBy = "",
            Category = "质量",
            Severity = "较大",
            RectifyPhotos = "[]",
            BizType = "检查",
            SourceKind = "日常",
            PlannedDate = "2026-08-14",
            Archived = 0,
            PromotedTo = "",
            PromotedFrom = "",
            PendingDecision = 1,
            OriginRef = "sj-origin",
            SyncRev = 7,
        };

        var values = ItemSurface.ToValues(item);

        CollectionAssert.AreEquivalent(
            ItemSurface.AllColumns.ToArray(),
            values.Keys.ToArray(),
            "ToValues 的键必须与全列表逐一对应。");
        Assert.AreEqual("pc-test", values["id"]);
        Assert.AreEqual("跟进中", values["status"]);
        Assert.AreEqual(1, values["needs_report"]);
        Assert.AreEqual(1, values["pending_decision"]);
        Assert.AreEqual(7, values["sync_rev"]);
        Assert.AreEqual("2026-08-13T18:00:00+08:00", values["due_at"]);
    }

    [TestMethod]
    public async Task ReadSiteItem_RoundTripsEveryColumnThroughTheRealWriterAndQueries()
    {
        await using var database = await TemporaryV11Database.CreateAsync(includeSample: false);
        await new SiteWindows.Core.SiteWindowsCoreFactory().CreateMigrator(database.Path).MigrateAsync();
        var writer = new SiteWindows.Core.SiteWindowsCoreFactory().OpenWriter(database.Path);

        var issue = await writer.CreateAsync(new ItemDraft
        {
            ItemType = "issue",
            Text = "圆角全列回环-问题",
            Category = "安全",
            Severity = "重大",
            SiteArea = "南侧基坑",
            Priority = "督办",
            Assigner = "刘",
            NextAction = "立即整改",
            DueAt = "2026-08-15T17:00:00+08:00",
            RemindAt = "2026-08-15T09:00:00+08:00",
            LinkedNode = "N.2",
            OriginRef = "sj-roundtrip-issue",
        });
        await writer.PatchAsync(issue.Id, new ItemPatch(new Dictionary<string, object?>
        {
            ["status"] = "跟进中",
            ["needs_report"] = "1",
            ["next_steps"] = "[{\"text\":\"回环一步\",\"done\":0,\"done_at\":\"\"}]",
            ["rectify_photos"] = "[\"原图/x.jpg\"]",
        }));
        var task = await writer.CreateAsync(new ItemDraft
        {
            ItemType = "task",
            Text = "圆角全列回环-任务",
            PlannedDate = "2026-08-16",
            BizType = "整改",
            SourceKind = "专项",
            DueAt = "2026-08-16T09:00:00+08:00",
        });

        var readIssue = (await new SiteWindows.Core.SiteWindowsCoreFactory().OpenReadOnly(database.Path).GetAllAsync())
            .Single(item => item.Id == issue.Id);
        var readTask = (await new SiteWindows.Core.SiteWindowsCoreFactory().OpenReadOnly(database.Path).GetAllAsync())
            .Single(item => item.Id == task.Id);

        Assert.AreEqual("跟进中", readIssue.Status);
        Assert.AreEqual(issue.Text, readIssue.Text);
        Assert.AreEqual("安全", readIssue.Category);
        Assert.AreEqual("重大", readIssue.Severity);
        Assert.AreEqual("南侧基坑", readIssue.SiteArea);
        Assert.AreEqual("督办", readIssue.Priority);
        Assert.AreEqual("", readIssue.Owner, "owner 不在写契约中，必须保持空。");
        Assert.AreEqual("刘", readIssue.Assigner);
        Assert.AreEqual("立即整改", readIssue.NextAction);
        Assert.AreEqual("2026-08-15T17:00:00+08:00", readIssue.DueAt);
        Assert.AreEqual("2026-08-15T09:00:00+08:00", readIssue.RemindAt);
        Assert.AreEqual("N.2", readIssue.LinkedNode);
        Assert.AreEqual("sj-roundtrip-issue", readIssue.OriginRef);
        Assert.AreEqual(1, readIssue.NeedsReport);
        Assert.AreEqual(0, readIssue.PendingDecision, "pending_decision 不在写契约中，必须保持 0。");
        Assert.AreEqual(2, readIssue.SyncRev, "create + patch 各前进一次 sync_rev。");
        Assert.AreEqual("[\"原图/x.jpg\"]", readIssue.RectifyPhotos);
        Assert.AreEqual("pc", readIssue.CreatedBy);
        Assert.IsFalse(string.IsNullOrWhiteSpace(readIssue.UpdatedAt));
        Assert.IsFalse(string.IsNullOrWhiteSpace(readIssue.DueUpdatedAt));
        Assert.IsFalse(string.IsNullOrWhiteSpace(readIssue.RemindUpdatedAt));

        Assert.AreEqual("2026-08-16", readTask.PlannedDate);
        Assert.AreEqual("整改", readTask.BizType);
        Assert.AreEqual("专项", readTask.SourceKind);
        Assert.AreEqual("未处理", readTask.Status);
        Assert.AreEqual("跟进", readTask.Priority);
    }
}
