using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Windows.Input;
using SiteWindows.App.Services;
using SiteWindows.Core.Contracts;
using SiteWindows.Core.Models;

namespace SiteWindows.App.ViewModels;

/// <summary>月历日期格：日号 + 概况标记「记n·闭n·到期n」，今天高亮描边（U6）。</summary>
public sealed class CalendarCellViewModel : ViewModelBase
{
    public required DateOnly Day { get; init; }
    public required bool IsInMonth { get; init; }
    public bool IsToday => Day == DateOnly.FromDateTime(TimeText.SiteNow().DateTime);
    public string DayNumberText => Day.Day.ToString();

    private string _marksText = "";
    public string MarksText
    {
        get => _marksText;
        set => Set(ref _marksText, value);
    }

    private bool _isSelected;
    public bool IsSelected
    {
        get => _isSelected;
        set => Set(ref _isSelected, value);
    }

    public ICommand? SelectCommand { get; set; }

    public ObservableCollection<CalendarChipViewModel> Chips { get; } = [];

    private int _moreCount;
    public string MoreText => _moreCount > 0 ? $"+{_moreCount} 条" : "";
    public bool HasMore => _moreCount > 0;

    public void SetEventChips(IEnumerable<CalendarChipViewModel> chips, int moreCount)
    {
        Chips.Clear();
        foreach (var chip in chips) Chips.Add(chip);
        _moreCount = moreCount;
        Raise(nameof(MoreText));
        Raise(nameof(HasMore));
    }
}

/// <summary>月历格内事项短条：点开卷宗；点格子空白处只换选中日。</summary>
public sealed class CalendarChipViewModel
{
    public required ItemCardViewModel Card { get; init; }
    public required string Title { get; init; }
    /// <summary>rec=新增记，ok=闭环，due=到期，late=逾期到期。</summary>
    public required string Kind { get; init; }
    public ICommand? OpenCommand { get; set; }
}

/// <summary>当日面板里的条目（可点击进卷宗抽屉）。</summary>
public sealed class CalendarEntryViewModel
{
    public required ItemCardViewModel Card { get; init; }
    public required string Title { get; init; }
    public string SubText { get; init; } = "";
    public string ResultText { get; init; } = "";
    public bool HasResult => ResultText.Length > 0;
    public ICommand? OpenCommand { get; set; }
}

/// <summary>
/// 日历页（U6）：月历翻页 + 回今天 + 日期格概况标记 + 当日面板四段。
/// 第四段「当天日报原文」经 IDailyLogStore（B1）读取真实日报，无记录时显中性文案。
/// </summary>
public sealed class CalendarViewModel : ViewModelBase
{
    private readonly IQueryService _query;
    private readonly Action<ItemCardViewModel> _openDossier;
    private readonly Action<DateOnly>? _onDaySelected;
    private readonly Func<string?> _initialDayProvider;
    private readonly Dictionary<DateOnly, CalendarDay> _dayCache = [];
    private DateOnly _month;
    private DateOnly _selectedDay;
    private bool _initialized;

    public CalendarViewModel(
        IQueryService query,
        Action<ItemCardViewModel> openDossier,
        Action<DateOnly>? onDaySelected = null,
        Func<string?>? initialDayProvider = null)
    {
        _query = query;
        _openDossier = openDossier;
        _onDaySelected = onDaySelected;
        _initialDayProvider = initialDayProvider ?? (() => Services.AppEnvironment.InitialDay);
    }

    public ObservableCollection<CalendarCellViewModel> Cells { get; } = [];

    private string _monthTitle = "";
    public string MonthTitle
    {
        get => _monthTitle;
        private set => Set(ref _monthTitle, value);
    }

    private string _selectedDayTitle = "";
    public string SelectedDayTitle
    {
        get => _selectedDayTitle;
        private set => Set(ref _selectedDayTitle, value);
    }

    private string _selectedSummary = "";
    public string SelectedSummary
    {
        get => _selectedSummary;
        private set => Set(ref _selectedSummary, value);
    }

    private bool _hasSelection;
    public bool HasSelection
    {
        get => _hasSelection;
        private set => Set(ref _hasSelection, value);
    }

    private string _errorText = "";
    public string ErrorText
    {
        get => _errorText;
        private set => Set(ref _errorText, value);
    }

    public ObservableCollection<CalendarEntryViewModel> CreatedItems { get; } = [];
    public ObservableCollection<CalendarEntryViewModel> ClosedItems { get; } = [];
    public ObservableCollection<CalendarEntryViewModel> DueRemindItems { get; } = [];

    /// <summary>第四段日报渲染文本；无记录时为中性提示。</summary>
    private string _dailyLogText = "";
    public string DailyLogText
    {
        get => _dailyLogText;
        private set => Set(ref _dailyLogText, value);
    }

    private bool _hasDailyLog;
    public bool HasDailyLog
    {
        get => _hasDailyLog;
        private set => Set(ref _hasDailyLog, value);
    }

    public ICommand PrevMonthCommand => new RelayCommand(async _ => await ShiftMonthAsync(-1));
    public ICommand NextMonthCommand => new RelayCommand(async _ => await ShiftMonthAsync(1));
    public ICommand TodayCommand => new RelayCommand(async _ => await GoTodayAsync());

    private ICommand? _selectDayCommand;
    public ICommand SelectDayCommand => _selectDayCommand ??= new RelayCommand(async p =>
    {
        if (p is CalendarCellViewModel cell) await SelectDayAsync(cell.Day);
    });

    private ICommand? _openEntryCommand;
    public ICommand OpenEntryCommand => _openEntryCommand ??= new RelayCommand(p =>
    {
        if (p is CalendarEntryViewModel entry) _openDossier(entry.Card);
        else if (p is CalendarChipViewModel chip) _openDossier(chip.Card);
        else if (p is ItemCardViewModel card) _openDossier(card);
    });

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (_initialized) return;
        _initialized = true;

        // 验收辅助：--day yyyy-MM-dd 指定初始选中日期（默认今天）
        if (_initialDayProvider() is { } raw &&
            DateOnly.TryParse(raw, CultureInfo.InvariantCulture, out var day))
        {
            await LoadMonthAsync(new DateOnly(day.Year, day.Month, 1), cancellationToken);
            await SelectDayAsync(day, cancellationToken, notify: true);
            return;
        }

        await GoTodayAsync(cancellationToken, notify: false);
    }

    private async Task GoTodayAsync(CancellationToken cancellationToken = default, bool notify = true)
    {
        var today = DateOnly.FromDateTime(TimeText.SiteNow().DateTime);
        await LoadMonthAsync(new DateOnly(today.Year, today.Month, 1), cancellationToken);
        await SelectDayAsync(today, cancellationToken, notify);
    }

    private async Task ShiftMonthAsync(int delta)
    {
        var target = _month.AddMonths(delta);
        await LoadMonthAsync(new DateOnly(target.Year, target.Month, 1), CancellationToken.None);
        await SelectDayAsync(new DateOnly(target.Year, target.Month, 1), CancellationToken.None);
    }

    private async Task LoadMonthAsync(DateOnly month, CancellationToken cancellationToken)
    {
        ErrorText = "";
        _month = month;
        MonthTitle = $"{month.Year}年{month.Month}月";

        // 周一起头的 6×7 网格
        var first = month;
        var offset = ((int)first.DayOfWeek + 6) % 7;
        var gridStart = first.AddDays(-offset);

        Cells.Clear();
        for (var i = 0; i < 42; i++)
        {
            var day = gridStart.AddDays(i);
            Cells.Add(new CalendarCellViewModel
            {
                Day = day,
                IsInMonth = day.Month == month.Month,
                SelectCommand = SelectDayCommand,
            });
        }

        try
        {
            var today = DateOnly.FromDateTime(TimeText.SiteNow().DateTime);
            for (var d = 0; d < DateTime.DaysInMonth(month.Year, month.Month); d++)
            {
                var day = month.AddDays(d);
                var data = await GetDayAsync(day, cancellationToken);
                var cell = Cells[offset + d];
                var parts = new List<string>(3);
                if (data.Created.Count > 0) parts.Add($"记{data.Created.Count}");
                if (data.Closed.Count > 0) parts.Add($"闭{data.Closed.Count}");
                if (data.Due.Count > 0) parts.Add($"到期{data.Due.Count}");
                cell.MarksText = string.Join("·", parts);

                var chips = new List<CalendarChipViewModel>();
                foreach (var item in data.Created.Items)
                    chips.Add(MakeChip(item, "rec"));
                foreach (var item in data.Closed.Items)
                    chips.Add(MakeChip(item, "ok"));
                foreach (var item in data.Due.Items)
                {
                    var dueDay = TimeText.DayOf(item.DueAt);
                    chips.Add(MakeChip(item, dueDay is { } dd && dd < today ? "late" : "due"));
                }
                cell.SetEventChips(chips.Take(3), Math.Max(0, chips.Count - 3));
            }
        }
        catch (Exception ex)
        {
            ErrorText = $"日历数据读取失败：{ex.Message}";
        }
    }

    private async Task<CalendarDay> GetDayAsync(DateOnly day, CancellationToken cancellationToken)
    {
        if (_dayCache.TryGetValue(day, out var cached)) return cached;
        var data = await _query.GetCalendarDayAsync(day, cancellationToken);
        _dayCache[day] = data;
        return data;
    }

    private async Task SelectDayAsync(DateOnly day, CancellationToken cancellationToken = default, bool notify = true)
    {
        _selectedDay = day;
        foreach (var cell in Cells) cell.IsSelected = cell.Day == day;
        SelectedDayTitle = Services.TimeText.DayTitle(day) +
                           (day == DateOnly.FromDateTime(TimeText.SiteNow().DateTime) ? " · 今天" : "");
        HasSelection = true;
        try
        {
            var data = await GetDayAsync(day, cancellationToken);
            SelectedSummary = $"已选 {Services.TimeText.DayTitle(day)} · 记 {data.Created.Count} · 闭 {data.Closed.Count} · 到 {data.Due.Count}";
        }
        catch (Exception)
        {
            SelectedSummary = $"已选 {Services.TimeText.DayTitle(day)}";
        }
        if (notify) _onDaySelected?.Invoke(day);
    }

    private CalendarChipViewModel MakeChip(SiteItem item, string kind)
    {
        var first = item.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? item.Text;
        return new CalendarChipViewModel
        {
            Card = new ItemCardViewModel(item),
            Title = first,
            Kind = kind,
            OpenCommand = OpenEntryCommand,
        };
    }

    /// <summary>日报渲染：front 的平铺键值逐行（跳过 date）+ 各节「## 节名」与 raw 正文。</summary>
    public static string RenderDailyLog(DailyLog log)
    {
        try
        {
            var sb = new StringBuilder();
            if (!string.IsNullOrWhiteSpace(log.Front))
            {
                using var front = JsonDocument.Parse(log.Front);
                if (front.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in front.RootElement.EnumerateObject())
                    {
                        if (prop.Name == "date") continue;
                        var value = prop.Value.ValueKind is JsonValueKind.String
                            ? prop.Value.GetString()
                            : prop.Value.GetRawText();
                        if (!string.IsNullOrWhiteSpace(value)) sb.AppendLine($"{prop.Name}：{value}");
                    }
                }
            }
            if (!string.IsNullOrWhiteSpace(log.Sections))
            {
                using var sections = JsonDocument.Parse(log.Sections);
                if (sections.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (var section in sections.RootElement.EnumerateObject())
                    {
                        if (sb.Length > 0) sb.AppendLine();
                        sb.AppendLine($"## {section.Name}");
                        if (section.Value.ValueKind == JsonValueKind.Object &&
                            section.Value.TryGetProperty("raw", out var raw) &&
                            raw.ValueKind == JsonValueKind.String)
                            sb.AppendLine(raw.GetString());
                    }
                }
            }
            return sb.Length > 0 ? sb.ToString().TrimEnd() : "（日报内容为空）";
        }
        catch (Exception)
        {
            // 结构与预期不符时不硬解析到崩：降级原样显示
            return string.Join("\n\n", new[] { log.Front, log.Sections }
                .Where(s => !string.IsNullOrWhiteSpace(s)));
        }
    }

    private static string DueText(ItemCardViewModel c)
    {
        var time = Services.TimeText.HourMinute(c.Model.DueAt);
        return time is "" or "00:00" ? "到期" : $"到期 {time}";
    }

    private static string RemindTextOf(ItemCardViewModel c)
    {
        var time = Services.TimeText.HourMinute(c.Model.RemindAt);
        return time is "" or "00:00" ? "提醒" : $"提醒 {time}";
    }

    private void Refill(
        ObservableCollection<CalendarEntryViewModel> target,
        IReadOnlyList<SiteItem> items,
        Func<ItemCardViewModel, string> subText,
        bool includeResult = false)
    {
        target.Clear();
        foreach (var item in items)
        {
            var card = new ItemCardViewModel(item);
            target.Add(MakeEntry(card, subText, includeResult));
        }
    }

    private CalendarEntryViewModel MakeEntry(
        ItemCardViewModel card, Func<ItemCardViewModel, string> subText, bool includeResult = false)
    {
        var firstLine = card.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
        return new CalendarEntryViewModel
        {
            Card = card,
            Title = firstLine,
            SubText = subText(card),
            ResultText = includeResult ? card.ResultText : "",
            OpenCommand = OpenEntryCommand,
        };
    }

    public bool HasCreated => CreatedItems.Count > 0;
    public bool HasClosed => ClosedItems.Count > 0;
    public bool HasDueRemind => DueRemindItems.Count > 0;
    public string CreatedCountText => $"{CreatedItems.Count} 条";
    public string ClosedCountText => $"{ClosedItems.Count} 条";
    public string DueRemindCountText => $"{DueRemindItems.Count} 条";

    /// <summary>F3 写后刷新：清日缓存，重载当前月与当前选中日。</summary>
    public async Task ReloadAsync()
    {
        if (!_initialized) return;
        _dayCache.Clear();
        await LoadMonthAsync(_month, CancellationToken.None);
        await SelectDayAsync(_selectedDay == default
            ? DateOnly.FromDateTime(TimeText.SiteNow().DateTime)
            : _selectedDay, CancellationToken.None);
    }
}
