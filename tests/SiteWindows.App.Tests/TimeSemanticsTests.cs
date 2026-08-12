using Microsoft.VisualStudio.TestTools.UnitTesting;
using SiteWindows.App.Services;

namespace SiteWindows.App.Tests;

/// <summary>
/// B1/R3：计划日期（按站点 +08 自然日展示）与提醒时刻（带 +08 的时间点展示）在模型层明确区分；
/// 同一带偏移时间戳不得受运行机器时区（如 UTC-07）影响。
/// </summary>
[TestClass]
public sealed class TimeSemanticsTests
{
    private const string Utc7HostShiftedTimestamp = "2026-08-09T01:30:00+08:00";

    [TestMethod]
    public void PlannedDateText_TakesTheNaturalDayAtSitePlus08()
    {
        // +08 自然日是 2026-08-09；若错误按 UTC-07 机器本地换算会落到 2026-08-08。
        Assert.AreEqual("2026-08-09", PlannedDateText(Utc7HostShiftedTimestamp));
    }

    [TestMethod]
    public void ReminderTimeText_KeepsThePlus08TimePoint()
    {
        // 提醒保留 +08 时间点 01:30，不做任何机器本地换算。
        Assert.AreEqual("01:30", ReminderTimeText(Utc7HostShiftedTimestamp));
    }

    [TestMethod]
    public void PlannedDateText_AndReminderTimeText_AreIndependentOfHostTimeZone()
    {
        var offsetlessLegacy = "2026-08-08 09:00";
        var explicitStamp = "2026-08-08T23:30:00+08:00";

        Assert.AreEqual("2026-08-08", PlannedDateText(offsetlessLegacy), "旧格式按站点 +08 解释。");
        Assert.AreEqual("09:00", ReminderTimeText(offsetlessLegacy));
        Assert.AreEqual("2026-08-08", PlannedDateText(explicitStamp), "+08 晚间时刻仍属 +08 自然日。");
        Assert.AreEqual("23:30", ReminderTimeText(explicitStamp));
    }

    [TestMethod]
    public void PlannedDateText_EmptyOrInvalidInput_ReturnsEmpty()
    {
        Assert.AreEqual("", PlannedDateText(null));
        Assert.AreEqual("", PlannedDateText(""));
        Assert.AreEqual("", PlannedDateText("完全无效"));
    }

    [TestMethod]
    public void ReminderTimeText_EmptyOrInvalidInput_ReturnsEmpty()
    {
        Assert.AreEqual("", ReminderTimeText(null));
        Assert.AreEqual("", ReminderTimeText(""));
        Assert.AreEqual("", ReminderTimeText("完全无效"));
    }

    [TestMethod]
    public void PlannedDateText_KeepsCalendarDayEvenAcrossSiteMidnight()
    {
        // +08 的 2026-08-10T00:05 仍是 2026-08-10 自然日；UTC-07 主机本地已是 08-09 上午。
        Assert.AreEqual("2026-08-10", PlannedDateText("2026-08-10T00:05:00+08:00"));
        Assert.AreEqual("00:05", ReminderTimeText("2026-08-10T00:05:00+08:00"));
    }

    [TestMethod]
    public void SiteToday_IsDerivedFromPlus08NeverFromHostZone()
    {
        // R4：与上面 UTC-07 反转用例同技法 —— 站点今天必须与 UTC→+08 推导逐日相等；
        // 若任何页面 VM 混入 DateTime.Today（机器时区），在非 +08 主机上此断言立刻漂移。
        var siteToday = DateOnly.FromDateTime(TimeText.SiteNow().DateTime);
        var utcDerived = DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(TimeText.SiteOffset).DateTime);
        Assert.AreEqual(utcDerived, siteToday, "站点今天必须由 +08 现场时间推导，本机时区不得参与。");
    }

    private static string PlannedDateText(string? raw) => InvokeTimeText("PlannedDateText", raw);

    private static string ReminderTimeText(string? raw) => InvokeTimeText("ReminderTimeText", raw);

    private static string InvokeTimeText(string methodName, string? raw)
    {
        var method = typeof(TimeText).GetMethod(methodName, new[] { typeof(string) });
        if (method is null || !method.IsPublic || !method.IsStatic || method.ReturnType != typeof(string))
            Assert.Fail($"TimeText.{methodName}(string) 缺失或签名不符，冻结 API 未落地。");
        return (string)method.Invoke(null, new object?[] { raw })!;
    }
}
