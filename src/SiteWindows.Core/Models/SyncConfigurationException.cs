namespace SiteWindows.Core.Models;

/// <summary>
/// CR-023B：同步配置文件本身的问题（缺失、不可读、格式非法）。
/// 单独立类型的唯一目的：让上层能把它和「数据库打开失败」区分开来报给用户。
/// </summary>
public sealed class SyncConfigurationException : Exception
{
    public SyncConfigurationException(string message)
        : base(message)
    {
    }

    public SyncConfigurationException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
