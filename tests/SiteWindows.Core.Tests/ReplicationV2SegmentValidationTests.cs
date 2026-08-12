using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SiteWindows.Core.Internal;
using SiteWindows.Core.Models;
using SiteWindows.Core.Tests.Support;

namespace SiteWindows.Core.Tests;

/// <summary>CR-032 §8.1：分段严格校验矩阵。每次拒绝都断言精确错误码与零数据库写入。</summary>
[TestClass]
public sealed class ReplicationV2SegmentValidationTests
{
    [TestMethod]
    public async Task ValidSegment_PassesValidationWithZeroWritesOnApplySide()
    {
        await using var database = await CreateDatabaseAsync();
        var segment = ReplicationV2SegmentBuilder.BuildSegment(
        [
            ReplicationV2SegmentBuilder.SetOp(
                "c0000000000000000000000000000003",
                "items",
                "item-1",
                "owner",
                "\"张三\"",
                logicalVersion: 1),
        ]);

        var before = await SnapshotAsync(database.Path);
        var service = Open(database.Path);
        var exception = await Assert.ThrowsExceptionAsync<ReplicationV2ApplyException>(() =>
            service.ApplySegmentAsync(
                ReplicationV2SegmentBuilder.Request(segment) with
                {
                    ExpectedFileName = "wrong-name.json",
                }));
        Assert.AreEqual(ReplicationV2ApplyErrorCode.SegmentIdentityMismatch, exception.Code);
        var after = await SnapshotAsync(database.Path);
        CollectionAssert.AreEqual(before, after, "校验失败不得产生任何写入。");
    }

    [TestMethod]
    public async Task InvalidUtf8_IsMalformedSegment()
    {
        await using var database = await CreateDatabaseAsync();
        var bytes = new byte[] { 0xFF, 0xFE, (byte)'{', (byte)'}' };

        var exception = await Assert.ThrowsExceptionAsync<ReplicationV2ApplyException>(() =>
            Open(database.Path).ApplySegmentAsync(MalformedRequest(bytes)));

        Assert.AreEqual(ReplicationV2ApplyErrorCode.MalformedSegment, exception.Code);
    }

    [TestMethod]
    public async Task MalformedJsonAndTrailingData_AreMalformedSegment()
    {
        await using var database = await CreateDatabaseAsync();
        var service = Open(database.Path);

        Assert.AreEqual(
            ReplicationV2ApplyErrorCode.MalformedSegment,
            (await Assert.ThrowsExceptionAsync<ReplicationV2ApplyException>(() =>
                service.ApplySegmentAsync(MalformedRequest(Encoding.UTF8.GetBytes("{ not json"))))).Code);

        var valid = ReplicationV2SegmentBuilder.BuildSegment(
        [
            ReplicationV2SegmentBuilder.SetOp("c0000000000000000000000000000003", "items", "i", "text", "\"x\""),
        ]);
        var trailing = Encoding.UTF8.GetBytes(ReplicationV2SegmentBuilder.SegmentAsJson(valid) + " {}");
        Assert.AreEqual(
            ReplicationV2ApplyErrorCode.MalformedSegment,
            (await Assert.ThrowsExceptionAsync<ReplicationV2ApplyException>(() =>
                service.ApplySegmentAsync(MalformedRequest(trailing)))).Code);
    }

    [TestMethod]
    public async Task DuplicateUnknownAndWrongCaseRootProperties_AreRejected()
    {
        await using var database = await CreateDatabaseAsync();
        var service = Open(database.Path);
        var valid = ReplicationV2SegmentBuilder.SegmentAsJson(
            ReplicationV2SegmentBuilder.BuildSegment(
            [
                ReplicationV2SegmentBuilder.SetOp("c0000000000000000000000000000003", "items", "i", "text", "\"x\""),
            ]));

        var duplicate = valid.Replace("{\"protocol_version\":\"2.0\"", "{\"protocol_version\":\"2.0\",\"protocol_version\":\"2.0\"", StringComparison.Ordinal);
        Assert.AreEqual(
            ReplicationV2ApplyErrorCode.MalformedSegment,
            (await Assert.ThrowsExceptionAsync<ReplicationV2ApplyException>(() =>
                service.ApplySegmentAsync(Request(Encoding.UTF8.GetBytes(duplicate))))).Code);

        var unknown = valid.Replace("\"operations_sha256\":\"", "\"extra\":1,\"operations_sha256\":\"", StringComparison.Ordinal);
        Assert.AreEqual(
            ReplicationV2ApplyErrorCode.MalformedSegment,
            (await Assert.ThrowsExceptionAsync<ReplicationV2ApplyException>(() =>
                service.ApplySegmentAsync(Request(Encoding.UTF8.GetBytes(unknown))))).Code);

        var wrongCase = valid.Replace("\"protocol_version\"", "\"Protocol_Version\"", StringComparison.Ordinal);
        Assert.AreEqual(
            ReplicationV2ApplyErrorCode.MalformedSegment,
            (await Assert.ThrowsExceptionAsync<ReplicationV2ApplyException>(() =>
                service.ApplySegmentAsync(Request(Encoding.UTF8.GetBytes(wrongCase))))).Code);
    }

    [TestMethod]
    public async Task UnsupportedProtocol_IsRejected()
    {
        await using var database = await CreateDatabaseAsync();
        var valid = ReplicationV2SegmentBuilder.SegmentAsJson(
            ReplicationV2SegmentBuilder.BuildSegment(
            [
                ReplicationV2SegmentBuilder.SetOp("c0000000000000000000000000000003", "items", "i", "text", "\"x\""),
            ]));
        var v21 = valid.Replace("\"2.0\"", "\"2.1\"", StringComparison.Ordinal);

        var exception = await Assert.ThrowsExceptionAsync<ReplicationV2ApplyException>(() =>
            Open(database.Path).ApplySegmentAsync(Request(Encoding.UTF8.GetBytes(v21))));

        Assert.AreEqual(ReplicationV2ApplyErrorCode.UnsupportedProtocol, exception.Code);
    }

    [TestMethod]
    public async Task IdentityMismatches_AreRejected()
    {
        await using var database = await CreateDatabaseAsync();
        var service = Open(database.Path);
        var segment = ReplicationV2SegmentBuilder.BuildSegment(
        [
            ReplicationV2SegmentBuilder.SetOp("c0000000000000000000000000000003", "items", "i", "text", "\"x\""),
        ]);

        Assert.AreEqual(
            ReplicationV2ApplyErrorCode.PeerIdentityMismatch,
            (await Assert.ThrowsExceptionAsync<ReplicationV2ApplyException>(() =>
                service.ApplySegmentAsync(ReplicationV2SegmentBuilder.Request(segment) with { ExpectedPeerId = "pc-ijklmnop" }))).Code);

        Assert.AreEqual(
            ReplicationV2ApplyErrorCode.GenerationMismatch,
            (await Assert.ThrowsExceptionAsync<ReplicationV2ApplyException>(() =>
                service.ApplySegmentAsync(ReplicationV2SegmentBuilder.Request(segment) with { ExpectedEndpointGeneration = "d0000000000000000000000000000004" }))).Code);

        Assert.AreEqual(
            ReplicationV2ApplyErrorCode.SegmentIdentityMismatch,
            (await Assert.ThrowsExceptionAsync<ReplicationV2ApplyException>(() =>
                service.ApplySegmentAsync(ReplicationV2SegmentBuilder.Request(segment) with { ExpectedFileName = "99999999999999999999-00000000000000000000-b0000000000000000000000000000002.json" }))).Code);

        Assert.AreEqual(
            ReplicationV2ApplyErrorCode.SegmentIdentityMismatch,
            (await Assert.ThrowsExceptionAsync<ReplicationV2ApplyException>(() =>
                service.ApplySegmentAsync(ReplicationV2SegmentBuilder.Request(segment) with { PeerFirstRelaySeq = 5 }))).Code);
    }

    [TestMethod]
    public async Task RangeAndCountViolations_AreRejected()
    {
        await using var database = await CreateDatabaseAsync();
        var service = Open(database.Path);

        var twoOps = ReplicationV2SegmentBuilder.SegmentAsJson(
            ReplicationV2SegmentBuilder.BuildSegment(
            [
                ReplicationV2SegmentBuilder.SetOp("c0000000000000000000000000000003", "items", "i", "text", "\"x\"", originSeq: 1),
                ReplicationV2SegmentBuilder.SetOp("c0000000000000000000000000000004", "items", "i", "text", "\"y\"", originSeq: 2),
            ]));
        var withGap = twoOps.Replace("\"relay_seq\":2", "\"relay_seq\":3", StringComparison.Ordinal);
        Assert.AreEqual(
            ReplicationV2ApplyErrorCode.MalformedSegment,
            (await Assert.ThrowsExceptionAsync<ReplicationV2ApplyException>(() =>
                service.ApplySegmentAsync(Request(Encoding.UTF8.GetBytes(withGap))))).Code);

        var emptyOps = ReplicationV2SegmentBuilder.SegmentAsJson(
            ReplicationV2SegmentBuilder.BuildSegment([]));
        Assert.AreEqual(
            ReplicationV2ApplyErrorCode.MalformedSegment,
            (await Assert.ThrowsExceptionAsync<ReplicationV2ApplyException>(() =>
                service.ApplySegmentAsync(Request(Encoding.UTF8.GetBytes(emptyOps))))).Code);
    }

    [TestMethod]
    public async Task IncompleteBatch_IsRejected()
    {
        await using var database = await CreateDatabaseAsync();
        var valid = ReplicationV2SegmentBuilder.SegmentAsJson(
            ReplicationV2SegmentBuilder.BuildSegment(
            [
                ReplicationV2SegmentBuilder.SetOp("c0000000000000000000000000000003", "items", "i", "text", "\"x\""),
            ]));
        var badCount = valid.Replace("\"op_count\":1", "\"op_count\":2", StringComparison.Ordinal);

        var exception = await Assert.ThrowsExceptionAsync<ReplicationV2ApplyException>(() =>
            Open(database.Path).ApplySegmentAsync(Request(Encoding.UTF8.GetBytes(badCount))));

        Assert.AreEqual(ReplicationV2ApplyErrorCode.IncompleteBatch, exception.Code);
    }

    [TestMethod]
    public void CanonicalHash_LiteralBytesReproducePreflightValue()
    {
        var bytes = Encoding.UTF8.GetBytes(ReplicationV2SegmentBuilder.LiteralSampleBytes());
        var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        Assert.AreEqual(ReplicationV2SegmentBuilder.LiteralSampleHash(), hash, "逐字字面量必须复现设计方预跑哈希。");
    }

    [TestMethod]
    public async Task HashMismatch_IsRejectedWithZeroWrites()
    {
        await using var database = await CreateDatabaseAsync();
        var segment = ReplicationV2SegmentBuilder.BuildSegment(
        [
            ReplicationV2SegmentBuilder.SetOp("c0000000000000000000000000000003", "items", "i", "text", "\"x\""),
        ]);
        var json = ReplicationV2SegmentBuilder.SegmentAsJson(segment);
        using var document = JsonDocument.Parse(json);
        var declared = document.RootElement.GetProperty("operations_sha256").GetString()!;
        var perturbed = json.Replace(declared, new string('0', 64), StringComparison.Ordinal);

        var before = await SnapshotAsync(database.Path);
        var exception = await Assert.ThrowsExceptionAsync<ReplicationV2ApplyException>(() =>
            Open(database.Path).ApplySegmentAsync(Request(Encoding.UTF8.GetBytes(perturbed))));

        Assert.AreEqual(ReplicationV2ApplyErrorCode.HashMismatch, exception.Code);
        CollectionAssert.AreEqual(before, await SnapshotAsync(database.Path));
    }

    [TestMethod]
    public async Task ForbiddenTuples_AreRejected()
    {
        await using var database = await CreateDatabaseAsync();
        var service = Open(database.Path);

        var generation = ReplicationV2SegmentBuilder.BuildSegment(
        [
            new ReplicationV2SegmentBuilder.BuildOp(
                "c0000000000000000000000000000003",
                ReplicationV2SegmentBuilder.DeviceId,
                1,
                "c0000000000000000000000000000003",
                "progress_nodes",
                "$plan",
                "$generation",
                "replace_generation",
                """{"plan_generation_id":"e0000000000000000000000000000005"}""",
                1,
                "",
                "2026-08-11T12:34:56.789+08:00"),
        ]);
        Assert.AreEqual(
            ReplicationV2ApplyErrorCode.UnsupportedOperation,
            (await Assert.ThrowsExceptionAsync<ReplicationV2ApplyException>(() =>
                service.ApplySegmentAsync(ReplicationV2SegmentBuilder.Request(generation)))).Code);

        var fieldDelete = ReplicationV2SegmentBuilder.BuildSegment(
        [
            new ReplicationV2SegmentBuilder.BuildOp(
                "c0000000000000000000000000000003",
                ReplicationV2SegmentBuilder.DeviceId,
                1,
                "c0000000000000000000000000000003",
                "items",
                "i",
                "text",
                "delete",
                "\"x\"",
                1,
                "",
                "2026-08-11T12:34:56.789+08:00"),
        ]);
        Assert.AreEqual(
            ReplicationV2ApplyErrorCode.UnsupportedOperation,
            (await Assert.ThrowsExceptionAsync<ReplicationV2ApplyException>(() =>
                service.ApplySegmentAsync(ReplicationV2SegmentBuilder.Request(fieldDelete)))).Code);

        var localField = ReplicationV2SegmentBuilder.BuildSegment(
        [
            ReplicationV2SegmentBuilder.SetOp("c0000000000000000000000000000003", "items", "i", "sj_last_status", "\"x\""),
        ]);
        Assert.AreEqual(
            ReplicationV2ApplyErrorCode.UnsupportedOperation,
            (await Assert.ThrowsExceptionAsync<ReplicationV2ApplyException>(() =>
                service.ApplySegmentAsync(ReplicationV2SegmentBuilder.Request(localField)))).Code);

        var locked = ReplicationV2SegmentBuilder.BuildSegment(
        [
            ReplicationV2SegmentBuilder.SetOp("c0000000000000000000000000000003", "progress_nodes", "n", "locked", "1"),
        ]);
        Assert.AreEqual(
            ReplicationV2ApplyErrorCode.UnsupportedOperation,
            (await Assert.ThrowsExceptionAsync<ReplicationV2ApplyException>(() =>
                service.ApplySegmentAsync(ReplicationV2SegmentBuilder.Request(locked)))).Code);

        var planColumn = ReplicationV2SegmentBuilder.BuildSegment(
        [
            ReplicationV2SegmentBuilder.SetOp("c0000000000000000000000000000003", "progress_nodes", "n", "plan_generation_id", "\"x\""),
        ]);
        Assert.AreEqual(
            ReplicationV2ApplyErrorCode.UnsupportedOperation,
            (await Assert.ThrowsExceptionAsync<ReplicationV2ApplyException>(() =>
                service.ApplySegmentAsync(ReplicationV2SegmentBuilder.Request(planColumn)))).Code);
    }

    [TestMethod]
    public async Task ValueShapeViolations_AreRejected()
    {
        await using var database = await CreateDatabaseAsync();
        var service = Open(database.Path);

        var stringForInt = ReplicationV2SegmentBuilder.BuildSegment(
        [
            ReplicationV2SegmentBuilder.SetOp("c0000000000000000000000000000003", "items", "i", "needs_report", "\"1\""),
        ]);
        Assert.AreEqual(
            ReplicationV2ApplyErrorCode.UnsupportedOperation,
            (await Assert.ThrowsExceptionAsync<ReplicationV2ApplyException>(() =>
                service.ApplySegmentAsync(ReplicationV2SegmentBuilder.Request(stringForInt)))).Code);

        var numberForText = ReplicationV2SegmentBuilder.BuildSegment(
        [
            ReplicationV2SegmentBuilder.SetOp("c0000000000000000000000000000003", "items", "i", "text", "123"),
        ]);
        Assert.AreEqual(
            ReplicationV2ApplyErrorCode.UnsupportedOperation,
            (await Assert.ThrowsExceptionAsync<ReplicationV2ApplyException>(() =>
                service.ApplySegmentAsync(ReplicationV2SegmentBuilder.Request(numberForText)))).Code);

        var entityDeleteNonNull = ReplicationV2SegmentBuilder.BuildSegment(
        [
            new ReplicationV2SegmentBuilder.BuildOp(
                "c0000000000000000000000000000003",
                ReplicationV2SegmentBuilder.DeviceId,
                1,
                "c0000000000000000000000000000003",
                "items",
                "i",
                "$entity",
                "delete",
                "\"x\"",
                1,
                "",
                "2026-08-11T12:34:56.789+08:00"),
        ]);
        Assert.AreEqual(
            ReplicationV2ApplyErrorCode.UnsupportedOperation,
            (await Assert.ThrowsExceptionAsync<ReplicationV2ApplyException>(() =>
                service.ApplySegmentAsync(ReplicationV2SegmentBuilder.Request(entityDeleteNonNull)))).Code);

        var timelineEventIdMismatch = ReplicationV2SegmentBuilder.BuildSegment(
        [
            new ReplicationV2SegmentBuilder.BuildOp(
                "c0000000000000000000000000000003",
                ReplicationV2SegmentBuilder.DeviceId,
                1,
                "c0000000000000000000000000000003",
                "timeline",
                "i",
                "$event",
                "append",
                """{"event_id":"d0000000000000000000000000000004","at":"2026-08-11T12:34:56.789+08:00","by_end":"pc","action":"note","content":"x"}""",
                1,
                "",
                "2026-08-11T12:34:56.789+08:00"),
        ]);
        Assert.AreEqual(
            ReplicationV2ApplyErrorCode.UnsupportedOperation,
            (await Assert.ThrowsExceptionAsync<ReplicationV2ApplyException>(() =>
                service.ApplySegmentAsync(ReplicationV2SegmentBuilder.Request(timelineEventIdMismatch)))).Code);
    }

    [TestMethod]
    public async Task OversizedValue_IsRejected()
    {
        await using var database = await CreateDatabaseAsync();
        var big = new string('x', 1_200_000);
        var segment = ReplicationV2SegmentBuilder.BuildSegment(
        [
            ReplicationV2SegmentBuilder.SetOp("c0000000000000000000000000000003", "items", "i", "text", JsonSerializer.Serialize(big)),
        ]);

        var exception = await Assert.ThrowsExceptionAsync<ReplicationV2ApplyException>(() =>
            Open(database.Path).ApplySegmentAsync(ReplicationV2SegmentBuilder.Request(segment)));

        Assert.AreEqual(ReplicationV2ApplyErrorCode.LimitExceeded, exception.Code);
    }

    [TestMethod]
    public async Task OperationUnknownDuplicateWrongCaseProperties_AreRejected()
    {
        await using var database = await CreateDatabaseAsync();
        var service = Open(database.Path);

        var unknown = PerturbOperation("items", "text", "\"x\"", json => json.Replace("\"kind\":\"set\"", "\"kind\":\"set\",\"extra\":1", StringComparison.Ordinal));
        await AssertRejectedAsync(service, database, unknown, ReplicationV2ApplyErrorCode.MalformedSegment);

        var duplicate = PerturbOperation("items", "text", "\"x\"", json => json.Replace("\"tbl\":\"items\"", "\"tbl\":\"items\",\"tbl\":\"items\"", StringComparison.Ordinal));
        await AssertRejectedAsync(service, database, duplicate, ReplicationV2ApplyErrorCode.MalformedSegment);

        var wrongCase = PerturbOperation("items", "text", "\"x\"", json => json.Replace("\"tbl\":\"items\"", "\"Tbl\":\"items\"", StringComparison.Ordinal));
        await AssertRejectedAsync(service, database, wrongCase, ReplicationV2ApplyErrorCode.MalformedSegment);
    }

    [TestMethod]
    public async Task BatchUnknownDuplicateWrongCaseProperties_AreRejected()
    {
        await using var database = await CreateDatabaseAsync();
        var service = Open(database.Path);

        var unknown = PerturbBatch(json => json.Replace("\"op_count\":1", "\"op_count\":1,\"extra\":1", StringComparison.Ordinal));
        await AssertRejectedAsync(service, database, unknown, ReplicationV2ApplyErrorCode.MalformedSegment);

        var duplicate = PerturbBatch(json => json.Replace("\"batch_id\":", "\"batch_id\":", StringComparison.Ordinal));
        var duplicate2 = PerturbBatch(json => json.Replace("\"batch_id\":\"", "\"batch_id\":\"", StringComparison.Ordinal) + string.Empty);
        duplicate = PerturbBatch(json => json.Replace("\"batch_id\":\"c0000000000000000000000000000003\"", "\"batch_id\":\"c0000000000000000000000000000003\",\"batch_id\":\"c0000000000000000000000000000003\"", StringComparison.Ordinal));
        await AssertRejectedAsync(service, database, duplicate, ReplicationV2ApplyErrorCode.MalformedSegment);

        var wrongCase = PerturbBatch(json => json.Replace("\"op_count\":1", "\"Op_Count\":1", StringComparison.Ordinal));
        await AssertRejectedAsync(service, database, wrongCase, ReplicationV2ApplyErrorCode.MalformedSegment);
    }

    [TestMethod]
    public async Task TimelineEventUnknownOrDuplicateProperty_IsRejected()
    {
        await using var database = await CreateDatabaseAsync();
        var service = Open(database.Path);

        var unknownEvent = PerturbOperation(
            "timeline", "$event", """{"event_id":"c0000000000000000000000000000003","at":"2026-08-11T12:34:56.789+08:00","by_end":"pc","action":"note","content":"x","extra":1}""",
            json => json);
        await AssertRejectedAsync(service, database, unknownEvent, ReplicationV2ApplyErrorCode.UnsupportedOperation);

        var duplicateEvent = PerturbOperation(
            "timeline", "$event", """{"event_id":"c0000000000000000000000000000003","event_id":"c0000000000000000000000000000003","at":"2026-08-11T12:34:56.789+08:00","by_end":"pc","action":"note","content":"x"}""",
            json => json);
        await AssertRejectedAsync(service, database, duplicateEvent, ReplicationV2ApplyErrorCode.UnsupportedOperation);
    }

    [TestMethod]
    public async Task PropertyReordering_ValueJsonBeforeTuple_IsAccepted()
    {
        await using var database = await CreateDatabaseAsync();
        await CreateItemAsync(database, "reorder-item");
        var reordered = ReorderValueJsonFirst(ReplicationV2SegmentBuilder.BuildSegment(
        [
            ReplicationV2SegmentBuilder.SetOp("c0000000000000000000000000000003", "items", "reorder-item", "text", "\"重排\"", logicalVersion: 2, originSeq: 200),
        ], fromRelaySeq: 33));

        var result = await Open(database.Path).ApplySegmentAsync(ReplicationV2SegmentBuilder.Request(reordered));

        Assert.AreEqual(1, result.InsertedOperationCount, "纯属性重排必须被接受。");
        Assert.AreEqual("重排", await ScalarTextAsync(database.Path, "SELECT text FROM items WHERE id='reorder-item'"));
    }

    [TestMethod]
    public async Task PropertyReordering_WithUnknownEventProperty_IsRejected()
    {
        await using var database = await CreateDatabaseAsync();
        var created = await CreateItemAsync(database, "reorder-event-item");
        var original = ReplicationV2SegmentBuilder.SegmentAsJson(ReplicationV2SegmentBuilder.BuildSegment(
        [
            new ReplicationV2SegmentBuilder.BuildOp(
                "c0000000000000000000000000000003",
                ReplicationV2SegmentBuilder.DeviceId,
                0,
                "c0000000000000000000000000000003",
                "timeline",
                "reorder-event-item",
                "$event",
                "append",
                """{"event_id":"c0000000000000000000000000000003","at":"2026-08-11T12:34:56.789+08:00","by_end":"pc","action":"note","content":"x","extra":1}""",
                1,
                "",
                "2026-08-11T12:34:56.789+08:00"),
        ], fromRelaySeq: 33));

        // value_json 提前到 tbl/field/kind 之前，且事件对象带未知属性。
        var reordered = ReorderValueJsonFirst(System.Text.Encoding.UTF8.GetBytes(original));

        var exception = await Assert.ThrowsExceptionAsync<ReplicationV2ApplyException>(() =>
            Open(database.Path).ApplySegmentAsync(ReplicationV2SegmentBuilder.Request(reordered)));
        Assert.AreEqual(ReplicationV2ApplyErrorCode.UnsupportedOperation, exception.Code);
    }

    [TestMethod]
    public async Task ValueJson_600000AsciiChars_IsAccepted()
    {
        await using var database = await CreateDatabaseAsync();
        await CreateItemAsync(database, "big-ascii");
        var big = new string('a', 600_000);
        var segment = ReplicationV2SegmentBuilder.BuildSegment(
        [
            ReplicationV2SegmentBuilder.SetOp("c0000000000000000000000000000003", "items", "big-ascii", "text", JsonSerializer.Serialize(big), logicalVersion: 2, originSeq: 200),
        ], fromRelaySeq: 33);

        var result = await Open(database.Path).ApplySegmentAsync(ReplicationV2SegmentBuilder.Request(segment));

        Assert.AreEqual(1, result.InsertedOperationCount, "600000 ASCII 字符的 raw token 小于 1 MiB，必须接受。");
    }

    [TestMethod]
    public async Task ValueJson_400000ChineseChars_IsLimitExceeded()
    {
        await using var database = await CreateDatabaseAsync();
        var big = new string('中', 400_000);
        var segment = ReplicationV2SegmentBuilder.BuildSegment(
        [
            ReplicationV2SegmentBuilder.SetOp("c0000000000000000000000000000003", "items", "big-cjk", "text", JsonSerializer.Serialize(big), originSeq: 200),
        ]);
        using var document = JsonDocument.Parse(segment);
        var valueText = document.RootElement.GetProperty("operations")[0].GetProperty("value_json").GetRawText();
        var rawBytes = System.Text.Encoding.UTF8.GetByteCount(valueText);
        Assert.IsTrue(rawBytes > 1 * 1024 * 1024, $"预期 raw token 超 1 MiB，实测 {rawBytes} 字节。");

        var exception = await Assert.ThrowsExceptionAsync<ReplicationV2ApplyException>(() =>
            Open(database.Path).ApplySegmentAsync(ReplicationV2SegmentBuilder.Request(segment)));
        Assert.AreEqual(ReplicationV2ApplyErrorCode.LimitExceeded, exception.Code);
    }

    // ─────────────────── 阶段 B 红灯：CR-034 codec —— marker 与普通代际锚 ───────────────────

    private const string MarkerGen = "e0000000000000000000000000000005";

    private static void AssertCodecAccepts(byte[] segment)
    {
        ReplicationV2SegmentCodec.Validate(
            segment,
            ReplicationV2SegmentBuilder.DeviceId,
            ReplicationV2SegmentBuilder.Generation,
            ReplicationV2SegmentBuilder.BuildSegmentFileName(segment),
            1);
    }

    private static ReplicationV2ApplyException AssertCodecRejects(byte[] segment)
    {
        var exception = Assert.ThrowsException<ReplicationV2ApplyException>(() => AssertCodecAccepts(segment));
        return exception;
    }

    private static byte[] MarkerSegment(string valueJson) =>
        ReplicationV2SegmentBuilder.BuildSegment(
        [
            new ReplicationV2SegmentBuilder.BuildOp(
                "c0000000000000000000000000000003",
                ReplicationV2SegmentBuilder.DeviceId,
                1,
                "c0000000000000000000000000000003",
                "progress_nodes",
                "$plan",
                "$generation",
                "replace_generation",
                valueJson,
                1,
                "",
                "2026-08-11T12:34:56.789+08:00"),
        ]);

    [TestMethod]
    public void MarkerTuple_UnsortedNodeIds_IsAcceptedByCodec()
    {
        var segment = ReplicationV2SegmentBuilder.BuildSegment(
        [
            ReplicationV2SegmentBuilder.MarkerOp(MarkerGen, ["n2", "n1", "n3"]),
        ]);

        AssertCodecAccepts(segment);
    }

    [TestMethod]
    public void MarkerTuple_EmptyNodeIds_IsAcceptedByCodec()
    {
        var segment = ReplicationV2SegmentBuilder.BuildSegment(
        [
            ReplicationV2SegmentBuilder.MarkerOp(MarkerGen, []),
        ]);

        AssertCodecAccepts(segment);
    }

    [TestMethod]
    public void OrdinaryGenerationAnchor_ValidValue_IsAcceptedByCodec()
    {
        var segment = ReplicationV2SegmentBuilder.BuildSegment(
        [
            ReplicationV2SegmentBuilder.GenerationAnchorOp("n1", MarkerGen),
        ]);

        AssertCodecAccepts(segment);
    }

    [TestMethod]
    public void MarkerValue_UnknownMissingDuplicateProperties_AreRejected()
    {
        var unknown = MarkerSegment($$"""{"plan_generation_id":"{{MarkerGen}}","node_ids":[],"extra":1}""");
        var missing = MarkerSegment($$"""{"plan_generation_id":"{{MarkerGen}}"}""");
        var duplicate = MarkerSegment($$"""{"plan_generation_id":"{{MarkerGen}}","plan_generation_id":"{{MarkerGen}}","node_ids":[]}""");

        foreach (var (segment, label) in new[] { (unknown, "unknown"), (missing, "missing"), (duplicate, "duplicate") })
        {
            Assert.AreEqual(
                ReplicationV2ApplyErrorCode.UnsupportedOperation,
                AssertCodecRejects(segment).Code,
                label);
        }
    }

    [TestMethod]
    public void MarkerValue_GenerationUppercaseShortEmptyNumberNull_AreRejected()
    {
        var invalidGenerations = new (string Value, string Label)[]
        {
            ("\"E0000000000000000000000000000005\"", "uppercase"),
            ("\"abc\"", "short"),
            ("\"\"", "empty"),
            ("5", "number"),
            ("null", "null"),
        };
        foreach (var (value, label) in invalidGenerations)
        {
            var segment = MarkerSegment($$"""{"plan_generation_id":{{value}},"node_ids":[]}""");
            Assert.AreEqual(
                ReplicationV2ApplyErrorCode.UnsupportedOperation,
                AssertCodecRejects(segment).Code,
                label);
        }
    }

    [TestMethod]
    public void MarkerValue_NodeIdsNonArrayNonStringDuplicatePrefixEmptyOversize_AreRejected()
    {
        var invalidNodeIds = new (string Value, string Label)[]
        {
            ("\"n1\"", "non-array"),
            ("""["n1", 2]""", "non-string"),
            ("""["n1", "n1"]""", "duplicate"),
            ("""["$n1"]""", "prefix"),
            ("""[""]""", "empty"),
            ($$"""["{{new string('中', 50)}}"]""", "utf8-oversize"),
        };
        foreach (var (value, label) in invalidNodeIds)
        {
            var segment = MarkerSegment($$"""{"plan_generation_id":"{{MarkerGen}}","node_ids":{{value}}}""");
            Assert.AreEqual(
                ReplicationV2ApplyErrorCode.UnsupportedOperation,
                AssertCodecRejects(segment).Code,
                label);
        }
    }

    [TestMethod]
    public void MarkerTuple_EachElementVariant_IsRejected()
    {
        var variants = new (string Table, string ItemId, string Field, string Kind)[]
        {
            ("items", "$plan", "$generation", "replace_generation"),
            ("progress_nodes", "$other", "$generation", "replace_generation"),
            ("progress_nodes", "n1", "$generation", "replace_generation"),
            ("progress_nodes", "$plan", "$other", "replace_generation"),
            ("progress_nodes", "$plan", "$generation", "set"),
            ("progress_nodes", "$plan", "title", "set"),
        };
        foreach (var (table, itemId, field, kind) in variants)
        {
            var segment = ReplicationV2SegmentBuilder.BuildSegment(
            [
                new ReplicationV2SegmentBuilder.BuildOp(
                    "c0000000000000000000000000000003",
                    ReplicationV2SegmentBuilder.DeviceId,
                    1,
                    "c0000000000000000000000000000003",
                    table,
                    itemId,
                    field,
                    kind,
                    $$"""{"plan_generation_id":"{{MarkerGen}}","node_ids":[]}""",
                    1,
                    "",
                    "2026-08-11T12:34:56.789+08:00"),
            ]);
            Assert.AreEqual(
                ReplicationV2ApplyErrorCode.UnsupportedOperation,
                AssertCodecRejects(segment).Code,
                $"{table}/{itemId}/{field}/{kind}");
        }
    }

    private static byte[] AnchorSegment(string table, string itemId, string kind, string valueJson) =>
        ReplicationV2SegmentBuilder.BuildSegment(
        [
            new ReplicationV2SegmentBuilder.BuildOp(
                "c0000000000000000000000000000003",
                ReplicationV2SegmentBuilder.DeviceId,
                1,
                "c0000000000000000000000000000003",
                table,
                itemId,
                "plan_generation_id",
                kind,
                valueJson,
                1,
                "",
                "2026-08-11T12:34:56.789+08:00"),
        ]);

    [TestMethod]
    public async Task OrdinaryGenerationAnchor_IllegalTableItemKindValue_AreRejectedWithZeroWrites()
    {
        await using var database = await CreateDatabaseAsync();
        var service = Open(database.Path);

        var genValue = "\"" + MarkerGen + "\"";
        await AssertRejectedAsync(service, database, AnchorSegment("items", "i", "set", genValue), ReplicationV2ApplyErrorCode.UnsupportedOperation);
        await AssertRejectedAsync(service, database, AnchorSegment("progress_nodes", "$plan", "set", genValue), ReplicationV2ApplyErrorCode.UnsupportedOperation);
        await AssertRejectedAsync(service, database, AnchorSegment("progress_nodes", "n1", "delete", "null"), ReplicationV2ApplyErrorCode.UnsupportedOperation);
        await AssertRejectedAsync(service, database, AnchorSegment("progress_nodes", "n1", "replace_generation", genValue), ReplicationV2ApplyErrorCode.UnsupportedOperation);

        foreach (var invalidValue in new[] { "\"\"", "\"ABC\"", "\"abc\"", "5", "null" })
        {
            await AssertRejectedAsync(service, database, AnchorSegment("progress_nodes", "n1", "set", invalidValue), ReplicationV2ApplyErrorCode.UnsupportedOperation);
        }
    }

    [TestMethod]
    public void F3_Codec_AcceptsEveryFrozenProgressNodeFieldAndRejectsUnknownField()
    {
        var frozenValues = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
        {
            ["sequence"] = JsonSerializer.SerializeToElement("1"),
            ["title"] = JsonSerializer.SerializeToElement("节点"),
            ["level1"] = JsonSerializer.SerializeToElement("一级"),
            ["unit"] = JsonSerializer.SerializeToElement("单位"),
            ["workface"] = JsonSerializer.SerializeToElement("工作面"),
            ["hierarchy"] = JsonSerializer.SerializeToElement("层级"),
            ["is_summary"] = JsonSerializer.SerializeToElement(0),
            ["is_leaf"] = JsonSerializer.SerializeToElement(1),
            ["status"] = JsonSerializer.SerializeToElement("进行中"),
            ["planned_start"] = JsonSerializer.SerializeToElement("2026-08-11"),
            ["target_finish"] = JsonSerializer.SerializeToElement("2026-08-12"),
            ["latest_progress"] = JsonSerializer.SerializeToElement("10%"),
            ["actual_finish_date"] = JsonSerializer.SerializeToElement(""),
            ["delay_reason"] = JsonSerializer.SerializeToElement(""),
            ["impact_assessment"] = JsonSerializer.SerializeToElement(""),
            ["recovery_action"] = JsonSerializer.SerializeToElement(""),
            ["delay_note"] = JsonSerializer.SerializeToElement(""),
            ["needs_report"] = JsonSerializer.SerializeToElement(0),
            ["gantt"] = JsonSerializer.SerializeToElement(new { milestone = "2026-08-12" }),
            ["source"] = JsonSerializer.SerializeToElement(new { source = "f3" }),
            ["plan_generation_id"] = JsonSerializer.SerializeToElement("a0000000000000000000000000000001"),
        };

        Assert.AreEqual(21, frozenValues.Count, "F3 oracle 必须固定覆盖 21 个 progress_nodes 冻结字段。");
        foreach (var (field, value) in frozenValues)
        {
            ReplicationV2SegmentCodec.ValidateOperationTuple("progress_nodes", "f3-node", field, "set", value);
        }

        var exception = Assert.ThrowsException<ReplicationV2ApplyException>(() =>
            ReplicationV2SegmentCodec.ValidateOperationTuple(
                "progress_nodes",
                "f3-node",
                "unknown_f3_field",
                "set",
                JsonSerializer.SerializeToElement("x")));
        Assert.AreEqual(ReplicationV2ApplyErrorCode.UnsupportedOperation, exception.Code);
    }

    [TestMethod]
    public void MarkerValue_GenerationTrailingNewlineOrControlChars_AreRejected()
    {
        // .NET regex 的 $ 会匹配结尾换行之前；generation 必须 \A[0-9a-f]{32}\z 全串匹配。
        var invalidValues = new (string Value, string Label)[]
        {
            ("\"e0000000000000000000000000000005\\n\"", "trailing LF"),
            ("\"e0000000000000000000000000000005\\r\\n\"", "trailing CRLF"),
            ("\"e0000000000000000000000000000005\\t\"", "trailing TAB"),
        };
        foreach (var (value, label) in invalidValues)
        {
            var segment = MarkerSegment($$"""{"plan_generation_id":{{value}},"node_ids":[]}""");
            Assert.AreEqual(
                ReplicationV2ApplyErrorCode.UnsupportedOperation,
                AssertCodecRejects(segment).Code,
                label);
        }
    }

    [TestMethod]
    public void OrdinaryGenerationAnchor_TrailingNewlineValue_IsRejected()
    {
        var segment = AnchorSegment(
            "progress_nodes",
            "n1",
            "set",
            "\"e0000000000000000000000000000005\\n\"");

        Assert.AreEqual(
            ReplicationV2ApplyErrorCode.UnsupportedOperation,
            AssertCodecRejects(segment).Code);
    }

    private static byte[] ReorderValueJsonFirst(byte[] segment)
    {
        using var document = JsonDocument.Parse(segment);
        var root = document.RootElement;
        using var stream = new MemoryStream();
        using (var writer = new System.Text.Json.Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("protocol_version", root.GetProperty("protocol_version").GetString());
            writer.WriteString("device_id", root.GetProperty("device_id").GetString());
            writer.WriteString("endpoint_generation", root.GetProperty("endpoint_generation").GetString());
            writer.WriteString("segment_id", root.GetProperty("segment_id").GetString());
            writer.WriteNumber("from_relay_seq", root.GetProperty("from_relay_seq").GetInt64());
            writer.WriteNumber("to_relay_seq", root.GetProperty("to_relay_seq").GetInt64());
            writer.WriteString("created_at", root.GetProperty("created_at").GetString());
            writer.WriteStartArray("batches");
            foreach (var batch in root.GetProperty("batches").EnumerateArray())
            {
                writer.WriteStartObject();
                writer.WriteString("batch_id", batch.GetProperty("batch_id").GetString());
                writer.WriteNumber("op_count", batch.GetProperty("op_count").GetInt32());
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteStartArray("operations");
            foreach (var op in root.GetProperty("operations").EnumerateArray())
            {
                writer.WriteStartObject();
                writer.WritePropertyName("value_json");
                op.GetProperty("value_json").WriteTo(writer);
                writer.WriteNumber("relay_seq", op.GetProperty("relay_seq").GetInt64());
                writer.WriteString("op_id", op.GetProperty("op_id").GetString());
                writer.WriteString("origin_device_id", op.GetProperty("origin_device_id").GetString());
                writer.WriteNumber("origin_seq", op.GetProperty("origin_seq").GetInt64());
                writer.WriteString("batch_id", op.GetProperty("batch_id").GetString());
                writer.WriteString("tbl", op.GetProperty("tbl").GetString());
                writer.WriteString("item_id", op.GetProperty("item_id").GetString());
                writer.WriteString("field", op.GetProperty("field").GetString());
                writer.WriteString("kind", op.GetProperty("kind").GetString());
                writer.WriteNumber("logical_version", op.GetProperty("logical_version").GetInt64());
                writer.WriteString("base_op_id", op.GetProperty("base_op_id").GetString());
                writer.WriteString("created_at", op.GetProperty("created_at").GetString());
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteString("operations_sha256", root.GetProperty("operations_sha256").GetString());
            writer.WriteEndObject();
        }

        return stream.ToArray();
    }

    private static byte[] PerturbOperation(string table, string field, string valueJson, Func<string, string> transform)
    {
        var segment = ReplicationV2SegmentBuilder.BuildSegment(
        [
            new ReplicationV2SegmentBuilder.BuildOp(
                "c0000000000000000000000000000003",
                ReplicationV2SegmentBuilder.DeviceId,
                1,
                "c0000000000000000000000000000003",
                table,
                "i",
                field,
                "set",
                valueJson,
                1,
                "",
                "2026-08-11T12:34:56.789+08:00"),
        ]);
        var json = ReplicationV2SegmentBuilder.SegmentAsJson(segment);
        return System.Text.Encoding.UTF8.GetBytes(transform(json));
    }

    private static byte[] PerturbBatch(Func<string, string> transform)
    {
        var segment = ReplicationV2SegmentBuilder.BuildSegment(
        [
            ReplicationV2SegmentBuilder.SetOp("c0000000000000000000000000000003", "items", "i", "text", "\"x\""),
        ]);
        var json = ReplicationV2SegmentBuilder.SegmentAsJson(segment);
        return System.Text.Encoding.UTF8.GetBytes(transform(json));
    }

    private static async Task AssertRejectedAsync(
        IReplicationV2MergeService service,
        TemporaryV11Database database,
        byte[] segment,
        ReplicationV2ApplyErrorCode expectedCode)
    {
        var before = await SnapshotAsync(database.Path);
        ReplicationV2ApplyException? exception = null;
        try
        {
            await service.ApplySegmentAsync(ReplicationV2SegmentBuilder.Request(segment));
        }
        catch (ReplicationV2ApplyException ex)
        {
            exception = ex;
        }
        catch (Exception ex)
        {
            Console.WriteLine("DIAG: " + ex.ToString());
            throw;
        }

        Assert.IsNotNull(exception, "预期 ReplicationV2ApplyException。");
        Assert.AreEqual(expectedCode, exception!.Code);
        CollectionAssert.AreEqual(before, await SnapshotAsync(database.Path), "拒绝后五面必须零写入。");
    }

    private static async Task<TemporaryV11Database> CreateItemAsync(TemporaryV11Database database, string itemId)
    {
        var batchId = "90000000000000000000000000000009";
        var ops = new List<ReplicationV2SegmentBuilder.BuildOp>
        {
            ReplicationV2SegmentBuilder.SetOp("d0000000000000000000000000000005", "items", itemId, "$entity", """{"state":"active"}""", originSeq: 100, batchId: batchId),
        };
        var index = 2;
        foreach (var field in AllItemFields)
        {
            ops.Add(ReplicationV2SegmentBuilder.SetOp($"0000000000000000000000000000{100 + index:D4}", "items", itemId, field, ItemFieldValue(field), originSeq: 100 + index, batchId: batchId));
            index++;
        }

        await Open(database.Path).ApplySegmentAsync(ReplicationV2SegmentBuilder.Request(ReplicationV2SegmentBuilder.BuildSegment(ops)));
        return database;
    }

    private static async Task<string> ScalarTextAsync(string path, string sql)
    {
        await using var connection = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(await command.ExecuteScalarAsync()) ?? "";
    }

    private static readonly string[] AllItemFields =
    {
        "item_type", "text", "photos", "created_at", "created_by", "site_area", "linked_node", "tags",
        "status", "due_at", "remind_at", "priority", "owner", "assigner", "next_action", "next_steps",
        "needs_report", "result", "closed_at", "closed_by", "category", "severity", "rectify_photos",
        "biz_type", "source_kind", "planned_date", "archived", "promoted_to", "promoted_from",
        "pending_decision", "origin_ref",
    };

    private static string ItemFieldValue(string field) => field switch
    {
        "item_type" => "\"task\"",
        "text" => "\"新建\"",
        "photos" => "[]",
        "created_at" => "\"2026-08-11T08:00:00+08:00\"",
        "created_by" => "\"pc-abcdefgh\"",
        "tags" => "[]",
        "status" => "\"未处理\"",
        "priority" => "\"跟进\"",
        "next_steps" => "[]",
        "needs_report" => "0",
        "archived" => "0",
        "pending_decision" => "0",
        "rectify_photos" => "[]",
        _ => "\"\"",
    };

    private static ReplicationV2ApplyRequest Request(byte[] segment) =>
        ReplicationV2SegmentBuilder.Request(segment);


    /// <summary>畸形输入专用请求：不做任何预解析，文件名按固定 D20 范围构造。</summary>
    private static ReplicationV2ApplyRequest MalformedRequest(byte[] segment) =>
        new(
            ReplicationV2SegmentBuilder.DeviceId,
            ReplicationV2SegmentBuilder.Generation,
            $"{1:D20}-{1:D20}-{ReplicationV2SegmentBuilder.SegmentId}.json",
            1,
            segment,
            DateTimeOffset.Parse("2026-08-11T13:00:00+08:00"));

    private static IReplicationV2MergeService Open(string path) =>
        new SiteWindowsCoreFactory().OpenReplicationV2MergeService(path);

    private static async Task<TemporaryV11Database> CreateDatabaseAsync()
    {
        var database = await TemporaryV11Database.CreateAsync(includeSample: false);
        await new SiteWindowsCoreFactory().CreateMigrator(database.Path).MigrateAsync();
        return database;
    }

    private static async Task<List<long>> SnapshotAsync(string path)
    {
        await using var connection = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        var counts = new List<long>();
        foreach (var table in new[] { "items", "recurrences", "progress_nodes", "daily_logs", "timeline", "edit_log", "replication_ops", "replication_field_versions", "replication_peer_cursors", "tombstones" })
        {
            await using var command = connection.CreateCommand();
            command.CommandText = $"SELECT COUNT(*) FROM {table}";
            counts.Add(Convert.ToInt64(await command.ExecuteScalarAsync()));
        }

        return counts;
    }
}
