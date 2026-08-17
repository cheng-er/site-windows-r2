# desktop-smoke.ps1 —— 桌面点击路径烟测（v3.3 卡死后新增的验证能力）
#
# 为什么要有它：探针历来在浏览器里点，而浏览器电路是跨线程、天然 BeginInvoke；
# 桌面点 WebView 内按钮是同线程。两条分支行为不同，v3.3 的致命卡死就死在桌面这条，
# 浏览器探针全绿。本脚本专门驱动**桌面 WebView**，补上这个盲区。
#
#   .\desktop-smoke.ps1 -Exe <exe路径> -Tag <标签> [-Port 9501]
#
# 判据：开抽屉 -> 点「编辑」-> 弹窗必须渲染出来，且 CDP 必须仍能响应。
#       卡死时 Runtime.evaluate 会超时（渲染器被 PushFrame 卡在事件派发里），这就是探针信号。
#
# 隔离（§0）：SITE_WINDOWS_INSTANCE + WEBVIEW2_USER_DATA_FOLDER + 库副本 +
#            **不含 webdav 段**的假 config.json（探针绝不连真云盘）。
# 坑（2026-08-17 实测）：缺 <库父目录>\app\config.json 时工作台永远停在「正在载入…」，
#                        界面全空，任何点击判据都无从谈起——这一步不能省。
param(
    [Parameter(Mandatory)][string]$Exe,
    [Parameter(Mandatory)][string]$Tag,
    [int]$Port = 9501,
    [string]$ProdDb = 'D:\CCSwitch\claude\site-windows\data\console.db',
    [int]$BootSeconds = 22
)
$ErrorActionPreference = 'Stop'
try { [Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false) } catch { }

$root = Join-Path $env:TEMP "sw-desktop-smoke\$Tag"
Remove-Item $root -Recurse -Force -ErrorAction SilentlyContinue
New-Item -ItemType Directory "$root\db", "$root\app", "$root\wv" -Force | Out-Null
Copy-Item $ProdDb "$root\db\probe.db" -Force
# 必须无 BOM：PS 5.1 的 Out-File -Encoding utf8 会写 BOM，应用解析 JSON 会失败，
# 症状与"没有 config.json"完全一样（工作台永远「正在载入…」）。2026-08-17 踩过。
[IO.File]::WriteAllText(
    "$root\app\config.json",
    '{ "vault_dir": "", "site_record_dir": "records", "data_dir": ".", "port": 0, "listen_host": "127.0.0.1" }',
    [System.Text.UTF8Encoding]::new($false))

$prodBefore = (Get-FileHash $ProdDb -Algorithm SHA256).Hash
$env:SITE_WINDOWS_INSTANCE = "sm$Tag"
$env:WEBVIEW2_USER_DATA_FOLDER = "$root\wv"
$env:WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS = "--remote-debugging-port=$Port"

Write-Host "[$Tag] 启动 $(Split-Path $Exe -Leaf)"
$proc = Start-Process $Exe -ArgumentList @('--db', "$root\db\probe.db") -PassThru
Start-Sleep -Seconds $BootSeconds

# 窗口必须显示并置前：WebView2 在从未激活的窗口里不产出渲染，界面判据会全空。
$u = @'
[DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
[DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int c);
'@
$U = @(Add-Type -MemberDefinition $u -Name Act -Namespace Sm -PassThru) |
     Where-Object { $_.Name -eq 'Act' } | Select-Object -First 1
$hwnd = (Get-Process -Id $proc.Id).MainWindowHandle
if ($hwnd -ne [IntPtr]::Zero) {
    $U::ShowWindow($hwnd, 9) | Out-Null
    $U::SetForegroundWindow($hwnd) | Out-Null
    Start-Sleep -Seconds 4
}

$ws = $null
$verdict = @{}
function Finish([string]$why) {
    if ($ws) { try { $ws.Dispose() } catch { } }
    Get-Process -Id $proc.Id -ErrorAction SilentlyContinue | Stop-Process -Force
    Start-Sleep -Seconds 1
    $prodAfter = (Get-FileHash $ProdDb -Algorithm SHA256).Hash
    Write-Host ""
    Write-Host "判据                     结果"
    Write-Host "--                     --"
    foreach ($k in $verdict.Keys) { "{0,-22} {1}" -f $k, $verdict[$k] | Write-Host }
    "{0,-22} {1}" -f '生产库未被碰', $(if ($prodBefore -eq $prodAfter) { 'PASS' } else { 'FAIL' }) | Write-Host
    Write-Host ""
    Write-Host "[$Tag] $why"
    if ($verdict.Values -contains 'FAIL' -or $prodBefore -ne $prodAfter) { exit 1 }
    exit 0
}

$pg = $null
for ($i = 0; $i -lt 15; $i++) {
    try {
        $pg = (Invoke-RestMethod "http://127.0.0.1:$Port/json/list" -TimeoutSec 3) |
              Where-Object { $_.type -eq 'page' } | Select-Object -First 1
        if ($pg) { break }
    } catch { }
    Start-Sleep -Seconds 2
}
if (-not $pg) { $verdict['CDP 可连'] = 'FAIL'; Finish '拿不到 CDP 页面目标' }
$verdict['CDP 可连'] = 'PASS'

$ws = [System.Net.WebSockets.ClientWebSocket]::new()
$ws.ConnectAsync([Uri]$pg.webSocketDebuggerUrl, [Threading.CancellationToken]::None).Wait(10000) | Out-Null
$script:mid = 0

function Eval([string]$js, [int]$timeoutMs = 8000) {
    $script:mid++
    $body = @{ id = $script:mid; method = 'Runtime.evaluate'
               params = @{ expression = $js; returnByValue = $true } } | ConvertTo-Json -Depth 8 -Compress
    $b = [Text.Encoding]::UTF8.GetBytes($body)
    $ws.SendAsync([ArraySegment[byte]]::new($b), 'Text', $true, [Threading.CancellationToken]::None).Wait(5000) | Out-Null
    $sw = [Diagnostics.Stopwatch]::StartNew()
    while ($sw.ElapsedMilliseconds -lt $timeoutMs) {
        $rcv = [byte[]]::new(1048576)
        $t = $ws.ReceiveAsync([ArraySegment[byte]]::new($rcv), [Threading.CancellationToken]::None)
        if (-not $t.Wait([int]($timeoutMs - $sw.ElapsedMilliseconds))) { return '<TIMEOUT>' }
        try { $o = [Text.Encoding]::UTF8.GetString($rcv, 0, $t.Result.Count) | ConvertFrom-Json } catch { continue }
        if ($o.id -eq $script:mid) { return [string]$o.result.result.value }
    }
    return '<TIMEOUT>'
}

# 1. 界面必须真的渲染出数据（缺 config.json 时这里就会挂，早失败早知道）
$tiles = Eval "document.querySelectorAll('.tile').length"
Write-Host "[$Tag] 瓦片数 = $tiles"
$verdict['界面渲染'] = $(if ([int]($tiles -as [int]) -ge 1) { 'PASS' } else { 'FAIL' })
if ($verdict['界面渲染'] -eq 'FAIL') { Finish '界面没渲染出数据，后续判据无意义（检查 <库父目录>\app\config.json）' }

# 2. 关键一击：点页面内的「推迟」。它走同步桥 ShowModal -> PushFrame，
#    正是 v3.3 卡死的那条路（抽屉「编辑」同理，推迟胜在页面上就有、不用先开抽屉）。
$hasBtn = Eval "Array.from(document.querySelectorAll('button')).some(function(b){return b.innerText.trim()==='推迟';})"
if ($hasBtn -ne 'True') { $verdict['有页内动作钮'] = 'FAIL'; Finish '工作台上没有「推迟」按钮，判据无从谈起' }
$verdict['有页内动作钮'] = 'PASS'

Write-Host "[$Tag] === 点「推迟」（v3.3 的卡死点）==="
$click = Eval "(function(){var b=Array.from(document.querySelectorAll('button')).filter(function(x){return x.innerText.trim()==='推迟';})[0]; b.click(); return 'clicked';})()" 6000
Write-Host "[$Tag] 点击返回 = $click"
Start-Sleep -Seconds 4

# 3. 渲染器是否还活着。卡死时 Runtime.evaluate 必超时——这就是探针信号。
$alive = Eval "document.querySelectorAll('button').length" 8000
$verdict['点击后渲染器存活'] = $(if ($alive -ne '<TIMEOUT>' -and $alive -ne '') { 'PASS' } else { 'FAIL' })
Write-Host "[$Tag] 点击后按钮数 = $alive"

# 4. 弹窗必须真的渲染出来（v3.3 的病根就是它永远画不出来）
$dlg = Eval "(function(){var d=document.querySelector('.dlg,.dialog,[class*=dlg]'); return d? d.innerText.slice(0,40).replace(/\n/g,' ') : '';})()" 8000
Write-Host "[$Tag] 弹窗文本 = [$dlg]"
$verdict['弹窗已渲染'] = $(if ($dlg -ne '' -and $dlg -ne '<TIMEOUT>') { 'PASS' } else { 'FAIL' })

# 5. 必须关得掉 —— 证明 PushFrame 正常退出，而不是"画出来了但出不去"
Eval "(function(){var b=Array.from(document.querySelectorAll('button')).filter(function(x){return x.innerText.trim()==='×';})[0]; if(b) b.click(); return 'x';})()" 6000 | Out-Null
Start-Sleep -Seconds 3
$gone = Eval "(function(){return document.querySelector('.dlg,[class*=dlg]') ? 'STILL' : 'GONE';})()" 8000
Write-Host "[$Tag] 关闭后 = $gone"
$verdict['弹窗可关闭'] = $(if ($gone -eq 'GONE') { 'PASS' } else { 'FAIL' })

# 6. 进程仍响应
$pr = Get-Process -Id $proc.Id -ErrorAction SilentlyContinue
$verdict['进程仍响应'] = $(if ($pr -and $pr.Responding) { 'PASS' } else { 'FAIL' })

Finish '完成'
