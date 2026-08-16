param(
    [Parameter(Position = 0)][string]$Mode,
    [Parameter(Position = 1)][string]$TestTarget
)
$ErrorActionPreference = "Stop"
function Fail([string]$m) { Write-Host "[FAIL] $m"; exit 1 }
function Step([string]$m) { Write-Host "[STEP] $m" }

$pkgRoot = $PSScriptRoot
$testMode = ($Mode -eq "test") -or ($Mode -eq "测试")
if ($testMode) {
    if ([string]::IsNullOrWhiteSpace($TestTarget)) { Fail "usage: install.bat test <target>" }
    $target = [IO.Path]::GetFullPath($TestTarget)
} else {
    if (-not [string]::IsNullOrWhiteSpace($Mode)) { Fail ("unknown arg: " + $Mode) }
    $target = "C:\工程管理"
}

$srcApp = Join-Path $pkgRoot "app"
$srcData = Join-Path $pkgRoot "data"
$srcCfg = Join-Path $srcApp "config.json"
if (-not (Test-Path -LiteralPath $srcCfg)) { Fail "missing app\config.json in package" }

# CR-A5R2 §三.1：exe 自动发现（不再硬编码版本）。0 个或 ≥2 个都必须 Fail，绝不"挑最新的"。
$exes = @(Get-ChildItem -LiteralPath $srcApp -Filter "工程管理-v*.exe" -File -ErrorAction SilentlyContinue)
if ($exes.Count -eq 0) { Fail "app\ 下没有找到 工程管理-v*.exe" }
if ($exes.Count -ge 2) {
    $found = ($exes | ForEach-Object { $_.Name }) -join ", "
    Fail ("app\ 下找到多个 工程管理-v*.exe（移交包只能有一个，需人工确认组装）: " + $found)
}
$exeName = $exes[0].Name
Step ("auto-discovered exe: " + $exeName)
$srcExe = Join-Path $srcApp $exeName
if (-not (Test-Path -LiteralPath $srcExe)) { Fail "missing exe in package" }

if (Test-Path -LiteralPath $target) {
    $bakName = (Split-Path $target -Leaf) + "-bak-" + (Get-Date -Format "yyyyMMdd-HHmmss")
    $parent = Split-Path $target -Parent
    if ([string]::IsNullOrWhiteSpace($parent)) { $parent = [IO.Path]::GetPathRoot($target) }
    $bak = Join-Path $parent $bakName
    Step ("target exists, rename to " + $bak)
    Rename-Item -LiteralPath $target -NewName $bakName
    if (Test-Path -LiteralPath $target) { Fail "old target still exists after rename" }
    if (-not (Test-Path -LiteralPath $bak)) { Fail "backup dir missing after rename" }
}

Step ("create " + $target)
New-Item -ItemType Directory -Force -Path (Join-Path $target "app") | Out-Null
New-Item -ItemType Directory -Force -Path (Join-Path $target "data") | Out-Null

Step "copy app"
& robocopy $srcApp (Join-Path $target "app") /E /COPY:DAT /DCOPY:DAT /R:1 /W:1 /NFL /NDL /NJH /NJS | Out-Null
if ($LASTEXITCODE -ge 8) { Fail ("robocopy app failed exit=" + $LASTEXITCODE) }

Step "copy data"
& robocopy $srcData (Join-Path $target "data") /E /COPY:DAT /DCOPY:DAT /R:1 /W:1 /NFL /NDL /NJH /NJS | Out-Null
if ($LASTEXITCODE -ge 8) { Fail ("robocopy data failed exit=" + $LASTEXITCODE) }

$dstExe = Join-Path $target ("app\" + $exeName)
$dstDb = Join-Path $target "data\console.db"
$dstCfg = Join-Path $target "app\config.json"
if (-not (Test-Path -LiteralPath $dstExe)) { Fail "exe missing after copy" }
if (-not (Test-Path -LiteralPath $dstCfg)) { Fail "config.json missing after copy" }
if (-not (Test-Path -LiteralPath $dstDb)) { Fail "data\console.db missing; put db in at handoff time" }

if ($testMode) {
    # CR-A5R2 §三.3：test 模式不再启动进程，只打印将要执行的命令行。
    Step "test mode: skip HKCU Run write and process start"
    $cmdLine = '"{0}" --background --db "{1}"' -f $dstExe, $dstDb
    Write-Host ("[TEST] would run: " + $cmdLine)
} else {
    $cmd = '"{0}" --background --db "{1}"' -f $dstExe, $dstDb
    Step "write HKCU Run\SiteWindows"
    $runPath = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run"
    Set-ItemProperty -Path $runPath -Name "SiteWindows" -Value $cmd -Type String
    $read = [string](Get-ItemProperty -Path $runPath).SiteWindows
    if ($read -ne $cmd) { Fail "Run readback mismatch" }
    if ($read -match "sync-config") { Fail "Run must not contain --sync-config" }
    Write-Host "[OK] Run readback match"

    Step ("start " + $exeName)
    # CR-A5R2 §三.2：进程检查用实际发现的 exe 基名，报错文案用实际版本（不再写死 v2.10）。
    $exeBase = [IO.Path]::GetFileNameWithoutExtension($exeName)
    $running = Get-CimInstance Win32_Process | Where-Object { $_.Name -like ($exeBase + "*") }
    if ($running) { Fail ($exeName + " already running pid=" + ($running.ProcessId -join ",")) }

    $p = Start-Process -FilePath $dstExe -ArgumentList @("--background", "--db", $dstDb) -PassThru
    if ($null -eq $p) { Fail "Start-Process failed" }
    Start-Sleep -Seconds 6
    if ($p.HasExited) { Fail ("process exited immediately code=" + $p.ExitCode) }
    Write-Host ("[OK] started pid=" + $p.Id)
}
Write-Host ("[OK] install done target=" + $target)
exit 0
