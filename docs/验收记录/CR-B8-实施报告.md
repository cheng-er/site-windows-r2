# CR-B8 · 实施报告

## 一、判据表

| 判据 | 结果 | 说明 |
| --- | --- | --- |
| `dotnet build src\SiteWindows.App\SiteWindows.App.csproj` | PASS | 0 个警告，0 个错误。 |
| `SiteWindows.App.Tests` | PASS | 220/220。 |
| `SiteWindows.Core.Tests` | PASS | 629/629；Core 工程文件未改。 |
| 探针 Env | PASS | 隔离参数通过。 |
| 探针 Baseline | PASS（有警告） | `tag=wb` 基线建立；当时无生产常驻进程，进程存活断言不适用。 |
| 探针 Check | PASS | items 58→58、闭环 38→38、edit_log 新增 0、注册表未改。 |
| `verify.ps1` | FAIL（环境门禁） | 工作树 24 个未提交条目，门禁按规范拒绝继续构建；未擅自提交设计方既有文件。原始输出见证据文件。 |
| 七屏静态/桌面目验 | PARTIAL | 六页真实桌面目验通过；105 的 `file://` 页面被内置浏览器策略拦截，未绕过。 |

## 二、证据索引

- `work\b8\evidence\build.txt`：最终 App 编译输出。
- `work\b8\evidence\app-test.txt`：App 测试汇总。
- `work\b8\evidence\core-test.txt`：Core 测试汇总。
- `work\b8\evidence\probe-env.txt`：探针隔离参数检查。
- `work\b8\evidence\probe-baseline.txt`：`wb` 基线及警告。
- `work\b8\evidence\probe-check.txt`：生产快照对照。
- `work\b8\evidence\verify.txt`：`verify.ps1` 原始判据摘要。
- `work\b8\shots\01-today.png`：今日页。
- `work\b8\shots\02-dossier-loaded.png`：卷宗停靠样本，无遮罩及底部动作。
- `work\b8\shots\03-issues.png`：问题页。
- `work\b8\shots\04-tasks.png`：待办页。
- `work\b8\shots\05-records.png`：记录默认列表页。
- `work\b8\shots\06-progress.png`：工程进度四指标页。
- `work\b8\shots\07-settings.png`：设置页及同步冲突入口。
- `work\verify\c8e388f-8063\verdict.csv`：门禁判据文件。

## 三、偏差与停点

- 视觉金标 `设计\105-终稿-审定.html` 的本地 `file://` 导航被内置浏览器 URL 策略拒绝，且没有可接管的既有标签页；未读取 `设计\100～104` 或 `设计\已归档\`，因此七屏只能按 106 明确规格和桌面实测结果对照。
- 工作台首条提醒从 `src\SiteWindows.App\Ui\WorkbenchLive.razor:35` 打开时，在当前数据上卷宗会停留在加载态或保留上一条已加载卷宗；记录/待办入口的卷宗可正常显示。入口仍走 `src\SiteWindows.App\ViewModels\MainViewModel.cs:517-523` 的既有加载路径，未改 Core、契约、schema、同步或写路径；该偏差等待设计方决定是否另开加载问题单。
- `verify.ps1` 因工作树已有设计方未提交条目而拒绝构建；本轮未提交、未清理、未覆盖这些既有文件。远程 WebShell 已完成六 key 静态对齐，但远程访问当前未设口令，未启动真实远程电路目验。

已暂停，等待设计方验收
