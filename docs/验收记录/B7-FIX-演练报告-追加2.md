# CR-B7-FIX GATE 1-C 追加取证报告

> 范围：GATE 1-C 追加取证；不进入 GATE 2。
>
> 铁律核对：未启动任何工程管理进程；未写线上库；未删除任何 .db、.db-wal、.db-shm 或证据文件；未修改注册表、任务计划或启动项；未执行 kill、push、amend。

## Step 1 · 稳健找进程

按命令行和可执行路径两种方式查询。两条查询均无输出，因此没有 PID、路径、命令行或启动时间可报告；未执行 kill。

### 命令 1

~~~powershell
Get-CimInstance Win32_Process | Where-Object { $_.CommandLine -match 'console\.db' -or $_.ExecutablePath -match 'CCSwitch\\claude|工程管理|SiteWindows' } | Select-Object ProcessId,Name,ExecutablePath,CommandLine,CreationDate | Format-List
~~~

### 原始输出

~~~text
（无输出）
~~~

### 命令 2

~~~powershell
Get-Process | Where-Object { $_.Path -match 'CCSwitch\\claude|工程管理|SiteWindows' } | Select-Object Id,ProcessName,Path,StartTime | Format-List
~~~

### 原始输出

~~~text
（无输出）
~~~

## Step 2 · 自启目标是否存在

### 原始命令

~~~powershell
Test-Path "D:\CCSwitch\claude\site-windows-r2\发布\工程管理-v2.10-2026-08-14.exe"
Test-Path "D:\CCSwitch\claude\site-windows-r2\发布\历史版本\工程管理-v2.10-2026-08-14.exe"
Test-Path "D:\CCSwitch\claude\site-windows-r2\发布\工程管理-v3.1-2026-08-15.exe"
~~~

### 原始输出（按命令顺序）

~~~text
False
False
True
~~~

结论：v2.10 发布目标和历史版本目标不存在；v3.1 发布目标存在。此处只做存在性读取，没有启动任何目标。

## Step 3 · 清库静默窗口观测

观测对象：

- 线上库：D:\CCSwitch\claude\site-windows\data\console.db
- 自启值：HKCU:\Software\Microsoft\Windows\CurrentVersion\Run 的 SiteWindows

脚本只读取文件属性、SHA-256 和注册表值，按指令执行 Start-Sleep -Seconds 180，退出码为 0。

### 原始命令

~~~powershell
$consolePath = 'D:\CCSwitch\claude\site-windows\data\console.db'
$runPath = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
Write-Output '=== BEFORE ==='
Get-Item -LiteralPath $consolePath | Select-Object FullName,Length,LastWriteTime,LastWriteTimeUtc,Attributes
Get-FileHash -LiteralPath $consolePath -Algorithm SHA256 | Select-Object Path,Hash
Get-ItemProperty -LiteralPath $runPath | Select-Object SiteWindows
Write-Output '=== SLEEP 180 SECONDS ==='
Start-Sleep -Seconds 180
Write-Output '=== AFTER ==='
Get-Item -LiteralPath $consolePath | Select-Object FullName,Length,LastWriteTime,LastWriteTimeUtc,Attributes
Get-FileHash -LiteralPath $consolePath -Algorithm SHA256 | Select-Object Path,Hash
Get-ItemProperty -LiteralPath $runPath | Select-Object SiteWindows
~~~

### BEFORE 原始输出

~~~text
=== BEFORE ===
FullName         : D:\CCSwitch\claude\site-windows\data\console.db
Length           : 983040
LastWriteTime    : 2026/8/14 20:53:59
LastWriteTimeUtc : 2026/8/15 3:53:59
Attributes       : Archive
Path             : D:\CCSwitch\claude\site-windows\data\console.db
Hash             : EE435C8640747EF88BC3797C8DBB10798D7F506BFB70FBAC25B4E7CE30ED5448
SiteWindows      : "D:\CCSwitch\claude\site-windows-r2\发布\工程管理-v2.10-2026-08-14.exe" --background --db "D:\CCSwitch\claude\site-windows\data\console.db"
=== SLEEP 180 SECONDS ===
~~~

### AFTER 原始输出

~~~text
=== AFTER ===
FullName         : D:\CCSwitch\claude\site-windows\data\console.db
Length           : 983040
LastWriteTime    : 2026/8/14 20:53:59
LastWriteTimeUtc : 2026/8/15 3:53:59
Attributes       : Archive
Path             : D:\CCSwitch\claude\site-windows\data\console.db
Hash             : EE435C8640747EF88BC3797C8DBB10798D7F506BFB70FBAC25B4E7CE30ED5448
SiteWindows      : "D:\CCSwitch\claude\site-windows-r2\发布\工程管理-v2.10-2026-08-14.exe" --background --db "D:\CCSwitch\claude\site-windows\data\console.db"
~~~

### 前后比对

| 项目 | BEFORE | AFTER | 是否一致 |
|---|---|---|---|
| console.db Length | 983040 | 983040 | 是 |
| console.db LastWriteTime | 2026/8/14 20:53:59 | 2026/8/14 20:53:59 | 是 |
| console.db LastWriteTimeUtc | 2026/8/15 3:53:59 | 2026/8/15 3:53:59 | 是 |
| console.db SHA-256 | EE435C8640747EF88BC3797C8DBB10798D7F506BFB70FBAC25B4E7CE30ED5448 | EE435C8640747EF88BC3797C8DBB10798D7F506BFB70FBAC25B4E7CE30ED5448 | 是 |
| HKCU Run\SiteWindows | 指向 v2.10、--background、生产 console.db | 指向 v2.10、--background、生产 console.db | 是 |

结论：180 秒静默窗口内，console.db 的 mtime、长度、SHA-256 和 Run\SiteWindows 值均一致；本次未观察到后台活写者或自启值变动。该结论仅限本次观测窗口。

## Step 4 · 干净基线副本复核

### 原始命令

~~~powershell
Get-FileHash "D:\CCSwitch\claude\dbforensics\baseline.db" -Algorithm SHA256
Get-FileHash "D:\CCSwitch\claude\site-windows-r2\work\b7-fix\baseline.db" -Algorithm SHA256
~~~

### 原始输出

~~~text
Algorithm       Hash                                                                   Path
---------       ----                                                                   ----
SHA256          3A5802456621C6C8AFA7B167F036D704A79EECD9F104852323126A368EC7C319       D:\CCSwitch\claude\dbforensics\…
SHA256          3A5802456621C6C8AFA7B167F036D704A79EECD9F104852323126A368EC7C319       D:\CCSwitch\claude\site-windows…
~~~

完整对象路径：

| 文件 | SHA-256 | 是否以 3A580245 开头 |
|---|---|---|
| D:\CCSwitch\claude\dbforensics\baseline.db | 3A5802456621C6C8AFA7B167F036D704A79EECD9F104852323126A368EC7C319 | 是 |
| D:\CCSwitch\claude\site-windows-r2\work\b7-fix\baseline.db | 3A5802456621C6C8AFA7B167F036D704A79EECD9F104852323126A368EC7C319 | 是 |

结论：两份干净基线副本 SHA-256 完全相等，且均以 3A580245 开头；未修改或写入 dbforensics 或任一基线文件。

本次只完成 GATE 1-C 追加取证，未进入 GATE 2，未采取任何停机、禁用或删除措施。

GATE 1-C 取证完成,等待设计方判定停机方式
