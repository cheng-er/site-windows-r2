using System.Collections.ObjectModel;
using System.Text.Json;
using SiteWindows.Core.Contracts;
using SiteWindows.Core.Models;

namespace SiteWindows.App.ViewModels;

/// <summary>CR-033：同步冲突收件箱。只通过 ISyncConflictService 访问 Core；不直接开 SQLite。</summary>
public sealed class SyncConflictViewModel : ViewModelBase
{
    private readonly ISyncConflictService _service;
    private readonly Func<string, bool> _confirm;
    private bool _isBusy;
    private string _errorText = "";
    private string _statusText = "";

    public SyncConflictViewModel(ISyncConflictService service, Func<string, bool> confirm)
    {
        _service = service;
        _confirm = confirm;
        RefreshCommand = new RelayCommand(async _ => await RefreshAsync(), _ => !IsBusy);
    }

    public ObservableCollection<SyncConflictItemViewModel> Items { get; } = new();

    public RelayCommand RefreshCommand { get; }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (Set(ref _isBusy, value))
            {
                RefreshCommand.RaiseCanExecuteChanged();
                foreach (var item in Items)
                {
                    item.RaiseActionStatesChanged();
                }
            }
        }
    }

    /// <summary>首次进入页面后置真；后续进入只手动刷新。</summary>
    public bool HasLoaded { get; private set; }

    public string ErrorText
    {
        get => _errorText;
        private set => Set(ref _errorText, value);
    }

    public string StatusText
    {
        get => _statusText;
        private set => Set(ref _statusText, value);
    }

    public string OpenCountText => Items.Count == 0 ? "暂无待处理冲突" : $"{Items.Count} 条待处理";

    public async Task LoadAsync()
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        try
        {
            await LoadCoreAsync();
        }
        catch (Exception ex)
        {
            ErrorText = $"加载失败：{ex.Message}";
            StatusText = "加载失败";
        }
        finally
        {
            IsBusy = false;
            Raise(nameof(OpenCountText));
            HasLoaded = true;
        }
    }

    public async Task RefreshAsync()
    {
        await LoadAsync();
    }

    /// <summary>解决动作：busy 防重入（重复点击被忽略并返回 null），成功后重新加载，
    /// 失败保持列表与错误文案。Reapply/Custom 调用方先经确认委托；取消则立即返回 null。</summary>
    internal async Task<SyncConflictResolutionResult?> ResolveAsync(
        SyncConflictResolutionRequest request,
        bool requireConfirm)
    {
        if (IsBusy)
        {
            return null;
        }

        if (requireConfirm && !_confirm(request.Kind == SyncConflictResolutionKind.ReapplyLoser
                ? "恢复败方将以败方值覆盖当前值，并产生一条新的同步操作。确定？"
                : "自定义值将覆盖当前值，并产生一条新的同步操作。确定？"))
        {
            return null;
        }

        IsBusy = true;
        ErrorText = "";
        try
        {
            var result = await _service.ResolveAsync(request);
            await LoadCoreAsync();
            return result;
        }
        catch (Exception ex)
        {
            ErrorText = $"解决失败：{ex.Message}";
            StatusText = "解决失败";
            return null;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task LoadCoreAsync()
    {
        ErrorText = "";
        var rows = await _service.ListOpenAsync();
        Items.Clear();
        foreach (var row in rows)
        {
            Items.Add(new SyncConflictItemViewModel(this, row));
        }

        StatusText = rows.Count == 0 ? "无待处理同步冲突" : $"发现 {rows.Count} 条同步冲突";
        Raise(nameof(OpenCountText));
    }
}

/// <summary>单条冲突卡片：四动作 + 自定义 JSON 输入。$entity 禁用恢复败方/自定义。</summary>
public sealed class SyncConflictItemViewModel : ViewModelBase
{
    private readonly SyncConflictViewModel _owner;
    private string _customValueJson = "";
    private bool _customValueInvalid;

    public SyncConflictItemViewModel(SyncConflictViewModel owner, SyncConflictRecord record)
    {
        _owner = owner;
        Record = record;
        KeepWinnerCommand = new RelayCommand(async _ => await KeepWinnerAsync(), _ => CanKeepWinner);
        ReapplyLoserCommand = new RelayCommand(async _ => await ReapplyLoserAsync(), _ => CanResolveWriter);
        CustomCommand = new RelayCommand(async _ => await SubmitCustomAsync(), _ => CanSubmitCustom);
        DismissCommand = new RelayCommand(async _ => await DismissAsync(), _ => CanDismiss);
    }

    public SyncConflictRecord Record { get; }

    public string ConflictId => Record.ConflictId;
    public string Table => Record.Table;
    public string ItemId => Record.ItemId;
    public string Field => Record.Field;
    public string DetectedAt => Record.DetectedAt;
    public string WinnerValueJson => Record.WinnerOpId == Record.OpAId ? Record.OpAValueJson : Record.OpBValueJson;
    public string LoserValueJson => Record.LoserOpId == Record.OpAId ? Record.OpAValueJson : Record.OpBValueJson;
    public bool IsWinnerOpA => string.Equals(Record.WinnerOpId, Record.OpAId, StringComparison.Ordinal);
    public long WinnerLogicalVersion => IsWinnerOpA ? Record.OpALogicalVersion : Record.OpBLogicalVersion;
    public string WinnerOrigin => IsWinnerOpA ? Record.OpAOriginDeviceId : Record.OpBOriginDeviceId;
    public long LoserLogicalVersion => IsWinnerOpA ? Record.OpBLogicalVersion : Record.OpALogicalVersion;
    public string LoserOrigin => IsWinnerOpA ? Record.OpBOriginDeviceId : Record.OpAOriginDeviceId;
    public string OpAValueJson => Record.OpAValueJson;
    public string OpBValueJson => Record.OpBValueJson;
    public string OpAOrigin => Record.OpAOriginDeviceId;
    public string OpBOrigin => Record.OpBOriginDeviceId;
    public long OpALogicalVersion => Record.OpALogicalVersion;
    public long OpBLogicalVersion => Record.OpBLogicalVersion;
    public string WinnerOpId => Record.WinnerOpId;
    public string LoserOpId => Record.LoserOpId;
    public bool IsEntityConflict => string.Equals(Record.Field, "$entity", StringComparison.Ordinal);
    public bool CanResolveWriter => !IsEntityConflict && !_owner.IsBusy;
    public bool CanKeepWinner => !_owner.IsBusy;
    public bool CanDismiss => !_owner.IsBusy;

    public RelayCommand KeepWinnerCommand { get; }
    public RelayCommand ReapplyLoserCommand { get; }
    public RelayCommand CustomCommand { get; }
    public RelayCommand DismissCommand { get; }

    public string CustomValueJson
    {
        get => _customValueJson;
        set
        {
            if (Set(ref _customValueJson, value))
            {
                _customValueInvalid = !IsValidJson(value);
                Raise(nameof(CanSubmitCustom));
                Raise(nameof(ShowCustomHint));
                RaiseActionStatesChanged();
            }
        }
    }

    public bool CanSubmitCustom => CanResolveWriter && !_customValueInvalid && !string.IsNullOrWhiteSpace(CustomValueJson);

    public bool ShowCustomHint => _customValueInvalid || string.IsNullOrWhiteSpace(CustomValueJson);

    public Task<SyncConflictResolutionResult?> KeepWinnerAsync() =>
        _owner.ResolveAsync(new SyncConflictResolutionRequest(
            ConflictId, SyncConflictResolutionKind.KeepWinner, "", "", DateTimeOffset.Now), requireConfirm: false);

    public Task<SyncConflictResolutionResult?> ReapplyLoserAsync()
    {
        if (IsEntityConflict)
        {
            throw new InvalidOperationException("$entity 冲突只允许保留胜方或忽略。");
        }

        return _owner.ResolveAsync(new SyncConflictResolutionRequest(
            ConflictId, SyncConflictResolutionKind.ReapplyLoser, "", "", DateTimeOffset.Now), requireConfirm: true);
    }

    public Task<SyncConflictResolutionResult?> SubmitCustomAsync()
    {
        if (IsEntityConflict)
        {
            throw new InvalidOperationException("$entity 冲突只允许保留胜方或忽略。");
        }

        if (_customValueInvalid || string.IsNullOrWhiteSpace(CustomValueJson))
        {
            throw new InvalidOperationException("自定义值必须是合法 JSON。");
        }

        return _owner.ResolveAsync(new SyncConflictResolutionRequest(
            ConflictId, SyncConflictResolutionKind.Custom, CustomValueJson, "", DateTimeOffset.Now), requireConfirm: true);
    }

    public Task<SyncConflictResolutionResult?> DismissAsync() =>
        _owner.ResolveAsync(new SyncConflictResolutionRequest(
            ConflictId, SyncConflictResolutionKind.Dismiss, "", "", DateTimeOffset.Now), requireConfirm: false);

    internal void RaiseActionStatesChanged()
    {
        KeepWinnerCommand.RaiseCanExecuteChanged();
        ReapplyLoserCommand.RaiseCanExecuteChanged();
        CustomCommand.RaiseCanExecuteChanged();
        DismissCommand.RaiseCanExecuteChanged();
    }

    private static bool IsValidJson(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(value, new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
            });
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
