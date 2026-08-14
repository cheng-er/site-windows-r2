using System.Text.Json;
using System.IO;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SiteWindows.App.Services;
using SiteWindows.Core.Models;

namespace SiteWindows.App.ViewModels;

/// <summary>照片缩略：DecodePixelWidth 限宽 240；文件缺失时给占位（不加载图）。</summary>
public sealed class PhotoViewModel
{
    public PhotoViewModel(string storedPath)
    {
        StoredPath = storedPath;
        try
        {
            FullPath = Services.AppEnvironment.ResolvePhotoPath(storedPath);
            Exists = File.Exists(FullPath);
            if (Exists)
            {
                try
                {
                    var bmp = new BitmapImage();
                    bmp.BeginInit();
                    bmp.CacheOption = BitmapCacheOption.OnLoad;
                    bmp.DecodePixelWidth = 240;
                    bmp.UriSource = new Uri(FullPath, UriKind.Absolute);
                    bmp.EndInit();
                    bmp.Freeze();
                    Image = bmp;
                }
                catch
                {
                    Exists = false; // 损坏文件按缺失处理
                }
            }
        }
        catch (ArgumentException)
        {
            FullPath = "";
            Exists = false;
        }
        catch (InvalidOperationException)
        {
            FullPath = "";
            Exists = false;
        }
    }

    public string StoredPath { get; }
    public string FullPath { get; }
    public bool Exists { get; }
    public ImageSource? Image { get; }
}

/// <summary>
/// 时间流 / 日历 / 卷宗共用的事项卡片视图模型。
/// 状态口径（02 数据字典）：全库仅 未处理/跟进中/已闭环 三值；
/// 闭环判定 = status=="已闭环" 或 closed_at 非空；跟进中给活跃色、未处理中性色、已闭环绿色。
/// 待补全 = 未闭环且（现场问题缺 category|site_area|下一步，工作任务缺 due_at|下一步）；
/// CR-009 后「下一步」由 next_action 或 next_steps 任一承载。
/// </summary>
public sealed class ItemCardViewModel : ViewModelBase
{
    private static Brush GoodDot => ThemeService.ResolveBrush("GoodBrush", Brushes.Green);
    private static Brush AccentDot => ThemeService.ResolveBrush("AccentBrush", Brushes.Blue);
    private static Brush NeutralDot => ThemeService.ResolveBrush("NeutralBrush", Brushes.Gray);
    private static Brush WarnDot => ThemeService.ResolveBrush("WarnBrush", Brushes.Orange);
    private static Brush CritDot => ThemeService.ResolveBrush("CritBrush", Brushes.Red);

    public ItemCardViewModel(SiteItem item)
    {
        Model = item;
        Id = item.Id;
        Text = item.Text;
        CanonicalType = ItemTypeSemantics.EffectiveCanonicalType(item);
        CanonicalStatus = ItemTypeSemantics.EffectiveCanonicalStatus(item);
        TypeLabel = ItemTypeSemantics.TypeLabel(CanonicalType);
        IsDailyReminder = ItemTypeSemantics.IsDailyReminder(item);
        IsSiteFact = ItemTypeSemantics.IsSiteFact(item);
        IsSiteIssue = ItemTypeSemantics.IsSiteIssue(item);
        IsWorkTask = ItemTypeSemantics.IsWorkTask(item);
        IsWorkNote = ItemTypeSemantics.IsWorkNote(item);
        CanSchedule = ItemTypeSemantics.CanSchedule(item);
        CanClose = ItemTypeSemantics.CanClose(item);
        CanPromote = ItemTypeSemantics.CanPromote(item);
        IsTodo = ItemTypeSemantics.IsTodo(item);
        IsClosed = ItemTypeSemantics.IsClosed(item);
        TypeBrush = CanonicalType switch
        {
            ItemTypeSemantics.DailyReminder => WarnDot,
            ItemTypeSemantics.SiteFact => GoodDot,
            ItemTypeSemantics.SiteIssue => CritDot,
            ItemTypeSemantics.WorkTask => AccentDot,
            ItemTypeSemantics.WorkNote => NeutralDot,
            _ => NeutralDot,
        };

        NextSteps = NextStepList.Parse(item.NextSteps);
        HasNextSteps = NextSteps.Count > 0;
        (CompletedNextStepCount, NextStepCount) = NextStepList.Progress(item.NextSteps);
        NextStepProgressText = HasNextSteps ? $"{CompletedNextStepCount}/{NextStepCount}" : "";
        HasNextAction = NextStepList.HasAnyNext(item.NextAction, item.NextSteps);
        // CR-009：有分条时以清单为准；旧 next_action 保留作单条兼容模式。
        // 已闭环卷宗下一步空缺显示中性「—」，不标红。
        NextActionText = HasNextSteps
            ? $"{NextStepProgressText} 项已完成"
            : HasNextAction
                ? item.NextAction
                : IsClosed ? "—" : "未填写 —— 写清由谁、在何时、完成什么";
        NextActionIsWarning = !HasNextAction && !IsClosed && CanClose;

        NeedsCompletion = !IsClosed && (IsSiteIssue
            ? string.IsNullOrWhiteSpace(item.Category) || string.IsNullOrWhiteSpace(item.SiteArea) || !HasNextAction
            : IsWorkTask && (string.IsNullOrWhiteSpace(item.DueAt) || !HasNextAction));

        StatusText = ItemTypeSemantics.StatusLabel(CanonicalStatus);
        StatusDot = CanonicalStatus switch
        {
            ItemTypeSemantics.Done or ItemTypeSemantics.Cancelled => GoodDot,
            ItemTypeSemantics.FollowUp or ItemTypeSemantics.InProgress or ItemTypeSemantics.Waiting => AccentDot,
            _ => NeutralDot,
        };

        CategoryText = string.IsNullOrWhiteSpace(item.Category) ? "" : item.Category;
        RemindText = Services.TimeText.Parse(item.RemindAt) is { } r
            ? $"提醒 {r.Month}-{r.Day} {r:HH:mm}"
            : "";
        // 02 数据字典：created_by ∈ {sj, pc}
        SourceText = item.CreatedBy switch
        {
            "" => "",
            "pc" or "win" => "电脑端",
            "sj" => "手机端",
            var s when s.Contains("phone") || s.Contains("mobile") || s.Contains("android") => "手机端",
            var s => s,
        };
        LinkedNode = item.LinkedNode;
        ResultText = item.Result;

        Photos = ParseJsonArray(item.Photos).Select(p => new PhotoViewModel(p)).ToList();
        HasPhotos = Photos.Count > 0;

        CreatedDay = Services.TimeText.DayOf(item.CreatedAt);

        ShowCloseBand = IsClosed && !string.IsNullOrWhiteSpace(item.Result);
        ShowNextBand = !ShowCloseBand && HasNextAction && !NextActionIsWarning;
        CloseBandText = FirstLine(item.Result);
        FootText = JoinMeta(TypeLabel, CategoryText, StatusText == "—" ? "" : StatusText, SourceText);
    }

    public SiteItem Model { get; }
    public string Id { get; }
    public string Text { get; }
    public string CanonicalType { get; }
    public string CanonicalStatus { get; }
    public string TypeLabel { get; }
    public bool IsDailyReminder { get; }
    public bool IsSiteFact { get; }
    public bool IsSiteIssue { get; }
    public bool IsWorkTask { get; }
    public bool IsWorkNote { get; }
    public bool IsTodo { get; }
    public bool CanSchedule { get; }
    public bool CanClose { get; }
    public bool CanPromote { get; }
    public Brush TypeBrush { get; }
    public bool IsClosed { get; }
    /// <summary>兼容既有绑定：单条 next_action 或 CR-009 分条任一存在即为 true。</summary>
    public bool HasNextAction { get; }
    public IReadOnlyList<NextStepEntry> NextSteps { get; }
    public bool HasNextSteps { get; }
    public int CompletedNextStepCount { get; }
    public int NextStepCount { get; }
    public int IncompleteNextStepCount => NextStepCount - CompletedNextStepCount;
    public string NextStepProgressText { get; }
    public string NextActionText { get; }
    /// <summary>下一步（单条/分条）均空且未闭环时警示。</summary>
    public bool NextActionIsWarning { get; }
    public bool NeedsCompletion { get; }
    public string StatusText { get; }
    public Brush StatusDot { get; }
    public string CategoryText { get; }
    public string RemindText { get; }
    public string SourceText { get; }
    public string LinkedNode { get; }
    public string ResultText { get; }
    public IReadOnlyList<PhotoViewModel> Photos { get; }
    public bool HasPhotos { get; }
    public DateOnly? CreatedDay { get; }
    public bool ShowNextBand { get; }
    public bool ShowCloseBand { get; }
    public string CloseBandText { get; }
    public string FootText { get; }

    private static string FirstLine(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        return text.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? text;
    }

    private static string JoinMeta(params string[] parts) =>
        string.Join(" · ", parts.Where(s => !string.IsNullOrWhiteSpace(s)));

    public static IReadOnlyList<string> ParseJsonArray(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return [];
            return doc.RootElement.EnumerateArray()
                .Where(e => e.ValueKind == JsonValueKind.String)
                .Select(e => e.GetString()!)
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .ToList();
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public IReadOnlyList<string> Tags => ParseJsonArray(Model.Tags);

    // 由所属页面 VM 注入（打开卷宗 / 完成圈占位 / 升格占位）
    public ICommand? OpenCommand { get; set; }
    public ICommand? RingCommand { get; set; }
    public ICommand? PromoteCommand { get; set; }
}
