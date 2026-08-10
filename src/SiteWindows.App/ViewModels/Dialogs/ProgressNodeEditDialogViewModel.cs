using System.Globalization;
using System.Windows.Input;
using SiteWindows.Core.Contracts;
using SiteWindows.Core.Models;

namespace SiteWindows.App.ViewModels.Dialogs;

/// <summary>
/// CR-010 工程进度节点编辑/新增弹窗 VM。
/// 编辑态只允许改计划排期与执行字段；新增态额外开放编号、分组、层级等标识字段。
/// </summary>
public sealed class ProgressNodeEditDialogViewModel : ViewModelBase
{
    private readonly IProgressNodeWriter _writer;
    private readonly Action<bool> _dismiss;
    private readonly ProgressNode? _existing;

    public ProgressNodeEditDialogViewModel(
        IProgressNodeWriter writer,
        Action<bool> dismiss,
        ProgressNode? existing = null)
    {
        _writer = writer;
        _dismiss = dismiss;
        _existing = existing;
        IsAdd = existing is null;
        TitleText = IsAdd ? "新增工程节点" : "编辑工程节点";
        var statusOptions = new List<string> { "未开始", "进行中", "正常推进", "滞后", "已完成" };
        if (!string.IsNullOrWhiteSpace(existing?.Status)
            && !statusOptions.Contains(existing.Status.Trim(), StringComparer.Ordinal))
        {
            statusOptions.Add(existing.Status.Trim());
        }
        StatusOptions = statusOptions;

        SubmitCommand = new RelayCommand(async _ => await SubmitAsync());
        CancelCommand = new RelayCommand(_ => _dismiss(false));

        if (existing is not null)
        {
            Title = existing.Title;
            Sequence = existing.Sequence;
            Level1 = existing.Level1;
            Unit = existing.Unit;
            Workface = existing.Workface;
            Hierarchy = existing.Hierarchy;
            PlannedStart = existing.PlannedStart;
            TargetFinish = existing.TargetFinish;
            ActualFinishDate = existing.ActualFinishDate;
            Status = string.IsNullOrWhiteSpace(existing.Status) ? "未开始" : existing.Status.Trim();
            LatestProgress = existing.LatestProgress;
            DelayReason = existing.DelayReason;
            ImpactAssessment = existing.ImpactAssessment;
            RecoveryAction = existing.RecoveryAction;
            DelayNote = existing.DelayNote;
            NeedsReport = existing.NeedsReport == 1;
        }
        else
        {
            Status = "未开始";
            IsLeaf = true;
        }
    }

    public bool IsAdd { get; }
    public string TitleText { get; }

    public IReadOnlyList<string> StatusOptions { get; }

    private string _title = "";
    public string Title
    {
        get => _title;
        set
        {
            if (Set(ref _title, value)) Raise(nameof(CanSubmit));
        }
    }

    private string _sequence = "";
    public string Sequence
    {
        get => _sequence;
        set => Set(ref _sequence, value);
    }

    private string _level1 = "";
    public string Level1
    {
        get => _level1;
        set => Set(ref _level1, value);
    }

    private string _unit = "";
    public string Unit
    {
        get => _unit;
        set => Set(ref _unit, value);
    }

    private string _workface = "";
    public string Workface
    {
        get => _workface;
        set => Set(ref _workface, value);
    }

    private string _hierarchy = "";
    public string Hierarchy
    {
        get => _hierarchy;
        set => Set(ref _hierarchy, value);
    }

    private bool _isLeaf = true;
    public bool IsLeaf
    {
        get => _isLeaf;
        set => Set(ref _isLeaf, value);
    }

    private string _plannedStart = "";
    public string PlannedStart
    {
        get => _plannedStart;
        set => Set(ref _plannedStart, value);
    }

    private string _targetFinish = "";
    public string TargetFinish
    {
        get => _targetFinish;
        set => Set(ref _targetFinish, value);
    }

    private string _actualFinishDate = "";
    public string ActualFinishDate
    {
        get => _actualFinishDate;
        set => Set(ref _actualFinishDate, value);
    }

    private string _status = "";
    public string Status
    {
        get => _status;
        set
        {
            if (Set(ref _status, value)) Raise(nameof(CanSubmit));
        }
    }

    private string _latestProgress = "";
    public string LatestProgress
    {
        get => _latestProgress;
        set => Set(ref _latestProgress, value);
    }

    private string _delayReason = "";
    public string DelayReason
    {
        get => _delayReason;
        set => Set(ref _delayReason, value);
    }

    private string _impactAssessment = "";
    public string ImpactAssessment
    {
        get => _impactAssessment;
        set => Set(ref _impactAssessment, value);
    }

    private string _recoveryAction = "";
    public string RecoveryAction
    {
        get => _recoveryAction;
        set => Set(ref _recoveryAction, value);
    }

    private string _delayNote = "";
    public string DelayNote
    {
        get => _delayNote;
        set => Set(ref _delayNote, value);
    }

    private bool _needsReport;
    public bool NeedsReport
    {
        get => _needsReport;
        set => Set(ref _needsReport, value);
    }

    private string _errorText = "";
    public string ErrorText
    {
        get => _errorText;
        private set => Set(ref _errorText, value);
    }

    private bool _isBusy;
    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (Set(ref _isBusy, value))
            {
                Raise(nameof(CanSubmit));
                Raise(nameof(IsIdle));
            }
        }
    }

    public bool IsIdle => !IsBusy;
    public bool CanSubmit => !IsBusy && !string.IsNullOrWhiteSpace(Title) && !string.IsNullOrWhiteSpace(Status);

    public ICommand SubmitCommand { get; }
    public ICommand CancelCommand { get; }

    public async Task SubmitAsync()
    {
        if (IsBusy) return;
        ErrorText = "";

        if (string.IsNullOrWhiteSpace(Title))
        {
            ErrorText = "节点名称不能为空。";
            return;
        }

        if (string.IsNullOrWhiteSpace(Status))
        {
            ErrorText = "状态不能为空。";
            return;
        }

        if (!IsValidDate(PlannedStart))
        {
            ErrorText = "计划开始日期格式应为 yyyy-MM-dd。";
            return;
        }

        if (!IsValidDate(TargetFinish))
        {
            ErrorText = "目标完成日期格式应为 yyyy-MM-dd。";
            return;
        }

        if (!IsValidDate(ActualFinishDate))
        {
            ErrorText = "实际完成日期格式应为 yyyy-MM-dd。";
            return;
        }

        IsBusy = true;
        try
        {
            if (IsAdd)
            {
                var draft = new ProgressNodeDraft
                {
                    Title = Title.Trim(),
                    Sequence = Sequence.Trim(),
                    Level1 = string.IsNullOrWhiteSpace(Level1) ? "未分组工程" : Level1.Trim(),
                    Unit = Unit.Trim(),
                    Workface = Workface.Trim(),
                    Hierarchy = Hierarchy.Trim(),
                    IsSummary = IsLeaf ? 0 : 1,
                    IsLeaf = IsLeaf ? 1 : 0,
                    Status = Status.Trim(),
                    PlannedStart = PlannedStart.Trim(),
                    TargetFinish = TargetFinish.Trim(),
                    ActualFinishDate = ActualFinishDate.Trim(),
                    LatestProgress = LatestProgress.Trim(),
                    DelayReason = DelayReason.Trim(),
                    ImpactAssessment = ImpactAssessment.Trim(),
                    RecoveryAction = RecoveryAction.Trim(),
                    DelayNote = DelayNote.Trim(),
                    NeedsReport = NeedsReport ? 1 : 0,
                };
                await _writer.AddLocalNodeAsync(draft);
            }
            else if (_existing is not null)
            {
                var patch = new ProgressNodePatch
                {
                    PlannedStart = PlannedStart.Trim(),
                    TargetFinish = TargetFinish.Trim(),
                    Status = Status.Trim(),
                    LatestProgress = LatestProgress.Trim(),
                    ActualFinishDate = ActualFinishDate.Trim(),
                    DelayReason = DelayReason.Trim(),
                    ImpactAssessment = ImpactAssessment.Trim(),
                    RecoveryAction = RecoveryAction.Trim(),
                    DelayNote = DelayNote.Trim(),
                    NeedsReport = NeedsReport ? 1 : 0,
                };
                if (PatchMatchesExisting(patch, _existing))
                {
                    _dismiss(true);
                    return;
                }
                await _writer.UpdateNodeAsync(_existing.Id, patch);
            }

            _dismiss(true);
        }
        catch (Exception ex)
        {
            ErrorText = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private static bool IsValidDate(string value) =>
        string.IsNullOrWhiteSpace(value)
        || DateOnly.TryParseExact(
            value.Trim(),
            "yyyy-MM-dd",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out _);

    private static bool PatchMatchesExisting(ProgressNodePatch patch, ProgressNode existing) =>
        patch.PlannedStart == existing.PlannedStart.Trim()
        && patch.TargetFinish == existing.TargetFinish.Trim()
        && patch.Status == existing.Status.Trim()
        && patch.LatestProgress == existing.LatestProgress.Trim()
        && patch.ActualFinishDate == existing.ActualFinishDate.Trim()
        && patch.DelayReason == existing.DelayReason.Trim()
        && patch.ImpactAssessment == existing.ImpactAssessment.Trim()
        && patch.RecoveryAction == existing.RecoveryAction.Trim()
        && patch.DelayNote == existing.DelayNote.Trim()
        && patch.NeedsReport == existing.NeedsReport;
}
