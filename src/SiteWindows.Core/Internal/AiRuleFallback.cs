using System.Globalization;
using System.Text.RegularExpressions;
using SiteWindows.Core.Models;

namespace SiteWindows.Core.Internal;

internal sealed class AiRuleFallback
{
    private static readonly TimeSpan ChinaOffset = SiteClock.ChinaOffset;
    private static readonly string[] ObligationWords =
    {
        "组织", "通知", "上报", "申报", "催", "提交", "汇报",
    };

    private static readonly IReadOnlyDictionary<char, DayOfWeek> ChineseWeekdays =
        new Dictionary<char, DayOfWeek>
        {
            ['一'] = DayOfWeek.Monday,
            ['二'] = DayOfWeek.Tuesday,
            ['三'] = DayOfWeek.Wednesday,
            ['四'] = DayOfWeek.Thursday,
            ['五'] = DayOfWeek.Friday,
            ['六'] = DayOfWeek.Saturday,
            ['日'] = DayOfWeek.Sunday,
            ['天'] = DayOfWeek.Sunday,
        };

    private static readonly IReadOnlyDictionary<char, string> WeekdayCodes =
        new Dictionary<char, string>
        {
            ['一'] = "MON",
            ['二'] = "TUE",
            ['三'] = "WED",
            ['四'] = "THU",
            ['五'] = "FRI",
            ['六'] = "SAT",
            ['日'] = "SUN",
            ['天'] = "SUN",
        };

    private readonly IReadOnlyList<AiSiteDictionaryEntry> _siteDictionary;
    private readonly Func<DateTimeOffset> _clock;

    public AiRuleFallback(IReadOnlyList<AiSiteDictionaryEntry> siteDictionary)
        : this(siteDictionary, () => DateTimeOffset.UtcNow.ToOffset(ChinaOffset))
    {
    }

    /// <summary>B1/R3-H2：可注入固定时钟（+08 站点墙钟），默认钟保持既有产品行为。</summary>
    public AiRuleFallback(
        IReadOnlyList<AiSiteDictionaryEntry> siteDictionary,
        Func<DateTimeOffset> clock)
    {
        ArgumentNullException.ThrowIfNull(clock);
        _siteDictionary = siteDictionary
            .Where(entry => !string.IsNullOrWhiteSpace(entry.SiteArea))
            .OrderByDescending(entry => entry.SiteArea.Length)
            .ToArray();
        _clock = clock;
    }

    public AiPrefillSuggestion Prefill(string text)
    {
        var timing = AnalyzeTiming(text);
        var area = _siteDictionary.FirstOrDefault(entry =>
            text.Contains(entry.SiteArea, StringComparison.Ordinal));
        var obligation = FindObligation(text);
        return new AiPrefillSuggestion(
            InferCategory(text),
            area?.SiteArea ?? "",
            area?.LinkedNode ?? "",
            obligation is null ? "" : text.Trim(),
            timing.DueAt,
            timing.RemindAt,
            "rule");
    }

    public AiSniffSuggestion Sniff(string text)
    {
        var timing = AnalyzeTiming(text);
        return new AiSniffSuggestion(
            timing.DueAt,
            timing.RemindAt,
            timing.LeadDays,
            timing.RecurrenceRule,
            !string.IsNullOrWhiteSpace(timing.RecurrenceRule),
            "rule");
    }

    public AiReviewSuggestion Review() => new("未配置 AI，仅数字统计", "rule");

    public IReadOnlyList<ObligationSuggestion> ScanObligations(IReadOnlyList<DailyTextInput> texts)
    {
        var suggestions = new List<ObligationSuggestion>();
        foreach (var input in texts)
        {
            var keyword = FindObligation(input.Text);
            if (keyword is null)
            {
                continue;
            }

            suggestions.Add(new ObligationSuggestion(
                input.Id,
                input.Text,
                keyword,
                "疑似待办",
                "rule"));
        }

        return suggestions;
    }

    private TimingSuggestion AnalyzeTiming(string text)
    {
        var now = _clock();
        DateTimeOffset? dueAt = null;
        string recurrenceRule = "";

        var weekly = Regex.Match(text, @"每周([一二三四五六日天])");
        if (weekly.Success)
        {
            var day = weekly.Groups[1].Value[0];
            recurrenceRule = $"weekly:{WeekdayCodes[day]}";
            dueAt = NextWeekday(now, ChineseWeekdays[day]);
        }

        var lastMonthly = Regex.Match(text, @"每月最后(?:一个)?周([一二三四五六日天])");
        if (lastMonthly.Success)
        {
            var day = lastMonthly.Groups[1].Value[0];
            recurrenceRule = $"monthly:last-{WeekdayCodes[day]}";
            dueAt = NextLastWeekday(now, ChineseWeekdays[day]);
        }

        var monthly = Regex.Match(text, @"每月(\d{1,2})[日号]");
        if (monthly.Success
            && int.TryParse(monthly.Groups[1].Value, out var monthlyDay)
            && monthlyDay is >= 1 and <= 31)
        {
            recurrenceRule = $"monthly:{monthlyDay}";
            dueAt = NextMonthlyDay(now, monthlyDay);
        }

        if (dueAt is null)
        {
            var weekday = Regex.Match(text, @"(?:本|下)?周([一二三四五六日天])前?");
            if (weekday.Success)
            {
                var day = ChineseWeekdays[weekday.Groups[1].Value[0]];
                // H2：「下周X」是站点 +08、周一开头的下一完整周里的 X；
                // 「本周X/周X」保持既有 NextWeekday 行为。
                dueAt = weekday.Value.StartsWith("下", StringComparison.Ordinal)
                    ? NextFullWeekday(now, day)
                    : NextWeekday(now, day);
            }
            else if (text.Contains("后天", StringComparison.Ordinal))
            {
                dueAt = AtSixPm(now.AddDays(2));
            }
            else if (text.Contains("明天", StringComparison.Ordinal))
            {
                dueAt = AtSixPm(now.AddDays(1));
            }
        }

        var leadDays = ParseLeadDays(text);
        var remindAt = dueAt is not null && leadDays is > 0
            ? dueAt.Value.AddDays(-leadDays.Value)
            : (DateTimeOffset?)null;
        return new TimingSuggestion(
            dueAt is null ? "" : FormatTimestamp(dueAt.Value),
            remindAt is null ? "" : FormatTimestamp(remindAt.Value),
            leadDays,
            recurrenceRule);
    }

    private static int? ParseLeadDays(string text)
    {
        var match = Regex.Match(text, @"提前\s*([0-9一二两三四五六七八九十]+)\s*天");
        if (!match.Success)
        {
            return null;
        }

        var value = match.Groups[1].Value;
        if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var numeric))
        {
            return numeric;
        }

        return ParseChineseNumeral(value);
    }

    /// <summary>Nit 8：中文数词解析扩展到 99（十 X / X 十 / X 十 Y / 两位数组合），
    /// 「提前十一天」等不再失败。超过 99 返回 null。</summary>
    private static int? ParseChineseNumeral(string value)
    {
        var digitValues = new Dictionary<char, int>
        {
            ['一'] = 1, ['二'] = 2, ['两'] = 2, ['三'] = 3, ['四'] = 4,
            ['五'] = 5, ['六'] = 6, ['七'] = 7, ['八'] = 8, ['九'] = 9,
        };
        if (value == "十")
        {
            return 10;
        }

        var tens = 0;
        var ones = 0;
        var tenIndex = value.IndexOf('十');
        if (tenIndex >= 0)
        {
            var tensPart = tenIndex == 0 ? "" : value[..tenIndex];
            if (tensPart.Length == 0)
            {
                tens = 1;
            }
            else if (tensPart.Length == 1 && digitValues.TryGetValue(tensPart[0], out var tensValue))
            {
                tens = tensValue;
            }
            else
            {
                return null;
            }

            var onesPart = value[(tenIndex + 1)..];
            if (onesPart.Length > 0)
            {
                if (onesPart.Length != 1 || !digitValues.TryGetValue(onesPart[0], out var onesValue))
                {
                    return null;
                }

                ones = onesValue;
            }
        }
        else if (value.Length == 1 && digitValues.TryGetValue(value[0], out var single))
        {
            return single;
        }
        else
        {
            return null;
        }

        return tens * 10 + ones;
    }

    private static string? FindObligation(string text) => ObligationWords
        .Select(word => (Word: word, Index: text.IndexOf(word, StringComparison.Ordinal)))
        .Where(match => match.Index >= 0)
        .OrderBy(match => match.Index)
        .Select(match => match.Word)
        .FirstOrDefault();

    private static string InferCategory(string text)
    {
        if (text.Contains("安全", StringComparison.Ordinal))
        {
            return "安全";
        }

        if (text.Contains("质量", StringComparison.Ordinal))
        {
            return "质量";
        }

        if (text.Contains("进度", StringComparison.Ordinal))
        {
            return "进度";
        }

        if (text.Contains("协调", StringComparison.Ordinal))
        {
            return "协调";
        }

        return "";
    }

    private static DateTimeOffset NextWeekday(DateTimeOffset now, DayOfWeek weekday)
    {
        var difference = ((int)weekday - (int)now.DayOfWeek + 7) % 7;
        var candidate = AtSixPm(now.AddDays(difference));
        return candidate >= now ? candidate : candidate.AddDays(7);
    }

    /// <summary>H2：站点 +08、周一开头的下一完整周里的 X（跨月/跨年天然成立）。</summary>
    private static DateTimeOffset NextFullWeekday(DateTimeOffset now, DayOfWeek weekday)
    {
        var currentMonday = now.AddDays(-(((int)now.DayOfWeek - (int)DayOfWeek.Monday + 7) % 7));
        var nextMonday = currentMonday.AddDays(7);
        var dayInWeek = ((int)weekday - (int)DayOfWeek.Monday + 7) % 7;
        return AtSixPm(nextMonday.AddDays(dayInWeek));
    }

    private static DateTimeOffset NextMonthlyDay(DateTimeOffset now, int day)
    {
        var cursor = new DateTime(now.Year, now.Month, 1);
        for (var guard = 0; guard < 120; guard++, cursor = cursor.AddMonths(1))
        {
            if (day > DateTime.DaysInMonth(cursor.Year, cursor.Month))
            {
                continue;
            }

            var candidate = new DateTimeOffset(cursor.Year, cursor.Month, day, 18, 0, 0, ChinaOffset);
            if (candidate >= now)
            {
                return candidate;
            }
        }

        throw new InvalidOperationException("无法解析月度时间表达式。");
    }

    private static DateTimeOffset NextLastWeekday(DateTimeOffset now, DayOfWeek weekday)
    {
        var cursor = new DateTime(now.Year, now.Month, 1);
        for (var guard = 0; guard < 120; guard++, cursor = cursor.AddMonths(1))
        {
            var last = new DateTime(cursor.Year, cursor.Month, DateTime.DaysInMonth(cursor.Year, cursor.Month));
            var difference = ((int)last.DayOfWeek - (int)weekday + 7) % 7;
            var candidate = new DateTimeOffset(
                cursor.Year,
                cursor.Month,
                last.Day - difference,
                18,
                0,
                0,
                ChinaOffset);
            if (candidate >= now)
            {
                return candidate;
            }
        }

        throw new InvalidOperationException("无法解析月末时间表达式。");
    }

    private static DateTimeOffset AtSixPm(DateTimeOffset value) => new(
        value.Year,
        value.Month,
        value.Day,
        18,
        0,
        0,
        ChinaOffset);

    private static string FormatTimestamp(DateTimeOffset value) => value
        .ToOffset(ChinaOffset)
        .ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture);

    private sealed record TimingSuggestion(
        string DueAt,
        string RemindAt,
        int? LeadDays,
        string RecurrenceRule);
}
