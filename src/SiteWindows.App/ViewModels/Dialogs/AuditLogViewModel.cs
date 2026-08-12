using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows.Input;
using Microsoft.Win32;
using SiteWindows.App.Services;
using SiteWindows.Core.Contracts;
using SiteWindows.Core.Models;

namespace SiteWindows.App.ViewModels.Dialogs;

/// <summary>R1-补遗：编辑日志审计查看器 VM。只读，不触碰任何凭证存储。</summary>
public sealed class AuditLogViewModel : ViewModelBase
{
    private readonly IAuditLogStore _store;
    private readonly IWriteHost _host;

    public AuditLogViewModel(IAuditLogStore store, IWriteHost host)
    {
        _store = store;
        _host = host;
        QueryCommand = new RelayCommand(async _ => await QueryAsync(), _ => !IsBusy);
        ExportCommand = new RelayCommand(async _ => await ExportAsync(), _ => !IsBusy && Entries.Count > 0);
        _ = QueryAsync();
    }

    public ObservableCollection<AuditLogRowViewModel> Entries { get; } = [];
    public ObservableCollection<AuditChangeSetViewModel> ChangeSets { get; } = [];

    private string _fromDate = "";
    public string FromDate
    {
        get => _fromDate;
        set => Set(ref _fromDate, value);
    }

    private string _toDate = "";
    public string ToDate
    {
        get => _toDate;
        set => Set(ref _toDate, value);
    }

    private string _keyword = "";
    public string Keyword
    {
        get => _keyword;
        set => Set(ref _keyword, value);
    }

    private bool _isBusy;
    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (Set(ref _isBusy, value))
            {
                Raise(nameof(IsIdle));
                Raise(nameof(QueryCommand));
                Raise(nameof(ExportCommand));
            }
        }
    }

    public bool IsIdle => !IsBusy;

    private string _statusText = "";
    public string StatusText
    {
        get => _statusText;
        private set => Set(ref _statusText, value);
    }

    public ICommand QueryCommand { get; }
    public ICommand ExportCommand { get; }

    private async Task QueryAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            var filter = BuildFilter();
            var changeSets = await _store.QueryChangeSetsAsync(filter);
            Entries.Clear();
            ChangeSets.Clear();
            foreach (var changeSet in changeSets)
            {
                var viewModel = new AuditChangeSetViewModel(changeSet);
                ChangeSets.Add(viewModel);
                foreach (var entry in viewModel.Entries)
                {
                    Entries.Add(entry);
                }
            }
            StatusText = $"共 {Entries.Count} 条 / {ChangeSets.Count} 个变更集";
        }
        catch (Exception ex)
        {
            StatusText = $"查询失败：{ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task ExportAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            var filter = BuildFilter();
            var jsonl = await _store.ExportJsonlAsync(filter);
            var dialog = new SaveFileDialog
            {
                FileName = $"edit_log-{TimeText.SiteNow():yyyyMMdd}.jsonl",
                DefaultExt = ".jsonl",
                Filter = "JSON Lines (*.jsonl)|*.jsonl|All files (*.*)|*.*",
            };
            if (dialog.ShowDialog() != true)
            {
                StatusText = "导出已取消";
                return;
            }

            await File.WriteAllTextAsync(dialog.FileName, jsonl, System.Text.Encoding.UTF8);
            _host.ShowToast($"已导出 {Entries.Count} 条到 {Path.GetFileName(dialog.FileName)}");
            StatusText = $"共 {Entries.Count} 条 · 已导出";
        }
        catch (Exception ex)
        {
            StatusText = $"导出失败：{ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private AuditLogFilter BuildFilter()
    {
        var fromDate = ParseIsoDate(FromDate);
        var toDate = ParseIsoDate(ToDate);
        var toExclusive = toDate is { } d ? d.AddDays(1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : null;

        return new AuditLogFilter
        {
            FromDate = fromDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ToDate = toExclusive,
            ItemId = string.IsNullOrWhiteSpace(Keyword) ? null : Keyword.Trim(),
            Limit = 500,
        };
    }

    private static DateOnly? ParseIsoDate(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        return DateOnly.TryParseExact(value.Trim(), ["yyyy-MM-dd", "yyyy/M/d", "yyyy-M-d"],
            CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
            ? day
            : null;
    }
}

public sealed class AuditLogRowViewModel
{
    public AuditLogRowViewModel(AuditLogEntry entry)
    {
        At = entry.At;
        Source = entry.Source;
        TableField = string.IsNullOrEmpty(entry.Field)
            ? entry.Table
            : $"{entry.Table}.{entry.Field}";
        Operation = entry.Operation;
        ChangeText = string.IsNullOrEmpty(entry.OldValue)
            ? $"→ {Trim(entry.NewValue)}"
            : $"{Trim(entry.OldValue)} → {Trim(entry.NewValue)}";
        Result = entry.Result;
    }

    public string At { get; }
    public string Source { get; }
    public string TableField { get; }
    public string Operation { get; }
    public string ChangeText { get; }
    public string Result { get; }

    private static string Trim(string value) =>
        value.Length > 80 ? value[..77] + "…" : value;
}

public sealed class AuditChangeSetViewModel
{
    public AuditChangeSetViewModel(AuditChangeSet changeSet)
    {
        BatchId = changeSet.BatchId;
        FirstAt = changeSet.FirstAt;
        LastAt = changeSet.LastAt;
        Entries = changeSet.Entries.Select(entry => new AuditLogRowViewModel(entry)).ToArray();
    }

    public string BatchId { get; }
    public string FirstAt { get; }
    public string LastAt { get; }
    public IReadOnlyList<AuditLogRowViewModel> Entries { get; }
    public string HeaderText => string.IsNullOrEmpty(BatchId)
        ? $"历史单条记录 · {FirstAt}"
        : $"变更集 {BatchId} · {FirstAt} — {LastAt} · {Entries.Count} 条";
}
