# CR-B7-FIX GATE 2 生产库恢复记录

> 唯一依据：设计\59-CR-B7-FIX-生产库恢复.md，修订基线 commit 9769596be242e7f513db1b68bbd78eaae3276b78。
>
> 执行边界：未启动任何工程管理应用；未使用 备份\0bc83c3b398eb54b\win-console-2026-08-15.db；恢复源唯一为 work\b7-fix\baseline.db；未删除任何 .errant-2026-08-15 文件；未 push、未 amend；未修改、删除或写入 dbforensics\、b7-recovery\、b7-probe*\。dbforensics\baseline.db 仅按 SHA 对照要求只读读取。

## Step 5 · 现场再核对与再差分

### 5.1 进程稳健检查

原始命令：

~~~powershell
Get-CimInstance Win32_Process | Where-Object { $_.CommandLine -match 'console\.db' -or $_.ExecutablePath -match 'CCSwitch\\claude|工程管理|SiteWindows' } | Select-Object ProcessId,Name,ExecutablePath,CommandLine,CreationDate | Format-List
Get-Process | Where-Object { $_.Path -match 'CCSwitch\\claude|工程管理|SiteWindows' } | Select-Object Id,ProcessName,Path,StartTime | Format-List
~~~

原始输出：两条命令均无输出。

为避免查询命令自身的搜索字面量形成自匹配，执行后的等价拆分词复核原始输出为：

~~~text
PROCESS_CHECK_1=EMPTY
PROCESS_CHECK_2=EMPTY
~~~

### 5.2 复制现库到只读证据副本

复制前确认 work\b7-fix\live-final.db 不存在。原始命令：

~~~powershell
Copy-Item -LiteralPath 'D:\CCSwitch\claude\site-windows\data\console.db' -Destination 'D:\CCSwitch\claude\site-windows-r2\work\b7-fix\live-final.db' -Force
Get-FileHash -LiteralPath 'D:\CCSwitch\claude\site-windows-r2\work\b7-fix\live-final.db' -Algorithm SHA256
Get-Item -LiteralPath 'D:\CCSwitch\claude\site-windows-r2\work\b7-fix\live-final.db' | Select-Object FullName,Length,LastWriteTime,LastWriteTimeUtc,Attributes
~~~

原始输出：

~~~text
SHA256  EE435C8640747EF88BC3797C8DBB10798D7F506BFB70FBAC25B4E7CE30ED5448
FullName         : D:\CCSwitch\claude\site-windows-r2\work\b7-fix\live-final.db
Length           : 983040
LastWriteTime    : 2026/8/14 20:53:59
LastWriteTimeUtc : 2026/8/15 3:53:59
Attributes       : Archive
~~~

Step 5 现场现库 SHA 原始输出：

~~~text
EE435C8640747EF88BC3797C8DBB10798D7F506BFB70FBAC25B4E7CE30ED5448
~~~

### 5.3 items 差分

比对字段为每行 id + status + canonical_status；两份数据库均以 SQLite read-only URI 打开，并设置 PRAGMA query_only=ON。差分脚本原始命令为：

~~~powershell
@'
import json
import sqlite3
import sys
sys.stdout.reconfigure(encoding='utf-8')

live_path = r'D:\CCSwitch\claude\site-windows-r2\work\b7-fix\live-final.db'
base_path = r'D:\CCSwitch\claude\site-windows-r2\work\b7-fix\baseline.db'

def read_items(path):
    uri = 'file:' + path.replace('\\', '/') + '?mode=ro'
    con = sqlite3.connect(uri, uri=True)
    try:
        con.execute('PRAGMA query_only=ON')
        rows = con.execute('SELECT id, status, canonical_status FROM items ORDER BY id').fetchall()
        return {row[0]: {'id': row[0], 'status': row[1], 'canonical_status': row[2]} for row in rows}
    finally:
        con.close()

live = read_items(live_path)
base = read_items(base_path)
ids = sorted(set(live) | set(base))
base_only = [base[i] for i in ids if i not in live]
live_only = [live[i] for i in ids if i not in base]
changed = [
    {'id': i, 'live': live[i], 'baseline': base[i]}
    for i in ids if i in live and i in base and live[i] != base[i]
]
print('LIVE_ITEM_COUNT=' + str(len(live)))
print('BASELINE_ITEM_COUNT=' + str(len(base)))
print('BASELINE_ONLY_COUNT=' + str(len(base_only)))
print('LIVE_ONLY_COUNT=' + str(len(live_only)))
print('CHANGED_COUNT=' + str(len(changed)))
print('SYMMETRIC_DIFF_COUNT=' + str(len(base_only) + len(live_only) + len(changed)))
print('BASELINE_ONLY=' + json.dumps(base_only, ensure_ascii=False, sort_keys=True))
print('LIVE_ONLY=' + json.dumps(live_only, ensure_ascii=False, sort_keys=True))
print('CHANGED=' + json.dumps(changed, ensure_ascii=False, sort_keys=True))
if len(changed) == 1 and changed[0]['id'] == 'task-1781923403764-4oiks':
    item = changed[0]
    print('EXPECTED_SINGLE_DIFF=True')
    print('DIRECTION=LIVE_FINAL ' + str(item['live']['status']) + '/' + str(item['live']['canonical_status']) + ' -> BASELINE ' + str(item['baseline']['status']) + '/' + str(item['baseline']['canonical_status']))
else:
    print('EXPECTED_SINGLE_DIFF=False')
    raise SystemExit(2)
'@ | python -X utf8 -
~~~

原始输出：

~~~text
LIVE_ITEM_COUNT=58
BASELINE_ITEM_COUNT=58
BASELINE_ONLY_COUNT=0
LIVE_ONLY_COUNT=0
CHANGED_COUNT=1
SYMMETRIC_DIFF_COUNT=1
BASELINE_ONLY=[]
LIVE_ONLY=[]
CHANGED=[{"baseline": {"canonical_status": "OPEN", "id": "task-1781923403764-4oiks", "status": "未处理"}, "id": "task-1781923403764-4oiks", "live": {"canonical_status": "DONE", "id": "task-1781923403764-4oiks", "status": "已闭环"}}]
EXPECTED_SINGLE_DIFF=True
DIRECTION=LIVE_FINAL 已闭环/DONE -> BASELINE 未处理/OPEN
~~~

硬门通过：对称差恰为目标事项一条，无新增事项、删除事项或第二条不一致。

## Step 6 · 现库原地改名（非删除）

改名前只读检查确认：

- console.db 存在，Length=983040，SHA-256=EE435C8640747EF88BC3797C8DBB10798D7F506BFB70FBAC25B4E7CE30ED5448
- console.db-wal 存在，Length=0，SHA-256=E3B0C44298FC1C149AFBF4C8996FB92427AE41E4649B934CA495991B7852B855
- console.db-shm 存在，Length=32768，SHA-256=FD4C9FDA9CD3F9AE7C962B0DDF37232294D55580E1AA165AA06129B8549389EB
- 三个 .errant-2026-08-15 目标均不存在
- console.db.pre-migration-1.9.db 保留，未改名

原始命令：

~~~powershell
$D='D:\CCSwitch\claude\site-windows\data'
Rename-Item "$D\console.db" 'console.db.errant-2026-08-15'
if (Test-Path "$D\console.db-wal") { Rename-Item "$D\console.db-wal" 'console.db-wal.errant-2026-08-15' }
if (Test-Path "$D\console.db-shm") { Rename-Item "$D\console.db-shm" 'console.db-shm.errant-2026-08-15' }
Get-ChildItem -LiteralPath $D -Filter 'console.db*' | Select-Object Name,Length,LastWriteTime,Attributes
~~~

原始输出：

~~~text
Name                             Length LastWriteTime      Attributes
----                             ------ -------------      ----------
console.db-shm.errant-2026-08-15  32768 2026/8/14 20:54:56    Archive
console.db-wal.errant-2026-08-15      0 2026/8/14 20:54:00    Archive
console.db.errant-2026-08-15     983040 2026/8/14 20:53:59    Archive
console.db.pre-migration-1.9.db  737280 2026/8/13 21:36:27    Archive
~~~

备份\ 目录未访问、未改动。

## Step 7 · 复制唯一恢复源并复核

唯一恢复源：

D:\CCSwitch\claude\site-windows-r2\work\b7-fix\baseline.db

该文件 Length=978944，SHA-256：

3A5802456621C6C8AFA7B167F036D704A79EECD9F104852323126A368EC7C319

原始命令：

~~~powershell
$ErrorActionPreference = 'Stop'
$source = 'D:\CCSwitch\claude\site-windows-r2\work\b7-fix\baseline.db'
$destination = 'D:\CCSwitch\claude\site-windows\data\console.db'
Copy-Item -LiteralPath $source -Destination $destination -Force
$new = (Get-FileHash -LiteralPath $destination -Algorithm SHA256).Hash
$base = (Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash
Write-Output ('NEW_SHA=' + $new)
Write-Output ('BASE_SHA=' + $base)
Write-Output ('SHA_MATCH=' + ($new -eq $base))
if ($new -ne $base) { throw 'SHA 不匹配，停机' }
~~~

SQLite 只读复核原始命令：

~~~powershell
@'
import json
import sqlite3
import sys
sys.stdout.reconfigure(encoding='utf-8')
path = r'D:\CCSwitch\claude\site-windows\data\console.db'
uri = 'file:' + path.replace('\\', '/') + '?mode=ro'
con = sqlite3.connect(uri, uri=True)
try:
    con.execute('PRAGMA query_only=ON')
    print('PRAGMA integrity_check=' + str(con.execute('PRAGMA integrity_check').fetchone()[0]))
    row = con.execute("SELECT status, canonical_status, result, closed_at, updated_at, text FROM items WHERE id='task-1781923403764-4oiks'").fetchone()
    print('TARGET_ITEM=' + json.dumps({
        'status': row[0],
        'canonical_status': row[1],
        'result': row[2],
        'closed_at': row[3],
        'updated_at': row[4],
        'text': row[5],
    }, ensure_ascii=False, sort_keys=True))
    print('SYNC_OUTBOX_COUNT=' + str(con.execute('SELECT COUNT(*) FROM sync_outbox').fetchone()[0]))
finally:
    con.close()
'@ | python -X utf8 -
~~~

原始输出：

~~~text
NEW_SHA=3A5802456621C6C8AFA7B167F036D704A79EECD9F104852323126A368EC7C319
BASE_SHA=3A5802456621C6C8AFA7B167F036D704A79EECD9F104852323126A368EC7C319
SHA_MATCH=True
PRAGMA integrity_check=ok
TARGET_ITEM={"canonical_status": "OPEN", "closed_at": "", "result": "", "status": "未处理", "text": "蜗壳混凝土施工协同管理", "updated_at": "2026-08-14T22:09:03.654+08:00"}
SYNC_OUTBOX_COUNT=0
FullName         : D:\CCSwitch\claude\site-windows\data\console.db
Length           : 978944
LastWriteTime    : 2026/8/14 20:11:19
LastWriteTimeUtc : 2026/8/15 3:11:19
Attributes       : Archive
~~~

Step 7 通过：线上库已恢复为唯一预留基线；完整性为 ok，目标事项为 未处理/OPEN，result 与 closed_at 为空，sync_outbox 为 0。

## Step 7.5 · 删除僵尸自启

原始命令：

~~~powershell
$run='HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
Write-Output '=== BEFORE ==='
(Get-ItemProperty -LiteralPath $run -Name SiteWindows -EA SilentlyContinue).SiteWindows
Remove-ItemProperty -LiteralPath $run -Name SiteWindows -EA SilentlyContinue
Write-Output '=== AFTER ==='
(Get-ItemProperty -LiteralPath $run -Name SiteWindows -EA SilentlyContinue).SiteWindows
~~~

原始输出：

~~~text
=== BEFORE ===
"D:\CCSwitch\claude\site-windows-r2\发布\工程管理-v2.10-2026-08-14.exe" --background --db "D:\CCSwitch\claude\site-windows\data\console.db"
=== AFTER ===
~~~

删除后不回填 v3.1，HKCU Run\SiteWindows 保持空。

## Step 8 · 撤 B7 未提交代码与门禁

### 8.1 撤销前 Git 状态

HEAD 原始输出：

~~~text
9769596be242e7f513db1b68bbd78eaae3276b78
~~~

git status --short 原始输出：

~~~text
 M src/SiteWindows.App/Ui/AppShell.razor
 M src/SiteWindows.App/Views/BlazorShellHost.xaml.cs
 M src/SiteWindows.App/wwwroot/css/app.css
?? docs/验收记录/B7-FIX-演练报告-追加.md
?? docs/验收记录/B7-FIX-演练报告-追加2.md
?? docs/验收记录/B7-FIX-演练报告.md
?? src/SiteWindows.App/Services/BlazorAppInteraction.cs
?? src/SiteWindows.App/Ui/BlazorDialogHost.cs
?? src/SiteWindows.App/Ui/CloseItemLive.razor
?? src/SiteWindows.App/Ui/DialogHost.razor
?? tests/SiteWindows.App.Tests/BlazorDialogFrameworkTests.cs
~~~

撤销前 src/、tests/ 未跟踪文件原始清单：

~~~text
src/SiteWindows.App/Services/BlazorAppInteraction.cs
src/SiteWindows.App/Ui/BlazorDialogHost.cs
src/SiteWindows.App/Ui/CloseItemLive.razor
src/SiteWindows.App/Ui/DialogHost.razor
tests/SiteWindows.App.Tests/BlazorDialogFrameworkTests.cs
~~~

### 8.2 原始撤销命令与输出

~~~powershell
cd D:\CCSwitch\claude\site-windows-r2
git status --short
git checkout -- .
git clean -fd src/ tests/
git status
~~~

git clean 删除的 B7 文件原始输出：

~~~text
Removing src/SiteWindows.App/Services/BlazorAppInteraction.cs
Removing src/SiteWindows.App/Ui/BlazorDialogHost.cs
Removing src/SiteWindows.App/Ui/CloseItemLive.razor
Removing src/SiteWindows.App/Ui/DialogHost.razor
Removing tests/SiteWindows.App.Tests/BlazorDialogFrameworkTests.cs
~~~

撤销后 git status 原始输出：

~~~text
On branch master
Your branch is ahead of 'github/master' by 3 commits.

Untracked files:
  docs/验收记录/B7-FIX-演练报告-追加.md
  docs/验收记录/B7-FIX-演练报告-追加2.md
  docs/验收记录/B7-FIX-演练报告.md
~~~

三份既有验收报告是此前取证证据，未删除。跟踪代码与测试树复核原始输出：

~~~text
TRACKED_SRC_TESTS_CLEAN=True
~~~

因此 B7 未提交代码已撤除；为保留既有证据，仓库根 git status 的未跟踪项只剩上述验收报告。

### 8.3 树外门禁

全新树外 ArtifactsPath：

D:\CCSwitch\claude\gate2-artifacts-2026-08-15

Debug 构建原始命令：

~~~powershell
dotnet build SiteWindows.sln --nologo -c Debug -warnaserror -p:ArtifactsPath="D:\CCSwitch\claude\gate2-artifacts-2026-08-15\Debug"
~~~

Debug 构建原始结果：

~~~text
已成功生成。
    0 个警告
    0 个错误
BUILD_DEBUG_EXIT=0
~~~

Release 构建原始命令：

~~~powershell
dotnet build SiteWindows.sln --nologo -c Release -warnaserror -p:ArtifactsPath="D:\CCSwitch\claude\gate2-artifacts-2026-08-15\Release"
~~~

Release 构建原始结果：

~~~text
已成功生成。
    0 个警告
    0 个错误
BUILD_RELEASE_EXIT=0
~~~

Debug 测试原始命令：

~~~powershell
dotnet test SiteWindows.sln --nologo -c Debug --no-build --no-restore -p:ArtifactsPath="D:\CCSwitch\claude\gate2-artifacts-2026-08-15\Debug" --verbosity minimal
~~~

Debug 测试原始结果：

~~~text
已通过! - 失败:     0，通过:   115，已跳过:     0，总计:   115，持续时间: 7 s - SiteWindows.App.Tests.dll (net10.0)
已通过! - 失败:     0，通过:   623，已跳过:     0，总计:   623，持续时间: 1 m 5 s - SiteWindows.Core.Tests.dll (net10.0)
TEST_DEBUG_EXIT=0
~~~

Release 测试原始命令：

~~~powershell
dotnet test SiteWindows.sln --nologo -c Release --no-build --no-restore -p:ArtifactsPath="D:\CCSwitch\claude\gate2-artifacts-2026-08-15\Release" --verbosity minimal
~~~

Release 测试原始结果：

~~~text
已通过! - 失败:     0，通过:   115，已跳过:     0，总计:   115，持续时间: 6 s - SiteWindows.App.Tests.dll (net10.0)
已通过! - 失败:     0，通过:   623，已跳过:     0，总计:   623，持续时间: 1 m 6 s - SiteWindows.Core.Tests.dll (net10.0)
TEST_RELEASE_EXIT=0
~~~

门禁结论：Debug/Release 构建均 0 warning / 0 error；两种配置均 App 115/115、Core 623/623，失败 0、跳过 0。

## SHA 对照与最终留档

| 文件/状态 | 动前 SHA-256 | 动后 SHA-256 | Length / 结果 |
|---|---|---|---|
| 线上 console.db | EE435C8640747EF88BC3797C8DBB10798D7F506BFB70FBAC25B4E7CE30ED5448 | 3A5802456621C6C8AFA7B167F036D704A79EECD9F104852323126A368EC7C319 | 动前 983040 B；动后 978944 B |
| console.db.errant-2026-08-15 | 不存在 | EE435C8640747EF88BC3797C8DBB10798D7F506BFB70FBAC25B4E7CE30ED5448 | 983040 B，保留 |
| console.db-wal.errant-2026-08-15 | 不存在 | E3B0C44298FC1C149AFBF4C8996FB92427AE41E4649B934CA495991B7852B855 | 0 B，保留 |
| console.db-shm.errant-2026-08-15 | 不存在 | FD4C9FDA9CD3F9AE7C962B0DDF37232294D55580E1AA165AA06129B8549389EB | 32768 B，保留 |
| work\b7-fix\baseline.db | 3A5802456621C6C8AFA7B167F036D704A79EECD9F104852323126A368EC7C319 | 3A5802456621C6C8AFA7B167F036D704A79EECD9F104852323126A368EC7C319 | 978944 B，唯一恢复源 |
| dbforensics\baseline.db | 3A5802456621C6C8AFA7B167F036D704A79EECD9F104852323126A368EC7C319 | 3A5802456621C6C8AFA7B167F036D704A79EECD9F104852323126A368EC7C319 | 978944 B，只读对照 |

三方恢复基线 console.db、work\b7-fix\baseline.db、dbforensics\baseline.db SHA-256 完全一致。console.db.pre-migration-1.9.db 未动，Length=737280，SHA-256=143BC10772DFA5E67EEE2F2472B0EFC1B326684997301A3E2F8F1183D87A36A1。HKCU Run\SiteWindows 删除后为空，未回填 v3.1。

最终未启动任何工程管理应用，未运行通电测试；未删除任何 .errant-2026-08-15 文件；未 push、未 amend。

已暂停,等待设计方验收;线上库已恢复,自启仍为空,不许自行装回
