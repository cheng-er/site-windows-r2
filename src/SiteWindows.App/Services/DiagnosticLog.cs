using System.IO;
using System.Text;

namespace SiteWindows.App.Services;

/// <summary>
/// CR-023：持久诊断日志。CR-022 用的 Trace.WriteLine 在 Release 下无监听者、等于写进虚空，
/// 本类是 22 §5.2 移交的落地物。
/// <para>
/// 两条不可动摇的性质：
/// ① **绝不抛异常**——诊断通道自己变成故障源是最坏的结果。被独占锁定时会静默丢行，
///    这是有意的取舍（设计方实测：FileShare.None 占用下不抛、丢行、释放后自动恢复）。
///    **不要把它"修"成抛异常或重试。**
/// ② **绝不写生产数据目录**——AppEnvironment.DataDirectory 是库文件所在目录
///    （A4 后默认 site-windows\data\；切换前仍可能是 site-console\data\），
///    里面是 console.db 与封存底档；日志写那里会污染生产目录并进入备份范围。
/// </para>
/// </summary>
public sealed class DiagnosticLog
{
    private readonly string _directory;
    private readonly string _fileName;
    private readonly long _maxBytes;
    private readonly object _gate = new();

    public DiagnosticLog(string directory, string fileName = "diagnostic.log", long maxBytes = 1_000_000)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        _directory = directory;
        _fileName = fileName;
        _maxBytes = maxBytes;
    }

    /// <summary>进程级实例：%LOCALAPPDATA%\SiteWindows\logs\diagnostic.log。</summary>
    public static DiagnosticLog Default { get; } = new(
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SiteWindows",
            "logs"));

    public string CurrentPath => Path.Combine(_directory, _fileName);

    public string ArchivePath => CurrentPath + ".1";

    /// <summary>写一行。任何失败都被吞掉——见类注释性质 ①。</summary>
    public void Write(string category, string message)
    {
        try
        {
            lock (_gate)
            {
                Directory.CreateDirectory(_directory);
                RotateIfNeeded();
                var stamp = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss.fffzzz");
                File.AppendAllText(CurrentPath, $"{stamp} | {category} | {message}{Environment.NewLine}", Encoding.UTF8);
            }
        }
        catch
        {
            // 有意吞掉：诊断失败不得升级为功能失败。
        }
    }

    private void RotateIfNeeded()
    {
        var info = new FileInfo(CurrentPath);
        if (!info.Exists || info.Length < _maxBytes) return;
        if (File.Exists(ArchivePath)) File.Delete(ArchivePath);
        File.Move(CurrentPath, ArchivePath);
    }
}
