using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Input;
using SiteWindows.Core.Contracts;
using SiteWindows.Core.Models;

namespace SiteWindows.App.ViewModels;

/// <summary>月历日期格：日号 + 概况标记「记n·闭n·到期n」，今天高亮描边（U6）。</summary>
public sealed class CalendarCellViewModel : ViewModelBase
{
    public required DateOnly Day { get; init; }
    public required bool IsInMonth { get; init; }
    public bool IsToday => Day == DateOnly.FromDateTime(DateTime.Today);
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
/// 第四段「当天日报原文」Core 契约暂无读取能力，暂为占位（已向 Core 提需求）。
/// </summary>
public sealed class CalendarViewModel : ViewModelBase
{
    private readonly IQueryService _query;
    private readonly Action<ItemCardViewModel> _openDossier;
    private readonly Dictionary<DateOnly, CalendarDay> _dayCache = [];
    private DateOnly _month;
    private bool _initialized;

    public CalendarViewModel(IQueryService query, Action<ItemCardViewModel> openDossier)
    {
        _query = query;
        _openDossier = openDossier;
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

    /// <summary>Core 契约未含日报读取 → 占位文案（待 Core 提供能力后接入真实日报）。</summary>
    public string DailyLogPlaceholder =>
        "Core 只读契约暂未提供日报（daily_logs）读取能力，本段待能力补齐后接入 —— 已向 Core 提需求。";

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
    });

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (_initialized) return;
        _initialized = true;

        // 验收辅助：--day yyyy-MM-dd 指定初始选中日期（默认今天）
        if (Services.AppEnvironment.InitialDay is { } raw &&
            DateOnly.TryParse(raw, CultureInfo.InvariantCulture, out var day))
        {
            await LoadMonthAsync(new DateOnly(day.Year, day.Month, 1), cancellationToken);
            await SelectDayAsync(day, cancellationToken);
            return;
        }

        await GoTodayAsync(cancellationToken);
    }

    private async Task GoTodayAsync(CancellationToken cancellationToken = default)
    {
        var today = DateOnly.FromDateTime(DateTime.Today);
        await LoadMonthAsync(new DateOnly(today.Year, today.Month, 1), cancellationToken);
        await SelectDayAsync(today, cancellationToken);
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
            // 逐日取四组聚合（Core 契约最小粒度为单日），计算概况标记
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

    private async Task SelectDayAsync(DateOnly day, CancellationToken cancellationToken = default)
    {
        foreach (var cell in Cells) cell.IsSelected = cell.Day == day;
        SelectedDayTitle = Services.TimeText.DayTitle(day) +
                           (day == DateOnly.FromDateTime(DateTime.Today) ? " · 今天" : "");
        HasSelection = true;

        CalendarDay data;
        try
        {
            data = await GetDayAsync(day, cancellationToken);
        }
        catch (Exception ex)
        {
            ErrorText = $"当日数据读取失败：{ex.Message}";
            return;
        }

        Refill(CreatedItems, data.Created.Items, c => $"{c.TypeLabel} · {Services.TimeText.HourMinute(c.Model.CreatedAt)}");
        Refill(ClosedItems, data.Closed.Items, c => $"闭环 {Services.TimeText.HourMinute(c.Model.ClosedAt)}", includeResult: true);

        DueRemindItems.Clear();
        foreach (var entry in data.Due.Items.Select(item =>
                     MakeEntry(new ItemCardViewModel(item), c => DueText(c))))
            DueRemindItems.Add(entry);
        foreach (var entry in data.Remind.Items.Select(item =>
                     MakeEntry(new ItemCardViewModel(item), c => RemindTextOf(c))))
            DueRemindItems.Add(entry);

        Raise(nameof(HasCreated)); Raise(nameof(HasClosed)); Raise(nameof(HasDueRemind));
        Raise(nameof(CreatedCountText)); Raise(nameof(ClosedCountText)); Raise(nameof(DueRemindCountText));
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
}
