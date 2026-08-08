using System.Collections.ObjectModel;
using SiteWindows.Core.Contracts;

namespace SiteWindows.App.ViewModels;

public sealed class TimelineEntryViewModel
{
    public required string TimeText { get; init; }
    public required string ActionLabel { get; init; }
    public required string ByText { get; init; }
    public required string Content { get; init; }
}

/// <summary>卷宗时间线按天分节（01 定稿 F8 / U3），倒序。</summary>
public sealed class TimelineDaySectionViewModel
{
    public required string Header { get; init; }
    public required IReadOnlyList<TimelineEntryViewModel> Entries { get; init; }
}

/// <summary>
/// 右侧卷宗抽屉（U3）：原文 + 照片 + 按天分节时间线，只读。
/// 补全面板与闭环操作属 F3，不在本阶段。
/// </summary>
public sealed class DossierViewModel : ViewModelBase
{
    private ItemCardViewModel? _item;
    public ItemCardViewModel? Item
    {
        get => _item;
        private set
        {
            if (Set(ref _item, value))
            {
                Raise(nameof(HasItem));
                Raise(nameof(TitleText));
                Raise(nameof(HasLinkedNode));
                Raise(nameof(HasPhotos));
            }
        }
    }

    public bool HasItem => Item is not null;

    public string TitleText
    {
        get
        {
            var firstLine = Item?.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
            return firstLine.Length > 40 ? firstLine[..40] + "…" : firstLine;
        }
    }

    public bool HasLinkedNode => !string.IsNullOrWhiteSpace(Item?.LinkedNode);
    public bool HasPhotos => Item?.HasPhotos is true;

    public ObservableCollection<TimelineDaySectionViewModel> TimelineSections { get; } = [];

    private bool _timelineEmpty = true;
    public bool TimelineEmpty
    {
        get => _timelineEmpty;
        private set => Set(ref _timelineEmpty, value);
    }

    private string _errorText = "";
    public string ErrorText
    {
        get => _errorText;
        private set => Set(ref _errorText, value);
    }

    public async Task LoadAsync(IQueryService query, ItemCardViewModel card, CancellationToken cancellationToken = default)
    {
        Item = card;
        ErrorText = "";
        TimelineSections.Clear();
        TimelineEmpty = true;

        IReadOnlyList<Core.Models.TimelineEntry> entries;
        try
        {
            entries = await query.GetTimelineAsync(card.Id, cancellationToken);
        }
        catch (Exception ex)
        {
            ErrorText = $"时间线读取失败：{ex.Message}";
            return;
        }

        var sections = entries
            .Select(e => new { Entry = e, Day = Services.TimeText.DayOf(e.At) })
            .Where(x => x.Day is not null)
            .GroupBy(x => x.Day!.Value)
            .OrderByDescending(g => g.Key)
            .Select(g => new TimelineDaySectionViewModel
            {
                Header = Services.TimeText.SectionHeader(g.Key),
                Entries = g.OrderByDescending(x => x.Entry.Id)
                    .Select(x => new TimelineEntryViewModel
                    {
                        TimeText = Services.TimeText.HourMinute(x.Entry.At),
                        ActionLabel = ActionLabel(x.Entry.Action),
                        ByText = ByText(x.Entry.ByEnd),
                        Content = x.Entry.Content,
                    })
                    .ToList(),
            })
            .ToList();

        foreach (var s in sections) TimelineSections.Add(s);
        TimelineEmpty = sections.Count == 0;
    }

    /// <summary>时间线动作词表（02 数据字典）；未知值原样显示。</summary>
    private static string ActionLabel(string action) => action switch
    {
        "create" => "创建",
        "append_text" => "补充说明",
        "append_photo" => "追加照片",
        "status" => "状态变更",
        "due" => "时间调整",
        "promote" => "升格",
        "link" => "关联节点",
        "note" => "备注",
        "" => "记录",
        var a => a,
    };

    // 02 数据字典：by_end ∈ {sj, pc}
    private static string ByText(string byEnd) => byEnd switch
    {
        "" => "",
        "pc" or "win" => "电脑端",
        "sj" => "手机端",
        var s when s.Contains("phone") || s.Contains("mobile") || s.Contains("android") => "手机端",
        var s => s,
    };
}
