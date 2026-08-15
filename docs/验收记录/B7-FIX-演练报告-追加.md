# CR-B7-FIX GATE 1-B 演练报告（追加）

> 依据：`设计\59`（已入库）及 CR-B7-FIX GATE 1-B 口头追加指令。
> 本追加只做现场取证，不进入 GATE 2；未 push、未 amend。

## 0. 铁律核对

- 执行前及执行后均未发现 `SiteWindows.App.exe` 或工程管理进程；本次没有启动任何工程管理进程。
- 没有删除、移动或覆盖 `dbforensics`、`b7-recovery`、`b7-probe*` 范围内任何文件；本追加只在 `work\b7-fix` 新增/改名单点证据。
- 线上库 `D:\CCSwitch\claude\site-windows\data\console.db` 本次只作为 `Copy-Item -Force` 的复制源；没有对原文件执行 SQLite 打开、查询、写入或恢复。
- WAL/SHM 只复制到副本；没有删除任何 `.db`、`.db-wal`、`.db-shm` 文件。

## A. 旧证据保留

按指令将 `work\b7-fix\live-before.db` 改名为 `work\b7-fix\live-before-t1.db`。只改主文件名；原有 `live-before.db-wal`、`live-before.db-shm` 保留原名、未删除、未改写。

| 文件 | SHA-256 | Length | LastWriteTime | LastWriteTimeUtc | Attributes |
|---|---|---:|---|---|---|
| `work\b7-fix\live-before-t1.db` | `7B2AC288DD92EBA1FD92634737E379BA01CE845CC8E87942D70643A194DC5785` | 983040 | `2026-08-14T20:12:14.7573108-07:00` | `2026-08-15T03:12:14.7573108Z` | Archive |

## B. 现场副本快照

按 `console.db → live-after-t2.db`、`console.db-wal → live-after-t2.db-wal`、`console.db-shm → live-after-t2.db-shm` 顺序使用 `Copy-Item -Force`。三份源均存在并已复制。

| 副本 | SHA-256 | Length | LastWriteTime | LastWriteTimeUtc | Attributes |
|---|---|---:|---|---|---|
| `work\b7-fix\live-after-t2.db` | `EE435C8640747EF88BC3797C8DBB10798D7F506BFB70FBAC25B4E7CE30ED5448` | 983040 | `2026-08-14T20:53:59.5498887-07:00` | `2026-08-15T03:53:59.5498887Z` | Archive |
| `work\b7-fix\live-after-t2.db-wal` | `E3B0C44298FC1C149AFBF4C8996FB92427AE41E4649B934CA495991B7852B855` | 0 | `2026-08-14T20:54:00.8732775-07:00` | `2026-08-15T03:54:00.8732775Z` | Archive |
| `work\b7-fix\live-after-t2.db-shm` | `FD4C9FDA9CD3F9AE7C962B0DDF37232294D55580E1AA165AA06129B8549389EB` | 32768 | `2026-08-14T20:54:56.2433804-07:00` | `2026-08-15T03:54:56.2433804Z` | Archive |

## C. 副本 WAL 归并

Python `sqlite3` 以 `file:...?...mode=ro` 只读打开 `live-after-t2.db`，设置 `PRAGMA query_only=ON`，再通过 `Connection.backup()` 写出 `live-after-t2-merged.db`。原始副本未作写入；后续差分使用 merged 副本。

| 文件 | SHA-256 | Length | LastWriteTime | LastWriteTimeUtc | Attributes |
|---|---|---:|---:|---|---|
| `work\b7-fix\live-after-t2-merged.db` | `40D82E4FD4D38ABD798721A6DD7591F2840FDED8B8F7C7081BC3B6EDDAB914F1` | 983040 | `2026-08-14T21:27:28.5427705-07:00` | `2026-08-15T04:27:28.5427705Z` | Archive |

## D. `live-before-t1.db` 与 `live-after-t2-merged.db` 差分

两份副本均以 read-only URI 打开。差分结果如下：

| 表 | before 行数 | after 行数 | 新增 | 删除 | 改动 | 结论 |
|---|---:|---:|---:|---:|---:|---|
| `items` | 58 | 58 | 0 | 0 | 0 | 无新增、删除或更新；没有新的 `status`/`canonical_status` 变化 |
| `sync_outbox` | 1 | 1 | 0 | 0 | 0 | 唯一行不变，`delivered=0` 前后不变 |
| `timeline` | 81 | 81 | 0 | 0 | 0 | 无差异 |
| `edit_log` | 516 | 518 | 2 | 0 | 0 | 新增两条，见下方原文 |
| `meta` | 93 | 93 | 0 | 0 | 0 | 无差异 |

`items` 的 `(status, canonical_status)` 计数 before/after 完全一致：`("", "OPEN")=3`、`("已闭环", "DONE")=32`、`("未处理", "OPEN")=21`、`("跟进中", "FOLLOW_UP")=2`。本次现场差分未发现新增/删除事项，也未发现新的终态变更。

`sync_outbox` 唯一行 before/after 原值一致：`id=1`、`event=close`、`item_id=task-1781923403764-4oiks`、`delivered=0`；payload 中已有的结果为 `探针写失败路径`，属于旧基线状态，不是本次 B7-FIX 现场差分新增。

### `edit_log` 新增行原文

```text
{"id":517,"at":"2026-08-15T11:53:55.823+08:00","source":"win","tbl":"meta","item_id":"daily_backup","field":"snapshot","op":"backup","old_value":"","new_value":"{\"run\":\"1931593894214ee6a56d6bcf23400f21\",\"chain\":\"0bc83c3b398eb54b\",\"path\":\"win-console-2026-08-15.db\",\"count\":2,\"pruned\":0,\"reconciled\":false}","result":"success","batch_id":"c1fc626f6bbc4d87b5889b2c58b06025"}
{"id":518,"at":"2026-08-15T11:53:59.471+08:00","source":"win-sync","tbl":"items","item_id":"record-9f206cba-ebf9-4ca7-9be1-3fa494d6d45b","field":"*","op":"ingest","old_value":"","new_value":"{\"stream\":\"items\",\"reason\":\"上行事项格式、写入或生命周期冲突：旧终态快照与已有终态冲突，已延后。\"}","result":"failed","batch_id":"77997e5bd5ef4529b5254a04e80b8276"}
```

## E. `schema_version` 抽验

`D:\CCSwitch\claude\site-windows\data\备份\0bc83c3b398eb54b\` 内按最近写入时间可用的 `win-console-*.db` 只有 2 份，未凑造第 3～5 份；两份均以 SQLite read-only URI 抽验：

| 文件 | Length | `PRAGMA schema_version` |
|---|---:|---:|
| `win-console-2026-08-15.db` | 983040 | 1 |
| `win-console-2026-08-14.db` | 974848 | 1 |

## F. 猎写者检查（全部只查不改）

### F1. 计划任务

为避免口头命令中 `TaskPath` 与 `TaskName` 的拼接歧义，LastRun 使用等价的 `Get-ScheduledTaskInfo -TaskPath ... -TaskName ...` 参数形式；没有调用任何任务修改命令。

```powershell
NO_MATCHING_SCHEDULED_TASK
```

### F2. Startup 文件夹

```text
    Directory: C:\Users\程环宇\AppData\Roaming\Microsoft\Windows\Start Menu\Programs\Startup

Mode                 LastWriteTime         Length Name
----                 -------------         ------ ----
-a---           2026/2/10     3:46           1336 发送至 OneNote.lnk
```

### F3. Run / RunOnce 注册表

```text
HKCU Run

OneDrive       : "C:\Users\程环宇\AppData\Local\Microsoft\OneDrive\OneDrive.exe" /background
Weixin         : "C:\Program Files\Tencent\Weixin\Weixin.exe" -autorun
quark          : "C:\Program Files\Quark\quark.exe" --launch-from=loginitem
Wox            : C:\Users\程环宇\AppData\Local\Wox\app-1.3.524\Wox.exe
QQNT           : "C:\Program Files\Tencent\QQNT\QQ.exe" /background
雅水移动       : C:\Program Files (x86)\ydpt\ydpt.exe
BaiduYunDetect : "C:\Users\程环宇\AppData\Roaming\baidu\BaiduNetdisk\YunDetectService.exe"
BaiduYunGuanjia: "C:\Users\程环宇\AppData\Roaming\baidu\BaiduNetdisk\BaiduNetdisk.exe" AutoRun
MuMuPlayerService: C:\Program Files\Netease\MuMu Player 12\shell\MuMuPlayerService.exe
Feishu-dagtjt11: "C:\Users\程环宇\AppData\Local\DigitalSDIC\DigitalSDIC.exe"
ctfmon         : C:\Windows\system32\ctfmon.exe
electron.app.NetdiskFs-UI: D:\NetdiskFs\NetdiskFs-UI.exe
RiotClient     : C:\Riot Games\Riot Client\RiotClientServices.exe --launch-background-mode
GameViewer     : "C:\Program Files\Netease\GameViewer\GameViewer.exe" --auto-run
QQMusic        : "C:\Program Files (x86)\Tencent\QQMusic\QQMusic.exe" /background
SiteWindows    : "D:\CCSwitch\claude\site-windows-r2\发布\工程管理-v2.10-2026-08-14.exe" --background --db "D:\CCSwitch\claude\site-windows\data\console.db"
MicrosoftEdgeAutoLaunch_C0957D55D9262F1733661CC027A85B50: "C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe" --no-startup-window --win-session-start

HKLM Run

SecurityHealth: C:\Windows\system32\SecurityHealthSystray.exe
RtkAudUService: "C:\Windows\System32\DriverStore\FileRepository\realtekservice.inf_amd64_31dd95d009763f70\RtkAudUService64.exe" -background
sysdiag: "C:\Program Files\Huorong\Sysdiag\bin\hipstray.exe"
Everything: "C:\Program Files\Everything\Everything.exe" -startup
Autodesk Access Service: "C:\Program Files\Autodesk\AdODIS\V1\Setup\AdskAccess.exe" --autoLaunch
Autodesk Access: "C:\Program Files\Autodesk\AdODIS\V1\Access\AdskAccessCore.exe" --minimizedUi --autoLaunch
Bentley License Service: C:\Program Files\Common Files\Bentley Shared\CONNECTION Client\LicService\Bentley.Licensing.Service.exe
AweSun: "C:\Program Files\Oray\AweSun\AweSun.exe" --cmd=autorun
Riot Vanguard: "C:\Program Files\Riot Vanguard\vgtray.exe"

HKCU RunOnce

Delete Cached Update Binary: C:\Windows\system32\cmd.exe /q /c del /q "C:\Users\程环宇\AppData\Local\Microsoft\OneDrive\Update\OneDriveSetup.exe"
Delete Cached Standalone Update Binary: C:\Windows\system32\cmd.exe /q /c del /q "C:\Users\程环宇\AppData\Local\Microsoft\OneDrive\StandaloneUpdater\OneDriveSetup.exe"
Uninstall 26.134.0713.0004: C:\Windows\system32\cmd.exe /q /c rmdir /s /q "C:\Users\程环宇\AppData\Local\Microsoft\OneDrive\26.134.0713.0004"
Uninstall 26.134.0713.0007: C:\Windows\system32\cmd.exe /q /c rmdir /s /q "C:\Users\程环宇\AppData\Local\Microsoft\OneDrive\26.134.0713.0007"
```

### F4. `Win32_StartupCommand`

```text
发送至 OneNote        | 发送至 OneNote.lnk | Startup | DESKTOP-038SI6V\程环宇
OneDrive              | "C:\Users\程环宇\AppData\Local\Microsoft\OneDrive\OneDrive.exe" /background | HKU...\Run | DESKTOP-038SI6V\程环宇
Weixin                | "C:\Program Files\Tencent\Weixin\Weixin.exe" -autorun | HKU...\Run | DESKTOP-038SI6V\程环宇
quark                 | "C:\Program Files\Quark\quark.exe" --launch-from=loginitem | HKU...\Run | DESKTOP-038SI6V\程环宇
Wox                   | C:\Users\程环宇\AppData\Local\Wox\app-1.3.524\Wox.exe | HKU...\Run | DESKTOP-038SI6V\程环宇
QQNT                  | "C:\Program Files\Tencent\QQNT\QQ.exe" /background | HKU...\Run | DESKTOP-038SI6V\程环宇
雅水移动              | C:\Program Files (x86)\ydpt\ydpt.exe | HKU...\Run | DESKTOP-038SI6V\程环宇
BaiduYunDetect        | "C:\Users\程环宇\AppData\Roaming\baidu\BaiduNetdisk\YunDetectService.exe" | HKU...\Run | DESKTOP-038SI6V\程环宇
BaiduYunGuanjia       | "C:\Users\程环宇\AppData\Roaming\baidu\BaiduNetdisk\BaiduNetdisk.exe" AutoRun | HKU...\Run | DESKTOP-038SI6V\程环宇
MuMuPlayerService     | C:\Program Files\Netease\MuMu Player 12\shell\MuMuPlayerService.exe | HKU...\Run | DESKTOP-038SI6V\程环宇
Feishu-dagtjt11       | "C:\Users\程环宇\AppData\Local\DigitalSDIC\DigitalSDIC.exe" | HKU...\Run | DESKTOP-038SI6V\程环宇
ctfmon                | C:\Windows\system32\ctfmon.exe | HKU...\Run | DESKTOP-038SI6V\程环宇
electron.app.NetdiskFs-UI | D:\NetdiskFs\NetdiskFs-UI.exe | HKU...\Run | DESKTOP-038SI6V\程环宇
RiotClient            | C:\Riot Games\Riot Client\RiotClientServices.exe --launch-background-mode | HKU...\Run | DESKTOP-038SI6V\程环宇
GameViewer             | "C:\Program Files\Netease\GameViewer\GameViewer.exe" --auto-run | HKU...\Run | DESKTOP-038SI6V\程环宇
QQMusic                | "C:\Program Files (x86)\Tencent\QQMusic\QQMusic.exe" /background | HKU...\Run | DESKTOP-038SI6V\程环宇
SiteWindows            | "D:\CCSwitch\claude\site-windows-r2\发布\工程管理-v2.10-2026-08-14.exe" --background --db "D:\CCSwitch\claude\site-windows\data\console.db" | HKU...\Run | DESKTOP-038SI6V\程环宇
MicrosoftEdgeAutoLaunch_C0957D55D9262F1733661CC027A85B50 | "C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe" --no-startup-window --win-session-start | HKU...\Run | DESKTOP-038SI6V\程环宇
AdsPower              | C:\Program Files\AdsPower Global\AdsPower.exe | Common Startup | Public
SecurityHealth        | %windir%\system32\SecurityHealthSystray.exe | HKLM...\Run | Public
RtkAudUService        | "C:\Windows\System32\DriverStore\FileRepository\realtekservice.inf_amd64_31dd95d009763f70\RtkAudUService64.exe" -background | HKLM...\Run | Public
sysdiag               | "C:\Program Files\Huorong\Sysdiag\bin\hipstray.exe" | HKLM...\Run | Public
Everything             | "C:\Program Files\Everything\Everything.exe" -startup | HKLM...\Run | Public
Autodesk Access Service| "C:\Program Files\Autodesk\AdODIS\V1\Setup\AdskAccessService.exe" --autoLaunch | HKLM...\Run | Public
Autodesk Access        | "C:\Program Files\Autodesk\AdODIS\V1\Access\AdskAccessCore.exe" --minimizedUi --autoLaunch | HKLM...\Run | Public
Bentley License Service| C:\Program Files\Common Files\Bentley Shared\CONNECTION Client\LicService\Bentley.Licensing.Service.exe | HKLM...\Run | Public
AweSun                | "C:\Program Files\Oray\AweSun\AweSun.exe" --cmd=autorun | HKLM...\Run | Public
Riot Vanguard          | "C:\Program Files\Riot Vanguard\vgtray.exe" | HKLM...\Run | Public
```

以上 F4 首段为紧凑摘要；完整原始对象输出见随后“F4 原始输出补录”，其中保留了未省略的 Location。

### F5. Application 事件

```text
NO_MATCHING_APPLICATION_EVENTS
```

#### F4 原始输出补录

原命令为 Get-CimInstance Win32_StartupCommand | Select-Object Name,Command,Location,User；以下用 Format-List -Width 500 展开同一查询结果，保留完整的 Location，避免默认表格的省略号：

~~~text

Name     : 发送至 OneNote
Command  : 发送至 OneNote.lnk
Location : Startup
User     : DESKTOP-038SI6V\程环宇

Name     : OneDrive
Command  : "C:\Users\程环宇\AppData\Local\Microsoft\OneDrive\OneDrive.exe" /background
Location : HKU\S-1-5-21-4132925253-873484518-2861138376-1001\SOFTWARE\Microsoft\Windows\CurrentVersion\Run
User     : DESKTOP-038SI6V\程环宇

Name     : Weixin
Command  : "C:\Program Files\Tencent\Weixin\Weixin.exe" -autorun
Location : HKU\S-1-5-21-4132925253-873484518-2861138376-1001\SOFTWARE\Microsoft\Windows\CurrentVersion\Run
User     : DESKTOP-038SI6V\程环宇

Name     : quark
Command  : "C:\Program Files\Quark\quark.exe" --launch-from=loginitem
Location : HKU\S-1-5-21-4132925253-873484518-2861138376-1001\SOFTWARE\Microsoft\Windows\CurrentVersion\Run
User     : DESKTOP-038SI6V\程环宇

Name     : Wox
Command  : C:\Users\程环宇\AppData\Local\Wox\app-1.3.524\Wox.exe
Location : HKU\S-1-5-21-4132925253-873484518-2861138376-1001\SOFTWARE\Microsoft\Windows\CurrentVersion\Run
User     : DESKTOP-038SI6V\程环宇

Name     : QQNT
Command  : "C:\Program Files\Tencent\QQNT\QQ.exe" /background
Location : HKU\S-1-5-21-4132925253-873484518-2861138376-1001\SOFTWARE\Microsoft\Windows\CurrentVersion\Run
User     : DESKTOP-038SI6V\程环宇

Name     : 雅水移动
Command  : C:\Program Files (x86)\ydpt\ydpt.exe
Location : HKU\S-1-5-21-4132925253-873484518-2861138376-1001\SOFTWARE\Microsoft\Windows\CurrentVersion\Run
User     : DESKTOP-038SI6V\程环宇

Name     : BaiduYunDetect
Command  : "C:\Users\程环宇\AppData\Roaming\baidu\BaiduNetdisk\YunDetectService.exe"
Location : HKU\S-1-5-21-4132925253-873484518-2861138376-1001\SOFTWARE\Microsoft\Windows\CurrentVersion\Run
User     : DESKTOP-038SI6V\程环宇

Name     : BaiduYunGuanjia
Command  : "C:\Users\程环宇\AppData\Roaming\baidu\BaiduNetdisk\BaiduNetdisk.exe" AutoRun
Location : HKU\S-1-5-21-4132925253-873484518-2861138376-1001\SOFTWARE\Microsoft\Windows\CurrentVersion\Run
User     : DESKTOP-038SI6V\程环宇

Name     : MuMuPlayerService
Command  : C:\Program Files\Netease\MuMu Player 12\shell\MuMuPlayerService.exe
Location : HKU\S-1-5-21-4132925253-873484518-2861138376-1001\SOFTWARE\Microsoft\Windows\CurrentVersion\Run
User     : DESKTOP-038SI6V\程环宇

Name     : Feishu-dagtjt11
Command  : "C:\Users\程环宇\AppData\Local\DigitalSDIC\DigitalSDIC.exe"
Location : HKU\S-1-5-21-4132925253-873484518-2861138376-1001\SOFTWARE\Microsoft\Windows\CurrentVersion\Run
User     : DESKTOP-038SI6V\程环宇

Name     : ctfmon
Command  : C:\Windows\system32\ctfmon.exe
Location : HKU\S-1-5-21-4132925253-873484518-2861138376-1001\SOFTWARE\Microsoft\Windows\CurrentVersion\Run
User     : DESKTOP-038SI6V\程环宇

Name     : electron.app.NetdiskFs-UI
Command  : D:\NetdiskFs\NetdiskFs-UI.exe
Location : HKU\S-1-5-21-4132925253-873484518-2861138376-1001\SOFTWARE\Microsoft\Windows\CurrentVersion\Run
User     : DESKTOP-038SI6V\程环宇

Name     : RiotClient
Command  : C:\Riot Games\Riot Client\RiotClientServices.exe --launch-background-mode
Location : HKU\S-1-5-21-4132925253-873484518-2861138376-1001\SOFTWARE\Microsoft\Windows\CurrentVersion\Run
User     : DESKTOP-038SI6V\程环宇

Name     : GameViewer
Command  : "C:\Program Files\Netease\GameViewer\GameViewer.exe" --auto-run
Location : HKU\S-1-5-21-4132925253-873484518-2861138376-1001\SOFTWARE\Microsoft\Windows\CurrentVersion\Run
User     : DESKTOP-038SI6V\程环宇

Name     : QQMusic
Command  : "C:\Program Files (x86)\Tencent\QQMusic\QQMusic.exe" /background
Location : HKU\S-1-5-21-4132925253-873484518-2861138376-1001\SOFTWARE\Microsoft\Windows\CurrentVersion\Run
User     : DESKTOP-038SI6V\程环宇

Name     : SiteWindows
Command  : "D:\CCSwitch\claude\site-windows-r2\发布\工程管理-v2.10-2026-08-14.exe" --background --db "D:\CCSwitch\claude\site-windows\data\console.db"
Location : HKU\S-1-5-21-4132925253-873484518-2861138376-1001\SOFTWARE\Microsoft\Windows\CurrentVersion\Run
User     : DESKTOP-038SI6V\程环宇

Name     : MicrosoftEdgeAutoLaunch_C0957D55D9262F1733661CC027A85B50
Command  : "C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe" --no-startup-window --win-session-start
Location : HKU\S-1-5-21-4132925253-873484518-2861138376-1001\SOFTWARE\Microsoft\Windows\CurrentVersion\Run
User     : DESKTOP-038SI6V\程环宇

Name     : AdsPower
Command  : C:\Program Files\AdsPower Global\AdsPower.exe 
Location : Common Startup
User     : Public

Name     : SecurityHealth
Command  : %windir%\system32\SecurityHealthSystray.exe
Location : HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Run
User     : Public

Name     : RtkAudUService
Command  : "C:\Windows\System32\DriverStore\FileRepository\realtekservice.inf_amd64_31dd95d009763f70\RtkAudUService64.exe" -background
Location : HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Run
User     : Public

Name     : sysdiag
Command  : "C:\Program Files\Huorong\Sysdiag\bin\hipstray.exe"
Location : HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Run
User     : Public

Name     : Everything
Command  : "C:\Program Files\Everything\Everything.exe" -startup
Location : HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Run
User     : Public

Name     : Autodesk Access Service
Command  : "C:\Program Files\Autodesk\AdODIS\V1\Setup\AdskAccessService.exe" --autoLaunch
Location : HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Run
User     : Public

Name     : Autodesk Access
Command  : "C:\Program Files\Autodesk\AdODIS\V1\Access\AdskAccessCore.exe" --minimizedUi --autoLaunch
Location : HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Run
User     : Public

Name     : Bentley License Service
Command  : C:\Program Files\Common Files\Bentley Shared\CONNECTION Client\LicService\Bentley.Licensing.Service.exe
Location : HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Run
User     : Public

Name     : AweSun
Command  : "C:\Program Files\Oray\AweSun\AweSun.exe" --cmd=autorun
Location : HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Run
User     : Public

Name     : Riot Vanguard
Command  : "C:\Program Files\Riot Vanguard\vgtray.exe"
Location : HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Run
User     : Public
~~~

#### F3 原始输出补录

以下为按指令连续执行三条 Get-ItemProperty 的完整控制台输出（含 PowerShell 默认的换行折叠）：

~~~text

OneDrive                                                 : "C:\Users\程环宇\AppData\Local\Microsoft\OneDrive\OneDrive.e
                                                           xe" /background
Weixin                                                   : "C:\Program Files\Tencent\Weixin\Weixin.exe" -autorun
quark                                                    : "C:\Program Files\Quark\quark.exe" --launch-from=loginitem
Wox                                                      : C:\Users\程环宇\AppData\Local\Wox\app-1.3.524\Wox.exe
QQNT                                                     : "C:\Program Files\Tencent\QQNT\QQ.exe" /background
雅水移动                                                 : C:\Program Files (x86)\ydpt\ydpt.exe
BaiduYunDetect                                           : "C:\Users\程环宇\AppData\Roaming\baidu\BaiduNetdisk\YunDetec
                                                           tService.exe"
BaiduYunGuanjia                                          : "C:\Users\程环宇\AppData\Roaming\baidu\BaiduNetdisk\BaiduNet
                                                           disk.exe" AutoRun
MuMuPlayerService                                        : C:\Program Files\Netease\MuMu Player 12\shell\MuMuPlayerServ
                                                           ice.exe
Feishu-dagtjt11                                          : "C:\Users\程环宇\AppData\Local\DigitalSDIC\DigitalSDIC.exe"
ctfmon                                                   : C:\Windows\system32\ctfmon.exe
electron.app.NetdiskFs-UI                                : D:\NetdiskFs\NetdiskFs-UI.exe
RiotClient                                               : C:\Riot Games\Riot Client\RiotClientServices.exe --launch-ba
                                                           ckground-mode
GameViewer                                               : "C:\Program Files\Netease\GameViewer\GameViewer.exe" --auto-
                                                           run
QQMusic                                                  : "C:\Program Files (x86)\Tencent\QQMusic\QQMusic.exe" /backgr
                                                           ound
SiteWindows                                              : "D:\CCSwitch\claude\site-windows-r2\发布\工程管理-v2.10-2026
                                                           -08-14.exe" --background --db "D:\CCSwitch\claude\site-windo
                                                           ws\data\console.db"
MicrosoftEdgeAutoLaunch_C0957D55D9262F1733661CC027A85B50 : "C:\Program Files (x86)\Microsoft\Edge\Application\msedge.ex
                                                           e" --no-startup-window --win-session-start
PSPath                                                   : Microsoft.PowerShell.Core\Registry::HKEY_CURRENT_USER\Softwa
                                                           re\Microsoft\Windows\CurrentVersion\Run
PSParentPath                                             : Microsoft.PowerShell.Core\Registry::HKEY_CURRENT_USER\Softwa
                                                           re\Microsoft\Windows\CurrentVersion
PSChildName                                              : Run
PSDrive                                                  : HKCU
PSProvider                                               : Microsoft.PowerShell.Core

SecurityHealth          : C:\Windows\system32\SecurityHealthSystray.exe
RtkAudUService          : "C:\Windows\System32\DriverStore\FileRepository\realtekservice.inf_amd64_31dd95d009763f70\Rtk
                          AudUService64.exe" -background
sysdiag                 : "C:\Program Files\Huorong\Sysdiag\bin\hipstray.exe"
Everything              : "C:\Program Files\Everything\Everything.exe" -startup
Autodesk Access Service : "C:\Program Files\Autodesk\AdODIS\V1\Setup\AdskAccessService.exe" --autoLaunch
Autodesk Access         : "C:\Program Files\Autodesk\AdODIS\V1\Access\AdskAccessCore.exe" --minimizedUi --autoLaunch
Bentley License Service : C:\Program Files\Common Files\Bentley Shared\CONNECTION Client\LicService\Bentley.Licensing.S
                          ervice.exe
AweSun                  : "C:\Program Files\Oray\AweSun\AweSun.exe" --cmd=autorun
Riot Vanguard           : "C:\Program Files\Riot Vanguard\vgtray.exe"
PSPath                  : Microsoft.PowerShell.Core\Registry::HKEY_LOCAL_MACHINE\Software\Microsoft\Windows\CurrentVers
                          ion\Run
PSParentPath            : Microsoft.PowerShell.Core\Registry::HKEY_LOCAL_MACHINE\Software\Microsoft\Windows\CurrentVers
                          ion
PSChildName             : Run
PSDrive                 : HKLM
PSProvider              : Microsoft.PowerShell.Core

Delete Cached Update Binary            : C:\Windows\system32\cmd.exe /q /c del /q "C:\Users\程环宇\AppData\Local\Micros
                                         oft\OneDrive\Update\OneDriveSetup.exe"
Delete Cached Standalone Update Binary : C:\Windows\system32\cmd.exe /q /c del /q "C:\Users\程环宇\AppData\Local\Microsoft\OneDrive\StandaloneUpdater\OneDriveSetup.exe"
Uninstall 26.134.0713.0004             : C:\Windows\system32\cmd.exe /q /c rmdir /s /q "C:\Users\程环宇\AppData\Local\M
                                         icrosoft\OneDrive\26.134.0713.0004"
Uninstall 26.134.0713.0007             : C:\Windows\system32\cmd.exe /q /c rmdir /s /q "C:\Users\程环宇\AppData\Local\M
                                         icrosoft\OneDrive\26.134.0713.0007"
PSPath                                 : Microsoft.PowerShell.Core\Registry::HKEY_CURRENT_USER\Software\Microsoft\Windo
                                         ws\CurrentVersion\RunOnce
PSParentPath                           : Microsoft.PowerShell.Core\Registry::HKEY_CURRENT_USER\Software\Microsoft\Windo
                                         ws\CurrentVersion
PSChildName                            : RunOnce
PSDrive                                : HKCU
PSProvider                             : Microsoft.PowerShell.Core
~~~

## 结论与边界

1. 计划任务、Startup 文件夹和 Application 事件没有命中工程管理写者。
2. `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` 存在明确的 `SiteWindows` 自启动项，命令为发布目录的 `工程管理-v2.10-2026-08-14.exe --background --db ...\data\console.db`；`Win32_StartupCommand` 复核得到同一项。这是当前最强写者线索。
3. 未对任务计划、启动项或注册表做任何删除、禁用或修改；等待设计方拍板。
4. 本次只完成 GATE 1-B 取证，不进入 GATE 2。

GATE 1-B 取证完成,等待设计方判定写者与基线
