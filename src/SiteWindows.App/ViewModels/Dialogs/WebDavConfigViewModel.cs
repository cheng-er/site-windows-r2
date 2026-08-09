using System.Windows.Input;
using SiteWindows.App.Services;

namespace SiteWindows.App.ViewModels.Dialogs;

/// <summary>R1-补遗：WebDAV 配置弹窗 VM。不持有已存密码明文，保存时空值表示保留。</summary>
public sealed class WebDavConfigViewModel : ViewModelBase
{
    private readonly SyncConfigService _service;
    private readonly IWriteHost _host;

    public WebDavConfigViewModel(SyncConfigService service, IWriteHost host)
    {
        _service = service;
        _host = host;
        SaveCommand = new RelayCommand(_ => Save(), _ => !IsBusy);
        CancelCommand = new RelayCommand(_ => { });
        Load();
    }

    private string _url = "";
    public string Url
    {
        get => _url;
        set => Set(ref _url, value);
    }

    /// <summary>本次可能重填的用户名；空表示保留原值。</summary>
    public string NewUsername { get; set; } = "";

    /// <summary>本次可能重填的密码；由视图 PasswordChanged 事件写入，空表示保留原值。</summary>
    public string NewPassword { get; set; } = "";

    private bool _isSyncEnabled;
    public bool IsSyncEnabled
    {
        get => _isSyncEnabled;
        set => Set(ref _isSyncEnabled, value);
    }

    private bool _hasStoredUsername;
    public bool HasStoredUsername
    {
        get => _hasStoredUsername;
        private set
        {
            if (Set(ref _hasStoredUsername, value)) Raise(nameof(UsernamePlaceholder));
        }
    }

    private bool _hasStoredPassword;
    public bool HasStoredPassword
    {
        get => _hasStoredPassword;
        private set
        {
            if (Set(ref _hasStoredPassword, value)) Raise(nameof(PasswordPlaceholder));
        }
    }

    public string UsernamePlaceholder => HasStoredUsername ? "已配置" : "未配置";
    public string PasswordPlaceholder => HasStoredPassword ? "已配置" : "未配置";

    private bool _isBusy;
    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (Set(ref _isBusy, value))
            {
                Raise(nameof(IsIdle));
                Raise(nameof(SaveCommand));
            }
        }
    }

    public bool IsIdle => !IsBusy;

    private string _errorText = "";
    public string ErrorText
    {
        get => _errorText;
        private set => Set(ref _errorText, value);
    }

    public bool Saved { get; private set; }

    public ICommand SaveCommand { get; }
    public ICommand CancelCommand { get; }

    private void Load()
    {
        try
        {
            var stored = _service.Load();
            Url = stored.Url;
            IsSyncEnabled = stored.IsEnabled;
            HasStoredUsername = stored.HasStoredUsername;
            HasStoredPassword = stored.HasStoredPassword;
            ErrorText = "";
        }
        catch (Exception ex)
        {
            ErrorText = $"读取配置失败：{ex.Message}";
        }
    }

    private void Save()
    {
        if (IsBusy) return;
        IsBusy = true;
        ErrorText = "";
        try
        {
            var saved = _service.Save(Url, NewUsername, NewPassword);
            IsSyncEnabled = saved.IsEnabled;
            HasStoredUsername = saved.HasStoredUsername;
            HasStoredPassword = saved.HasStoredPassword;
            _host.ShowToast("已保存，重启后生效");
            Saved = true;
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
}
