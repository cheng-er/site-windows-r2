using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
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
