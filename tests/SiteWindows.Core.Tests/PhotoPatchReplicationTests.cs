using System.IO;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SiteWindows.Core.Contracts;
using SiteWindows.Core.Models;
using SiteWindows.Core.Tests.Support;

namespace SiteWindows.Core.Tests;

/// <summary>
/// CR-B10 ③（用户裁定：先补往返测试）。
///
/// <para>
/// To Do 化那一轮为了「添加文件」把 <c>photos</c> 加进了 <c>SqliteItemWriter.PatchableFields</c>——
/// 而 <c>photos</c> 在 <see cref="SiteWindows.Core.Internal.ItemSurface"/> 的复制面里，
/// 也就是说电脑端改照片会顺着 C2C 复制走到对端电脑。这条链路此前零测试。
/// </para>
///
/// <para>
/// 本文件钉四件事：①合法的共同照片路径能补丁；②写入口拒越界路径；③补丁值能原样往返到对端库；④合并处不设防但取图层必设防。
/// </para>
/// </summary>
[TestClass]
public sealed class PhotoPatchReplicationTests
{
    private const string BusinessDate = "2026-08-13";

    [TestMethod]
    public async Task PatchPhotos_AcceptsCanonicalPathAndRejectsEscape()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);
        var item = await writer.CreateAsync(new ItemDraft
        {
            ItemType = "task",
            Text = "加个文件",
            BusinessDate = BusinessDate,
        });

        var good = $"{BusinessDate}/原图/{item.Id}/a.jpg";
        var patched = await writer.PatchAsync(
            item.Id,
            new ItemPatch(new Dictionary<string, object?> { ["photos"] = JsonSerializer.Serialize(new[] { good }) }));

        CollectionAssert.AreEqual(new[] { good }, ParsePhotos(patched.Photos));

        // 越界 / 绝对路径 / 别人的记录 ID 一律拒——共同照片树是同步面，放进去就等于让对端去取。
        foreach (var bad in new[]
                 {
                     "../escape.jpg",
                     "C:\\\\secret.jpg",
                     $"{BusinessDate}/原图/someone-else/a.jpg",
                 })
        {
            await Assert.ThrowsExceptionAsync<ArgumentException>(
                () => writer.PatchAsync(
                    item.Id,
                    new ItemPatch(new Dictionary<string, object?> { ["photos"] = JsonSerializer.Serialize(new[] { bad }) })),
                $"非法路径必须被拒：{bad}");
        }

        var afterRejects = (await OpenQuery(database).GetAllAsync()).Single(i => i.Id == item.Id);
        CollectionAssert.AreEqual(new[] { good }, ParsePhotos(afterRejects.Photos),
            "被拒的补丁不得留下任何痕迹。");
    }

    /// <summary>
    /// 往返：A 机补丁 photos → 把 A 机的状态当作对端状态喂给 B 机 → B 机拿到同一串路径。
    /// 这一跳走的是 C2C 复制面（<c>photos</c> 在 ReplicatedFields 里），不是手机下行。
    /// </summary>
    [TestMethod]
    public async Task PatchedPhotos_RoundTripToPeerDatabase()
    {
        await using var pcA = await CreateMigratedDatabaseAsync();
        await using var pcB = await CreateMigratedDatabaseAsync();
        var writerA = OpenWriter(pcA);
        var created = await writerA.CreateAsync(new ItemDraft
        {
            ItemType = "task",
            Text = "带照片往返",
            BusinessDate = BusinessDate,
        });

        var relative = $"{BusinessDate}/原图/{created.Id}/round-trip.jpg";
        var patched = await writerA.PatchAsync(
            created.Id,
            new ItemPatch(new Dictionary<string, object?> { ["photos"] = JsonSerializer.Serialize(new[] { relative }) }));

        var merge = new SiteWindows.Core.SiteWindowsCoreFactory().OpenPeerMergeService(pcB.Path);
        var result = await merge.MergePeerStateAsync(
            PeerState(patched),
            DateTimeOffset.Parse(patched.UpdatedAt).AddMinutes(1));

        Assert.IsFalse(result.Skipped, "对端状态必须被接收。");
        var mirrored = (await OpenQuery(pcB).GetAllAsync()).SingleOrDefault(i => i.Id == created.Id);
        Assert.IsNotNull(mirrored, "对端库必须落到这条事项。");
        CollectionAssert.AreEqual(
            new[] { relative },
            ParsePhotos(mirrored!.Photos),
            "照片路径必须原样往返，不能在复制面上被改写或吃掉。");
    }

    /// <summary>
    /// 反向：对端送来一条越界照片路径。
    ///
    /// <para>
    /// **实测现状**：C2C 合并不做照片路径校验（<c>ValidateCanonicalPhotoElements</c> 只在
    /// CreateAsync / PatchAsync 上），所以这条值会**原样落库**。这不是本轮 To Do 化改出来的 ——
    /// <c>photos</c> 一直在 <c>ItemSurface.ReplicatedFields</c> 里，合并一直是整条覆盖。
    /// </para>
    ///
    /// <para>
    /// 兜底在取图层：<see cref="AttachmentPathResolver"/> 对含 <c>..</c>、绝对路径、URI 的值直接抛，
    /// 所以落了库也取不出文件。本用例把这个分工钉住：**落库不设防、取图必设防**。
    /// 要不要在合并处也补一道，是设计方的决定（动的是禁区 Core）。
    /// </para>
    /// </summary>
    [TestMethod]
    public async Task PeerPhotosWithEscapePath_MayLandButAreNeverResolvable()
    {
        await using var database = await CreateMigratedDatabaseAsync();
        var writer = OpenWriter(database);
        var local = await writer.CreateAsync(new ItemDraft
        {
            ItemType = "task",
            Text = "对端送越界路径",
            BusinessDate = BusinessDate,
        });

        const string escape = "../../etc/passwd";
        // 时钟必须真的比本地新：本地是「现在」写的，写死一个过去的日子会整条不采纳（假绿）。
        var later = DateTimeOffset.Parse(local.UpdatedAt).AddMinutes(1);
        var hostile = local with
        {
            Text = "对端改过的正文",
            Photos = JsonSerializer.Serialize(new[] { escape }),
            UpdatedAt = later.ToString("yyyy-MM-ddTHH:mm:ss.fffzzz"),
            UpdatedAtMillis = local.UpdatedAtMillis + 60_000,
            SyncRev = local.SyncRev + 5,
        };

        var merge = new SiteWindows.Core.SiteWindowsCoreFactory().OpenPeerMergeService(database.Path);
        await merge.MergePeerStateAsync(PeerState(hostile), later.AddMinutes(1));

        var after = (await OpenQuery(database).GetAllAsync()).Single(i => i.Id == local.Id);
        Assert.AreEqual("对端改过的正文", after.Text, "对端这条本来就该被合并进来（否则下面的断言是假绿）。");
        CollectionAssert.Contains(ParsePhotos(after.Photos), escape,
            "现状：合并处不校验照片路径，越界值会原样落库。改了这条行为请一并改注释与设计文档。");

        // 但取不出来 —— 这才是真正兜住的那道。
        var resolver = new AttachmentPathResolver(new SyncOptions
        {
            DataDirectory = Path.GetDirectoryName(database.Path)!,
            SiteRecordDirectory = Path.GetDirectoryName(database.Path)!,
        });
        Assert.ThrowsException<ArgumentException>(
            () => resolver.Resolve(escape),
            "越界路径必须在取图层被拒。");
    }

    // ── 支撑 ──

    private static string PeerState(SiteItem item) =>
        JsonSerializer.Serialize(new PeerEndpointState
        {
            DeviceId = "pc-peer",
            GeneratedAt = "2026-08-13T12:00:00+08:00",
            SyncRevWatermark = item.SyncRev + 1,
            Items = [item],
            Timeline = [],
            Recurrences = [],
            ProgressNodes = [],
            DailyLogs = [],
            Tombstones = [],
        });

    private static string[] ParsePhotos(string json) =>
        JsonSerializer.Deserialize<string[]>(string.IsNullOrWhiteSpace(json) ? "[]" : json) ?? [];

    private static IItemWriter OpenWriter(TemporaryV11Database database) =>
        new SiteWindows.Core.SiteWindowsCoreFactory().OpenWriter(database.Path);

    private static IQueryService OpenQuery(TemporaryV11Database database) =>
        new SiteWindows.Core.SiteWindowsCoreFactory().OpenReadOnly(database.Path);

    private static async Task<TemporaryV11Database> CreateMigratedDatabaseAsync()
    {
        var database = await TemporaryV11Database.CreateAsync(includeSample: false);
        await new SiteWindows.Core.SiteWindowsCoreFactory().CreateMigrator(database.Path).MigrateAsync();
        return database;
    }
}
