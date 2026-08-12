using System.Reflection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SiteWindows.Core.Internal;
using SiteWindows.Core.Models;

namespace SiteWindows.Core.Tests;

/// <summary>
/// B1/R3-H2：「下周X」必须解析为站点 +08、周一开头的下一完整周里的 X；
/// 「本周X/周X」保持既有 NextWeekday 行为不回归。固定 +08 时钟，禁用 DateTime.Now。
/// </summary>
[TestClass]
public sealed class AiRuleFallbackTests
{
    private static DateTimeOffset At8(int year, int month, int day, int hour = 10, int minute = 0) =>
        new(year, month, day, hour, minute, 0, TimeSpan.FromHours(8));

    private static AiRuleFallback Fallback(DateTimeOffset now)
    {
        var constructor = typeof(AiRuleFallback).GetConstructor(
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            binder: null,
            new[] { typeof(IReadOnlyList<AiSiteDictionaryEntry>), typeof(Func<DateTimeOffset>) },
            modifiers: null);
        if (constructor is null)
            Assert.Fail("AiRuleFallback 缺少 (IReadOnlyList<AiSiteDictionaryEntry>, Func<DateTimeOffset>) 构造函数，冻结 API 未落地。");
        var instance = constructor.Invoke(new object[]
        {
            Array.Empty<AiSiteDictionaryEntry>(),
            (Func<DateTimeOffset>)(() => now),
        });
        return (AiRuleFallback)instance;
    }

    private static AiSniffSuggestion Sniff(AiRuleFallback fallback, string text) => fallback.Sniff(text);

    [TestMethod]
    public void Sniff_NextWeekWednesday_MidWeek_LandsOnTheDayOfNextFullWeek()
    {
        // 2026-08-11 是周二（+08），下一完整周 2026-08-17（周一）起。
        var suggestion = Sniff(Fallback(At8(2026, 8, 11)), "下周三复查");

        Assert.AreEqual("2026-08-19T18:00:00+08:00", suggestion.DueAt);
        Assert.AreEqual("", suggestion.RecurrenceRule);
        Assert.IsFalse(suggestion.SuspectedRecurrence);
    }

    [TestMethod]
    public void Sniff_NextWeekMonday_FromSunday_CrossesMonthBoundary()
    {
        // 2026-08-30 是周日（+08），下一完整周从 2026-08-31（周一，跨月）开始。
        var suggestion = Sniff(Fallback(At8(2026, 8, 30)), "下周周一会商");

        Assert.AreEqual("2026-08-31T18:00:00+08:00", suggestion.DueAt);
    }

    [TestMethod]
    public void Sniff_NextWeekMonday_FromDecember_CrossesYearBoundary()
    {
        // 2026-12-30 是周三（+08），下一完整周从 2027-01-04（周一，跨年）开始。
        var suggestion = Sniff(Fallback(At8(2026, 12, 30)), "下周一交周报");

        Assert.AreEqual("2027-01-04T18:00:00+08:00", suggestion.DueAt);
    }

    [TestMethod]
    public void Sniff_ThisWeekWednesday_MidWeek_KeepsExistingBehavior()
    {
        var suggestion = Sniff(Fallback(At8(2026, 8, 11)), "本周三验收");

        Assert.AreEqual("2026-08-12T18:00:00+08:00", suggestion.DueAt);
    }

    [TestMethod]
    public void Sniff_BareWeekdayWednesday_MidWeek_KeepsExistingBehavior()
    {
        var suggestion = Sniff(Fallback(At8(2026, 8, 11)), "周三验收");

        Assert.AreEqual("2026-08-12T18:00:00+08:00", suggestion.DueAt);
    }

    [TestMethod]
    public void Sniff_NextWeekWednesday_PastSixPm_StillLandsInNextFullWeek()
    {
        // 时钟在 2026-08-11（周二）20:00 +08：下一周仍是 2026-08-17 起，不受当天时刻影响。
        var suggestion = Sniff(Fallback(At8(2026, 8, 11, 20)), "下周三复查");

        Assert.AreEqual("2026-08-19T18:00:00+08:00", suggestion.DueAt);
    }

    [TestMethod]
    public void Prefill_NextWeekFriday_AppliesSameFullWeekSemantics()
    {
        // 2026-08-11 是周二（+08）；下一完整周 2026-08-17 起，下周五 = 2026-08-21。
        var suggestion = Fallback(At8(2026, 8, 11)).Prefill("下周五前完成整改");

        Assert.AreEqual("2026-08-21T18:00:00+08:00", suggestion.DueAt);
    }

    [TestMethod]
    public void Sniff_NextWeekSunday_FromTuesday_LandsOnLastDayOfNextFullWeek()
    {
        // 下一完整周 2026-08-17（周一）到 2026-08-23（周日）。
        var suggestion = Sniff(Fallback(At8(2026, 8, 11)), "下周日复查");

        Assert.AreEqual("2026-08-23T18:00:00+08:00", suggestion.DueAt);
    }

    [TestMethod]
    public void Sniff_NextWeekSameWeekday_TodayIsThatWeekday_IsPlusSevenDays()
    {
        // L-14：今天就是周三，「下周三」必须是 +7 天的下一完整周周三，绝不落到当天。
        var suggestion = Sniff(Fallback(At8(2026, 8, 12)), "下周三复盘");

        Assert.AreEqual("2026-08-19T18:00:00+08:00", suggestion.DueAt);
    }

    [TestMethod]
    public void Sniff_ThisWeekSameWeekday_TodayIsThatWeekday_AbsorbsTodayAsKnownBehaviour()
    {
        // L-14 已知行为备案：「周X/本周X」在当天即 X 且未过 18:00 时，吸收为当天 18:00
        // （不是下一周）。这是 NextWeekday 的既有语义，写进测试以防被当回归误修。
        var suggestion = Sniff(Fallback(At8(2026, 8, 12, 10)), "周三复盘");

        Assert.AreEqual("2026-08-12T18:00:00+08:00", suggestion.DueAt);
    }
}