# probe-guard.ps1 -- 探针安全自动闸（B7-FIX 事故的机器化版本）
#
#   .\probe-guard.ps1 -Mode Env      -ProbeDb <路径> -SyncConfig <路径>   # 启动探针【之前】校验隔离参数
#   .\probe-guard.ps1 -Mode Baseline -Tag <标签>              # 跑探针【之前】记基线
#   .\probe-guard.ps1 -Mode Check    -Tag <标签>              # 跑探针【之后】对拍；有污染 exit 1
#
# 生产库会被生产进程自己改（每 2 分钟同步），所以 SHA 变化不是罪证。
# 本闸只抓语义污染：新增闭环 / 非生产来源的 edit_log / 生产进程被弄死 / 注册表被写。
# 本文件必须以 UTF-8 with BOM 保存，否则 Windows PowerShell 5.1 按 ANSI 读会乱码。
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('Baseline', 'Check', 'Env')][string]$Mode,
    [string]$Tag = 'default',
    [string]$ProbeDb,
    [string]$SyncConfig
)

$ErrorActionPreference = 'Stop'
$ProdDb   = 'D:\CCSwitch\claude\site-windows\data\console.db'
$ProdName = '工程管理-v*'
$RegKey   = 'HKCU:\Software\SiteWindows'
$AllowedSources = @('win', 'win-sync', 'win-ingest')
$GateDir   = Split-Path -Parent $MyInvocation.MyCommand.Path
$StateDir  = Join-Path $GateDir 'state'
$StateFile = Join-Path $StateDir "baseline-$Tag.json"
$TmpDir    = Join-Path $GateDir 'tmp'

function Fail($msg) { Write-Host "[probe-guard] 拒绝: $msg" -ForegroundColor Red; exit 1 }
function Ok($msg)   { Write-Host "[probe-guard] OK  $msg" -ForegroundColor Green }

# ---------- Env: 启动前校验隔离参数 ----------
if ($Mode -eq 'Env') {
    if (-not $ProbeDb)  { Fail '缺 -ProbeDb' }
    if (-not $SyncConfig) { Fail '缺 -SyncConfig' }
    if ($ProbeDb -notmatch '\\work\\') { Fail "探针库路径不含 \work\ : $ProbeDb" }
    if ($ProbeDb -ieq $ProdDb)         { Fail '探针库路径等于生产库' }
    if (-not (Test-Path $ProbeDb))     { Fail "探针库不存在: $ProbeDb" }
    $dbFull   = (Resolve-Path $ProbeDb).Path
    $prodFull = (Resolve-Path $ProdDb).Path
    if ($dbFull -ieq $prodFull)   { Fail '探针库解析后等于生产库' }
    if (-not (Test-Path $SyncConfig))    { Fail "同步配置不存在: $SyncConfig" }
    if ((Get-Content $SyncConfig -Raw -Encoding UTF8) -match 'webdav') { Fail "同步配置含 webdav 段（会连真云盘）: $SyncConfig" }
    if ($env:SITE_WINDOWS_DB -and $env:SITE_WINDOWS_DB -ine $ProbeDb) { Fail '环境变量 SITE_WINDOWS_DB 与 -ProbeDb 不一致' }
    # WebView2 用户数据目录不受 SITE_WINDOWS_INSTANCE 隔离，多实例抢同一个会以
    # COMException 0x8007139F 崩在 CreateCoreWebView2CompositionControllerAsync（2026-08-16 实测）。
    # 用官方环境变量 WEBVIEW2_USER_DATA_FOLDER 按实例分开，无需改产品代码。
    if ($env:SITE_WINDOWS_INSTANCE -and -not $env:WEBVIEW2_USER_DATA_FOLDER) {
        Fail "已设 SITE_WINDOWS_INSTANCE 但未设 WEBVIEW2_USER_DATA_FOLDER；请设为 work\<instance>\webview2 后重试（多实例共用会崩 WebView2）"
    }
    if (-not $env:SITE_WINDOWS_INSTANCE) {
        Write-Host '[probe-guard] 注意: 未设 SITE_WINDOWS_INSTANCE（CR-092 尚未落地则忽略）' -ForegroundColor Yellow
    }
    Ok "隔离参数通过 db=$ProbeDb cfg=$SyncConfig instance=$($env:SITE_WINDOWS_INSTANCE)"
    exit 0
}

# ---------- 取生产快照（只读: 复制后查副本，绝不用 SQLite 打开生产文件） ----------
function Get-ProdSnapshot {
    New-Item -ItemType Directory -Force $TmpDir | Out-Null
    $copy = Join-Path $TmpDir "prod-$Tag-$Mode.db"
    foreach ($suffix in @('', '-wal', '-shm')) {
        $src = "$ProdDb$suffix"
        if (Test-Path $src) { Copy-Item $src "$copy$suffix" -Force }
    }
    $file = Get-Item $ProdDb
    $json = & python (Join-Path $GateDir '_prodquery.py') $copy
    if ($LASTEXITCODE -ne 0) { Fail '生产副本查询失败' }
    $data = $json | ConvertFrom-Json

    $pids = @(Get-Process -Name $ProdName -ErrorAction SilentlyContinue | ForEach-Object { $_.Id })
    $reg = @{}
    if (Test-Path $RegKey) {
        foreach ($prop in (Get-ItemProperty $RegKey).PSObject.Properties) {
            if ($prop.Name -notlike 'PS*') { $reg[$prop.Name] = "$($prop.Value)" }
        }
    }

    return [pscustomobject]@{
        at           = (Get-Date).ToString('o')
        sha          = (Get-FileHash $ProdDb -Algorithm SHA256).Hash
        mtime        = $file.LastWriteTime.ToString('o')
        size         = $file.Length
        items        = $data.items
        closedIds    = @($data.closedIds | Where-Object { $null -ne $_ })
        maxEditLogId = $data.maxEditLogId
        pids         = $pids
        registry     = $reg
        copyPath     = $copy
    }
}

$snap = Get-ProdSnapshot

# ---------- Baseline ----------
if ($Mode -eq 'Baseline') {
    New-Item -ItemType Directory -Force $StateDir | Out-Null
    $snap | ConvertTo-Json -Depth 6 | Set-Content $StateFile -Encoding UTF8
    if ($snap.pids.Count -eq 0) {
        Write-Host '[probe-guard] 警告: 基线时没有任何生产进程在跑（正常情况下它 24h 常驻）。' -ForegroundColor Yellow
        Write-Host '[probe-guard]       这意味着手机同步当前是停的，且本次 Check 无法断言“生产进程未被弄死”。' -ForegroundColor Yellow
        Write-Host '[probe-guard]       先向设计方确认是有意关停，再继续。' -ForegroundColor Yellow
    }
    $shaHead = $snap.sha.Substring(0, 8)
    Ok "基线已记 tag=$Tag items=$($snap.items) 闭环=$($snap.closedIds.Count) maxEditLog=$($snap.maxEditLogId) PID=$($snap.pids -join ',') SHA=$shaHead"
    exit 0
}

# ---------- Check ----------
if (-not (Test-Path $StateFile)) { Fail "没有基线 tag=$Tag ; 跑探针前必须先 -Mode Baseline" }
$base = Get-Content $StateFile -Raw -Encoding UTF8 | ConvertFrom-Json
$violations = @()

# 1) 生产进程不许被弄死
foreach ($procId in @($base.pids)) {
    if (-not (Get-Process -Id $procId -ErrorAction SilentlyContinue)) {
        $violations += "生产进程 PID $procId 已不在（基线时存在）"
    }
}

# 2) 不许出现新的闭环
$baseClosed = @($base.closedIds)
$newClosed = @($snap.closedIds | Where-Object { $_ -notin $baseClosed })
if ($newClosed.Count -gt 0) {
    $violations += "生产库新增闭环 $($newClosed.Count) 条: $($newClosed -join ', ')"
}

# 3) 基线之后的 edit_log 只允许生产自身来源
$sinceJson = & python (Join-Path $GateDir '_prodsince.py') $snap.copyPath $base.maxEditLogId
if ($LASTEXITCODE -ne 0) { Fail '生产副本增量查询失败' }
$sinceRaw = ($sinceJson -join '').Trim()
$since = @()
if ($sinceRaw -and $sinceRaw -ne '[]') { $since = @($sinceRaw | ConvertFrom-Json) }
$bad = @($since | Where-Object { $AllowedSources -notcontains $_.source })
if ($bad.Count -gt 0) {
    $parts = @()
    foreach ($row in ($bad | Select-Object -First 5)) {
        $parts += "#$($row.id) source=$($row.source) op=$($row.op) item=$($row.itemId)"
    }
    $violations += "生产 edit_log 出现非生产来源 $($bad.Count) 行: $($parts -join ' | ')"
}

# 4) 注册表不许被写
$baseRegNames = @($base.registry.PSObject.Properties.Name)
foreach ($name in $baseRegNames) {
    if ($snap.registry[$name] -ne $base.registry.$name) {
        $violations += "注册表 $RegKey\$name 被改（基线 '$($base.registry.$name)' 现 '$($snap.registry[$name])'）"
    }
}
foreach ($name in @($snap.registry.Keys)) {
    if ($baseRegNames -notcontains $name) { $violations += "注册表 $RegKey\$name 是新增值" }
}

# ---------- 判决 ----------
$baseShaHead = $base.sha.Substring(0, 8)
$snapShaHead = $snap.sha.Substring(0, 8)
Write-Host ""
Write-Host "生产快照对比 tag=$Tag"
Write-Host "  items      $($base.items) -> $($snap.items)"
Write-Host "  闭环条数   $($baseClosed.Count) -> $($snap.closedIds.Count)"
Write-Host "  edit_log   max #$($base.maxEditLogId) -> #$($snap.maxEditLogId) 新增 $($since.Count) 行"
foreach ($grp in ($since | Group-Object source)) {
    Write-Host "               来源 $($grp.Name): $($grp.Count) 行"
}
Write-Host "  SHA        $baseShaHead -> $snapShaHead （生产自身在写属正常）"
Write-Host "  PID        $($base.pids -join ',') -> $($snap.pids -join ',')"
Write-Host ""

if ($violations.Count -gt 0) {
    foreach ($v in $violations) { Write-Host "  [X] $v" -ForegroundColor Red }
    Fail "生产被污染，共 $($violations.Count) 项。立即停手，不要再动任何东西，把本输出原样交给设计方。"
}
$pidClaim = if (@($base.pids).Count -gt 0) { '进程存活' } else { '进程项不适用（基线时无生产进程）' }
Ok "生产零污染: 无新增闭环、无非生产来源写入、$pidClaim、注册表未改。"
exit 0
