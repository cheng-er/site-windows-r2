# W3-F 走查记录（桌面常驻与系统集成）

- 日期：2026-08-09（现场墙钟 +08:00；验收电脑本地日期为 2026-08-08）
- 应用：`src/SiteWindows.App`
- 数据：只使用 `验收副本`、`验收副本-F3` 与其临时复制库；生产库未用于演示写操作。
- 写路径：提醒推迟、闭环、同步、备份均经 Core 公开接口；SQLite 仅以只读查询复核结果。

## 结论

| 范围 | 走查结果 |
| --- | --- |
| 单实例与唤回 | 连续启动两份第二实例均退出，主进程始终只有 1 个；隐藏主窗被唤回。 |
| 关窗驻留与托盘 | `×` 后进程存活且主窗不可见；红点、单击迷你面板、双击主窗、右键三项菜单通过。 |
| 原生 Toast | 一分钟 ticker 在主窗隐藏后触发；两类标题、三按钮、推迟写回与闭环硬拦通过。 |
| 自启 | HKCU Run 键实际写入与删除通过，无管理员权限。 |
| 同步 | 2 分钟调度、手动同步、失败明细、断流红条及断网恢复补传通过。 |
| 每日备份 | 前台与 `--background` 启动均触发成功；跨日 UI、ticker、同步与 Toast 写入口统一先经过 Core 备份检查。 |
| 发布 | Release / win-x64 / self-contained / single-file，仅生成一个 exe。 |

## 1. 单实例、关窗驻留与唤回

先启动主实例，发送主窗口关闭消息后实测：

```text
Pid=1696
Alive=True
Hidden=True
```

随后连续启动两份相同 exe（等价于连续双击第二次启动）：

```text
Before=1
SecondExit=0
ThirdExit=0
After=1
Visible=True
VisibleHandle=22612260
```

最终代码复测 `--background` 冷启动与连续两次二次启动：

```text
后台主实例：Pid=20320, MainWindowHandle=0, BackupCount=1
SecondaryLaunches=2
ProcessCount=1
MainWindowHandle=2036102
MainWindowTitle=工程管理
```

结论：命名 Mutex 保证单实例；重复启动通过“当前用户 + 当前 Windows session”隔离的命名管道逐条投递激活载荷并唤回原窗口。管道替代单槽共享载荷后，并发 Toast 动作不会互相覆盖。

托盘走查：

- 有待提醒/逾期时图标右上角显示红点。
- 单击显示“今天该准备 / 到期”迷你面板，按紧急度和时间排序，最多 5 条；点击条目直达卷宗。
- 双击显示主窗口。
- 右键菜单为“打开面板 / 立即同步 / 退出”。
- 迷你面板按最终内容高度定位，完整位于任务栏上方。

## 2. 一分钟 ticker 与 Toast 动作

### 2.1 关窗后仍触发

在专用副本库中经 Core `PatchAsync` 把任务提醒写到启动后 20 秒：

```text
task-1781919342333-oqc73
remind_at=2026-08-09T11:20:04.896+08:00
remind_updated_at=2026-08-09T11:19:45.006+08:00
```

启动后点 `×`，主窗保持不可见、进程数为 1。下一次一分钟扫描弹出“⏰ 该开始准备”，随后只读查询 fired ledger：

```sql
select item_id, kind, at, fired_at
from reminder_fired
where item_id='task-1781919342333-oqc73'
order by fired_at desc;
```

```text
task-1781919342333-oqc73  remind  2026-08-09T11:20:04.896+08:00  2026-08-09T11:20:46.151+08:00
```

查询时主进程仍存活且主窗隐藏。Toast 未设置短时过期，关闭弹出层后仍可在系统通知中心查看。

### 2.2 推迟

“1 小时后”提交前：

```text
id=task-1781919342333-oqc73, remind_at='', remind_updated_at=''
```

点击 Toast“推迟”后，以只读 SQL 复核：

```text
id=task-1781919342333-oqc73
remind_at=2026-08-09T12:18:56.687+08:00
remind_updated_at=2026-08-09T11:18:56.693+08:00
```

差值为 1 小时；写操作由 App 调 `IItemWriter.PatchAsync` 完成。

### 2.3 完成与 CR-009 硬拦

对 1/3 的“3号机上游侧墙模板加固不牢”点击 Toast“完成”：主窗激活并直达卷宗，弹出 result 必填、二次确认的正常闭环框。提交后 Core 拒绝，弹窗原样显示：

```text
还有 2 条下一步未完成
```

事项未被误闭环。两种 Toast 均显示原文首行、推迟下拉框，以及“打开 / 推迟 / 完成”三个按钮。

### 2.4 旧通知的数据源保护

每条通知携带数据库绝对路径的稳定指纹。向最终主实例投递一条来源指纹不匹配的“推迟”动作，前后只读查询完全一致：

```text
before remind_at=2026-08-09T11:20:04.896+08:00
after  remind_at=2026-08-09T11:20:04.896+08:00
before remind_updated_at=2026-08-09T11:19:45.006+08:00
after  remind_updated_at=2026-08-09T11:19:45.006+08:00
```

同一副本的有效指纹动作随后写回：

```text
remind_at=2026-08-09T13:02:34.648+08:00
remind_updated_at=2026-08-09T12:02:34.659+08:00
```

差值为 1 小时。结论：旧通知若来自另一份副本，只提示“已阻止打开或写入”，不会误写当前生产数据。

## 3. 当前用户自启键

初始查询：

```text
reg query HKCU\Software\Microsoft\Windows\CurrentVersion\Run /v SiteWindows
ERROR: The system was unable to find the specified registry key or value.
exit=1
```

在设置页开启后：

```text
HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Run
    SiteWindows    REG_SZ    "D:\CCSwitch\claude\site-windows\src\SiteWindows.App\bin\Debug\net8.0-windows10.0.18362.0\win-x64\SiteWindows.App.exe" --background --db "C:\Users\程环宇\Documents\Codex\2026-08-08\new-chat\work\w3f-final-20260808-205551\console.db" --sync-config "C:\Users\程环宇\Documents\Codex\2026-08-08\new-chat\work\w3f-final-20260808-205551\missing.json"
exit=0
```

关闭开关后再次查询：

```text
ERROR: The system was unable to find the specified registry key or value.
exit=1
```

结论：写入和删除均成功；Run 命令固定携带当次已解析的数据库与同步配置绝对路径，登录后不会静默切回默认库。走查结束时恢复为未启用状态。

## 4. 同步断网与恢复补传

同步配置指向本机验收 WebDAV `127.0.0.1:18767`，数据库为临时副本。端口关闭时，Core scheduler 每 2 分钟执行并返回结构化失败；设置页显示：

```text
08-09 11:22 同步完成 · 上行 0 · 下行 2 · 含失败明细
08-09 11:24 同步完成 · 上行 0 · 下行 2 · 含失败明细

失败明细：
上行文件处理失败。
file / uplink：上行文件读取失败。
下行文件上传失败。
手机快照上传失败。
```

最终状态持久化复测（状态按“数据库 + 同步配置”指纹分区，不污染生产库）：

```text
第一次失败：LastSyncAttempt=2026-08-09T12:00:14.8235987+08:00
第二次失败：LastSyncAttempt=2026-08-09T12:00:45.7969721+08:00
两次均为：LastSyncFailureSince=2026-08-09T12:00:14.8235987+08:00
LastSyncOutcome=Partial
```

结论：失败轮次不会伪装成成功，也不会反复刷新断流起点。

启动验收 WebDAV 后点“立即同步”，设置页变为：

```text
状态：同步正常
最后成功：2026-08-09 11:26:04
本轮计数：上行 0 · 下行 2
失败明细：无
08-09 11:26 同步完成 · 上行 0 · 下行 2
```

最终恢复轮次的注册表状态：

```text
LastSyncAttempt=2026-08-09T12:01:25.3557266+08:00
LastSyncSuccess=2026-08-09T12:01:25.3557266+08:00
LastSyncOutcome=Success
LastSyncFailureSince=(empty)
LastSyncFailure=(empty)
```

验收服务日志：

```text
GET /工地记录/待办/上行.json -> 404
PROPFIND /工地记录 -> 207
PUT /工地记录/待办/下行.json -> 201
PUT /工地记录/待办/下行.json 596
PUT /工地记录/驾驶舱/手机快照.html -> 201
PUT /工地记录/驾驶舱/手机快照.html 5561
```

补传文件实际存在，大小分别为 596 B 与 5561 B。断流模拟副本把最后成功时间设为 2 天前，顶栏红条与侧边红点同时出现。

## 5. 每日备份

启动临时副本后设置页显示：

```text
最近 2026-08-09 11:28:18 · 共 1 份
```

文件位于数据库同级 `备份\win-console-2026-08-09.db`。最终 `--background` 冷启动复测时，主窗句柄保持为 0、进程存活，7 秒内已生成 1 份备份，证明隐藏启动仍完成初始化。App 在 UI 操作、提醒扫描/落账、Toast 推迟/完成及每轮同步前比较 +08:00 日期，跨日首次操作统一进入 `IMaintenanceService.BackupAsync`；退出会等待已开始的提醒落账与备份完成。Core 负责 SQLite 一致性快照、完整性检查、每日覆盖和 14 份保留策略。

## 6. 截图

全部为 1920×1080：

- `docs/验收截图/W3-F-托盘菜单-1920.png`
- `docs/验收截图/W3-F-迷你面板-1920.png`
- `docs/验收截图/W3-F-Toast-该开始准备-1920.png`
- `docs/验收截图/W3-F-Toast-今天到期-1920.png`
- `docs/验收截图/W3-F-设置页系统区-1920.png`
- `docs/验收截图/W3-F-断流红条-1920.png`

## 7. 构建、测试与发布

```text
dotnet build SiteWindows.sln --no-restore
成功：0 warning / 0 error

dotnet test SiteWindows.sln --no-restore
通过：69，失败：0，跳过：0

dotnet publish src\SiteWindows.App\SiteWindows.App.csproj -c Release -r win-x64 --self-contained -p:PublishSingleFile=true
成功
```

发布目录复核：

```text
SiteWindows.App.exe  189407899 bytes
文件数：1
SHA256：9D283D0ED32E1C81EA3D3A7CE035C0DB5E5C3079B52AF9C50BC2BD616F1C250B
```

发布与回滚步骤见 `docs/发布说明.md`。
