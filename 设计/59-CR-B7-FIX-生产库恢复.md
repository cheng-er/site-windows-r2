# 59 · CR-B7-FIX — 生产库恢复（误写"蜗壳混凝土"闭环）+ B7 撤除

> Designer: Fable ｜ 2026-08-15 ｜ 起因：B7 失败探针漏传 `--db`，误在生产库上把 `task-1781923403764-4oiks`「蜗壳混凝土施工协同管理」从"未处理"改成了"已闭环"（`result="探针写失败路径"`）。`sync_outbox` 新增 1 行 `delivered=0` —— 一旦应用起来就会推送给手机。B7 源码未提交，报告未最终落盘。

## 事实（设计方只读副本对拍已定，不许再猜）

| 项 | 值 |
|---|---|
| 事项 id | `task-1781923403764-4oiks` （text=「蜗壳混凝土施工协同管理」，你在截图里见过多次的那条逾期任务） |
| 错值 | `status=已闭环` / `canonical_status=DONE` / `result="探针写失败路径"` / `closed_at=2026-08-15T11:12:14.732+08:00` |
| 正确值 | `status=未处理` / `canonical_status=OPEN` / `result=""` / `closed_at=""` |
| 附带写入 | `sync_outbox` +1（id=1, event=close, delivered=0）**必须清零**；`timeline` +1（id=81）；`edit_log` +4（id=513..516）；`replication_ops` +9；`replication_field_versions` +7 |
| 现库 SHA256 | `7B2AC288DD92EBA1FD92634737E379BA01CE845CC8E87942D70643A194DC5785`（`console.db` 983,040 B） |
| **恢复目标基线** | `site-windows\data\备份\0bc83c3b398eb54b\win-console-2026-08-15.db` （20:11:19，978,944 B，SHA 起 `3A580245`）—— 时点=错写前 55 秒 |

**恢复方式=整库替换**，**不做"事务性定向修改"**（四表联动写，任一处遗漏即留不一致）。代价=丢一次备份自身的审计行 `edit_log:513`（价值为零）。

## 铁律

1. **Step 4 之前禁止任何写产品操作**；**禁止启动任何工程管理进程**（含 `安装.bat 测试`、探针、正式实例、`--background` 都不行）。
2. `dbforensics 副本`、`work\b7-recovery\`、`work\b7-probe*\` 全部作证据保留，**不删、不动**。
3. 现有 `console.db*` 一律**改名不删**（`.errant-2026-08-15` 后缀）兜底可回滚。
4. **分两 GATE**：GATE1 冻结+副本演练→暂停等设计方审→GATE2 落线上+代码回撤+报告。GATE1 报告不通过，GATE2 就不许开始。
5. `Copy-Item` 用绝对路径且明确 `-Force`；不要用 `Move-Item` 把线上库拖走（先改名后复制新库）。

---

## GATE 1 · 冻结 + 副本演练（做完必须暂停等审）

### Step 1 冻结（最先做，越快越好）

```powershell
# 1a 进程检查
Get-Process | Where-Object { $_.ProcessName -like '*工程管理*' -or $_.ProcessName -like '*SiteWindows*' }
# 期望空;若有=停机报告
```

```powershell
# 1b 记录并删除开机自启(留档到报告)
$oldRun = (Get-ItemProperty "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run" -Name SiteWindows -EA SilentlyContinue).SiteWindows
Remove-ItemProperty "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run" -Name SiteWindows -EA SilentlyContinue
Write-Output "旧值=$oldRun"
```

```powershell
# 1c 现库 SHA(必须匹配,否则=期间又有写入,停机)
(Get-FileHash "D:\CCSwitch\claude\site-windows\data\console.db" -Algorithm SHA256).Hash
# 期望: 7B2AC288DD92EBA1FD92634737E379BA01CE845CC8E87942D70643A194DC5785
```

### Step 2 收证据副本（全部到 `work\b7-fix\`，gitignore，不入库）

```powershell
New-Item -ItemType Directory -Force "D:\CCSwitch\claude\site-windows-r2\work\b7-fix\rehearsal" | Out-Null
Copy-Item "D:\CCSwitch\claude\site-windows\data\console.db" `
          "D:\CCSwitch\claude\site-windows-r2\work\b7-fix\live-before.db" -Force
Copy-Item "D:\CCSwitch\claude\site-windows\data\备份\0bc83c3b398eb54b\win-console-2026-08-15.db" `
          "D:\CCSwitch\claude\site-windows-r2\work\b7-fix\baseline.db" -Force
Get-FileHash "D:\CCSwitch\claude\site-windows-r2\work\b7-fix\live-before.db" -Algorithm SHA256
Get-FileHash "D:\CCSwitch\claude\site-windows-r2\work\b7-fix\baseline.db"   -Algorithm SHA256
```

`baseline.db` SHA 起头必须是 `3A580245`。三个 SHA 全部记进报告。

### Step 3 副本上演练恢复（只读，不落线上）

```powershell
Copy-Item "D:\CCSwitch\claude\site-windows-r2\work\b7-fix\baseline.db" `
          "D:\CCSwitch\claude\site-windows-r2\work\b7-fix\rehearsal\recovered.db" -Force
```

用系统 Python 3.14 的 sqlite3 模块只读打开 `recovered.db`，**逐条**输出：

| 查询 | 期望 |
|---|---|
| `PRAGMA integrity_check` | `ok` |
| `PRAGMA schema_version` 与 `live-before.db` 对比 | 一致（证明 schema 未漂移） |
| `PRAGMA table_info(items)` 列数与 `live-before.db` 对比 | 一致 |
| `SELECT COUNT(*) FROM items` | 58 |
| `SELECT COUNT(*) FROM timeline` | 80 |
| `SELECT COUNT(*) FROM edit_log` | 512 |
| `SELECT COUNT(*) FROM sync_outbox` | **0** |
| `SELECT COUNT(*) FROM progress_nodes` | 157 |
| `SELECT COUNT(*) FROM daily_logs` | 3 |
| `SELECT status,canonical_status,result,updated_at,text FROM items WHERE id='task-1781923403764-4oiks'` | `未处理` / `OPEN` / `''` / `2026-08-14T22:09:03.654+08:00` / `蜗壳混凝土施工协同管理` |
| 任取 2 条**其他**真实业务 item（标题不含"探针"字样），与 baseline 字段级对齐 | 一致 |

所有结果**原文**（不是"应该 ok"）写进报告。

### Step 4 GATE 1 暂停

写 `docs\验收记录\B7-FIX-演练报告.md`：三份 SHA、进程检查、Run 值删除前后、Step 3 所有查询的**原始输出**。末句：「**已完成 GATE 1 演练，等待设计方审核后再动线上**」。

**不许自行进入 GATE 2。**

---

## GATE 2 · 落线上（等设计方第二次 GO）

> **2026-08-15 修订（基于 GATE 1-B/1-C 取证，覆盖下方旧文）**：
> 1. 线上库在冻结后又被写过一次（11:53 一次启动备份 + 一次失败 ingest），现值 SHA=`EE435C86...`，**数据无变化**（差分证实仅 +2 条 edit_log 审计行，items/timeline/sync_outbox 全不变）。因此 Step 5 的"必须仍 7B2AC288"作废，改为下方**再差分**判据。
> 2. **on-disk 备份 `备份\0bc83c3b398eb54b\win-console-2026-08-15.db` 已被 11:53 备份覆盖污染（现 983040 B，含误闭环），严禁作恢复源。** 恢复源**只能**是预留副本 `work\b7-fix\baseline.db`（978944 B，SHA `3A5802456621C6C8AFA7B167F036D704A79EECD9F104852323126A368EC7C319`）。
> 3. 当前 HKCU Run\SiteWindows 指向不存在的 v2.10，属僵尸值；GATE 2 末尾**删除该键、留空**，不回填 v3.1（等用户目验后再由用户/设计方装回）。

### Step 5 现场再核对 + 再差分（修订版）

1. 进程稳健再查一次（`Get-CimInstance Win32_Process` 按 CommandLine/ExecutablePath + `Get-Process` 按 Path，两法皆空）。非空=停机。
2. 复制现库到 `work\b7-fix\live-final.db`，只读打开，与 `work\b7-fix\baseline.db` 做 **items 表差分**（比对每行 `id + status + canonical_status`）：
   - **对称差必须恰为 `task-1781923403764-4oiks` 一条**（方向 DONE→OPEN）；
   - 若有**第二条** item 不一致 → 说明期间又有数据损坏，**立即停机报告，不许落库**。
3. 记录现库当前 SHA（预期 `EE435C86...`，但不作硬门；真正的门是第 2 步差分）。

### Step 6 落库（原地改名，非删除）

```powershell
$D="D:\CCSwitch\claude\site-windows\data"
Rename-Item "$D\console.db"     "console.db.errant-2026-08-15"
if (Test-Path "$D\console.db-wal") { Rename-Item "$D\console.db-wal" "console.db-wal.errant-2026-08-15" }
if (Test-Path "$D\console.db-shm") { Rename-Item "$D\console.db-shm" "console.db-shm.errant-2026-08-15" }
```

**不动** `console.db.pre-migration-1.9.db`（跟本次无关）；**不动** `备份\` 目录。

### Step 7 复制基线

```powershell
Copy-Item "D:\CCSwitch\claude\site-windows-r2\work\b7-fix\baseline.db" `
          "D:\CCSwitch\claude\site-windows\data\console.db" -Force
$new = (Get-FileHash "D:\CCSwitch\claude\site-windows\data\console.db" -Algorithm SHA256).Hash
$base = (Get-FileHash "D:\CCSwitch\claude\site-windows-r2\work\b7-fix\baseline.db" -Algorithm SHA256).Hash
if ($new -ne $base) { throw "SHA 不匹配，停机" }
```

再跑一次 PRAGMA integrity_check（ok），再查 `task-1781923403764-4oiks` = `未处理`，再查 `sync_outbox` = 0。原文进报告。

### Step 7.5 删除僵尸自启（留空）

```powershell
$run="HKCU:\Software\Microsoft\Windows\CurrentVersion\Run"
(Get-ItemProperty -LiteralPath $run -Name SiteWindows -EA SilentlyContinue).SiteWindows  # 删前留档(v2.10 僵尸值)
Remove-ItemProperty -LiteralPath $run -Name SiteWindows -EA SilentlyContinue
(Get-ItemProperty -LiteralPath $run -Name SiteWindows -EA SilentlyContinue).SiteWindows  # 删后应为空
```

**不回填 v3.1**；保持留空，等用户目验后再装回。

### Step 8 撤 B7 未提交代码

```powershell
cd D:\CCSwitch\claude\site-windows-r2
git status --short   # 先记录改动清单入报告
git checkout -- .
git clean -fd src/ tests/
git status           # 应显示 nothing to commit, working tree clean
```

门禁（树外 ArtifactsPath 全新）：
- Debug/Release 双 0 warning / 0 error
- **App 115/115**（回到 B6 后基线，不是 118）
- Core 623/623

**不许 amend、不许 push。**

### Step 9 报告

`docs\验收记录\B7-FIX-恢复记录.md`：
- 动前/动后 SHA 对照表（`console.db`、三份改名后的文件、baseline 三方一致）
- 每一步 PowerShell 命令原文
- Step 7 复核查询的原始输出
- outbox=0 复核
- `git status` 撤销前后
- 门禁数字（不许"应该绿"）
- 末句：「**已暂停，等待设计方验收；线上库已恢复，自启仍为空，不许自行装回**」

## 不授权

- **不许自行装回 HKCU Run**（等用户目验后由用户/设计方装回 v3.1）
- **不许启动应用做"通电测试"**（下一次应用启动由用户目验时做）
- 不许 push；不许 amend
- 不许触碰 `dbforensics\`、`b7-recovery\`、`b7-probe*\`（证据）
- 不许删任何 `.errant-2026-08-15` 文件
