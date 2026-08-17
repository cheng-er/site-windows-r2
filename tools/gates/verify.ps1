# verify.ps1 -- 验收自动化：git 取证 + 改动面白名单 + 树外门禁，输出一张判据表。
#
#   .\verify.ps1 -Baseline <sha> -Allow <白名单文件> [-Head HEAD] [-Repo <仓库路径>] [-SkipGates]
#
# 实施方跑完把【表】贴进报告；设计方验收时用同一条命令复跑。全量原始输出落 work\verify\<戳>\。
# 白名单文件：每行一个 glob（相对仓库根，正斜杠），# 开头为注释。改动面出现白名单外的文件即 FAIL。
#
# 【硬规则】工作树不干净时**拒绝跑门禁**：在别人正在编辑的树上构建，读到的是写文件的中间状态，
#   结果无意义且会误导。设计方 2026-08-16 亲自踩过——撞上一个正在写入的测试文件，报了 210 个不存在的错。
# 本文件必须以 UTF-8 with BOM 保存，否则 Windows PowerShell 5.1 按 ANSI 读会乱码。
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Baseline,
    [Parameter(Mandatory)][string]$Allow,
    [string]$Head = 'HEAD',
    [string]$Repo = 'D:\CCSwitch\claude\site-windows-r2',
    [switch]$SkipGates
)

$ErrorActionPreference = 'Stop'
# CR-DOC1 实施方发现：默认 ANSI 代码页下 git 输出的中文路径会乱码，白名单匹配全部落空。
# 脚本自己锁定 UTF-8，不依赖调用者的 chcp。
try {
    [Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
    $OutputEncoding = [System.Text.UTF8Encoding]::new($false)
} catch { }
$script:rows = @()
$script:failCount = 0
function Row($name, $ok, $detail) {
    $script:rows += [pscustomobject]@{ 判据 = $name; 结果 = $(if ($ok) { 'PASS' } else { 'FAIL' }); 说明 = $detail }
    if (-not $ok) { $script:failCount++ }
}
function Info($name, $detail) {
    $script:rows += [pscustomobject]@{ 判据 = $name; 结果 = 'INFO'; 说明 = $detail }
}

Set-Location $Repo
$stamp = (git rev-parse --short HEAD) + '-' + (Get-Random -Maximum 9999)
$evid = Join-Path $Repo "work\verify\$stamp"
New-Item -ItemType Directory -Force $evid | Out-Null

# ---------- git 取证 ----------
$status = @(git -c core.quotepath=false status --porcelain)
$clean = $status.Count -eq 0
Row '工作树干净' $clean "$($status.Count) 个未提交条目"
$status | Set-Content (Join-Path $evid 'git-status.txt') -Encoding UTF8

$branch = (git rev-parse --abbrev-ref HEAD)
$upstream = (git rev-parse --abbrev-ref --symbolic-full-name '@{u}' 2>$null)
if ($upstream) {
    $counts = (git rev-list --left-right --count "$upstream...HEAD") -split '\s+'
    Info '推送状态' "ahead $($counts[1]) / behind $($counts[0]) / upstream $upstream"
} else {
    Info '推送状态' '无 upstream'
}

$range = @(git rev-list "$Baseline..$Head")
Info '提交范围' "$Baseline -> $Head，共 $($range.Count) 个提交"
git log --format='%h | %an | %s' "$Baseline..$Head" | Set-Content (Join-Path $evid 'git-log.txt') -Encoding UTF8

# amend 只看落在本轮范围内的提交，历史上无关的 amend 不算
$shortRange = @($range | ForEach-Object { $_.Substring(0, 7) })
$reflog = @(git reflog -60)
$reflog | Set-Content (Join-Path $evid 'git-reflog.txt') -Encoding UTF8
$amends = @($reflog | Where-Object {
    $_ -match 'commit \(amend\)' -and ($shortRange -contains ($_ -split '\s+')[0])
})
Row '本轮无 amend' ($amends.Count -eq 0) "范围内 amend 条目 $($amends.Count) 个"

# ---------- 改动面白名单 ----------
if (-not (Test-Path $Allow)) { throw "白名单文件不存在: $Allow" }
$patterns = @(Get-Content $Allow -Encoding UTF8 | ForEach-Object { $_.Trim() } |
    Where-Object { $_.Length -gt 0 -and -not $_.StartsWith('#') })
$changed = @(git -c core.quotepath=false diff --name-only $Baseline $Head)
$changed | Set-Content (Join-Path $evid 'changed-files.txt') -Encoding UTF8
$outside = @()
foreach ($f in $changed) {
    $hit = $false
    foreach ($p in $patterns) { if ($f -like $p) { $hit = $true; break } }
    if (-not $hit) { $outside += $f }
}
Row '改动面在白名单内' ($outside.Count -eq 0) "共 $($changed.Count) 文件，越界 $($outside.Count)"
if ($outside.Count -gt 0) {
    $outside | Set-Content (Join-Path $evid 'outside-allowlist.txt') -Encoding UTF8
    Write-Host '[verify] 越界文件:' -ForegroundColor Red
    $outside | ForEach-Object { Write-Host "    $_" -ForegroundColor Red }
}

# ---------- 树外门禁 ----------
if ($SkipGates) {
    Info '门禁' '按 -SkipGates 跳过'
} elseif (-not $clean) {
    Row '门禁可信' $false '工作树不干净，拒绝构建（半写文件会给出假结果）；请实施方先提交再跑'
} else {
    $art = Join-Path $env:TEMP "verify-art-$stamp"
    $prevEap = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    $buildOut = & dotnet build (Join-Path $Repo 'SiteWindows.sln') -c Release -warnaserror -p:ArtifactsPath=$art --nologo -v q
    $buildExit = $LASTEXITCODE
    $buildOut | Set-Content (Join-Path $evid 'build.txt') -Encoding UTF8
    $warn = ($buildOut | Select-String -Pattern '(\d+) 个警告' | Select-Object -First 1)
    $warnN = if ($warn) { [int]$warn.Matches[0].Groups[1].Value } else { -1 }
    Row 'Release -warnaserror' ($buildExit -eq 0 -and $warnN -eq 0) "exit=$buildExit 警告=$warnN"

    if ($buildExit -eq 0) {
        $testOut = & dotnet test (Join-Path $Repo 'SiteWindows.sln') -c Release --no-build -p:ArtifactsPath=$art --nologo -v q
        $testOut | Set-Content (Join-Path $evid 'test.txt') -Encoding UTF8
        foreach ($proj in @('Core', 'App')) {
            $line = $testOut | Select-String -Pattern "失败:\s*(\d+).*通过:\s*(\d+).*SiteWindows\.$proj\.Tests" | Select-Object -First 1
            if ($line) {
                $f0 = [int]$line.Matches[0].Groups[1].Value
                $p0 = [int]$line.Matches[0].Groups[2].Value
                Row "$proj 测试" ($f0 -eq 0) "$p0 通过 / $f0 失败"
            } else {
                Row "$proj 测试" $false '未解析到结果'
            }
        }
    } else {
        Row '测试' $false '构建失败，未跑测试'
    }
    $ErrorActionPreference = $prevEap
    if (Test-Path $art) { Remove-Item $art -Recurse -Force -ErrorAction SilentlyContinue }
}

# ---------- 输出 ----------
Write-Host ""
Write-Host "[verify] 仓库 $Repo  分支 $branch"
Write-Host ("-" * 62)
$script:rows | Format-Table -AutoSize | Out-String | Write-Host
Write-Host ("-" * 62)
$script:rows | Export-Csv (Join-Path $evid 'verdict.csv') -NoTypeInformation -Encoding UTF8
if ($script:failCount -gt 0) {
    Write-Host "[verify] 总判定：FAIL（$($script:failCount) 项）  证据 -> $evid" -ForegroundColor Red
    exit 1
}
Write-Host "[verify] 总判定：PASS  证据 -> $evid" -ForegroundColor Green
exit 0
