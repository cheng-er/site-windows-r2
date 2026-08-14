using SiteWindows.Core;
using SiteWindows.Core.Models;
using SiteWindows.App.Services;

namespace SiteWindows.App.Ui;

/// <summary>B0 只读预览数据源：对 App 已解析的库路径开只读查询（与主界面并行读,零写入）。</summary>
public sealed class PreviewData
{
    public async Task<IReadOnlyList<SiteItem>> LoadAsync()
    {
        var path = AppEnvironment.DatabasePath;
        if (string.IsNullOrWhiteSpace(path)) return [];
        var query = new SiteWindowsCoreFactory().OpenReadOnly(path);
        return await query.GetAllAsync();
    }
}
