# CR-B7-FIX GATE 1 · 冻结 + 副本演练报告

> 执行依据：`site-windows-r2\设计\59-CR-B7-FIX-生产库恢复.md`（唯一依据）｜ 执行环境：Claude Code

## 〇、结论先行（停机，非正常完成）

**GATE 1 未能在"冻结"前提有效成立的情况下干净完成。** Step 1~3 本身全部按文档跑通、结果全部匹配预期；但在 Step 3 演练结束后，出于production 安全考虑追加了一次现库 SHA 复核，发现**现库 `console.db` 的 SHA 已经和 Step 1c 当时读到的值不一致**——即在"冻结"窗口期间，线上库又发生了写入。这触发了任务铁律里明确写的停机条件："console.db 现值 SHA 必须等于 `7B2AC288...`，不等停机报告"。

因此本报告不使用「已完成 GATE 1 演练，等待设计方审核后再动线上」这句收尾——那句话的前提（冻结有效、期间无写入）没有成立。本报告如实记录 Step 1~3 的全部原始结果 + 停机诊断，等待设计方判断这次写入的性质、是否需要重新采集证据、以及 GATE 1 能否重跑。

**未做任何写产品操作；未启动任何工程管理进程；未触碰 `dbforensics`、`work\b7-recovery\`、`work\b7-probe*\`；未进入 GATE 2；未 push；未 amend。**

---

## 一、Step 1 冻结

### 1a 进程检查（执行两次，均为空）

```
Get-Process | Where-Object { $_.ProcessName -like '*工程管理*' -or $_.ProcessName -like '*SiteWindows*' }
```
- 第一次（Step 1 开始时）：空
- 第二次（发现 SHA 异常后的诊断复核）：空
- 更宽泛扫描（按 Path/窗口标题）：空

进程检查全程未见任何工程管理相关进程在跑。

### 1b 开机自启：记录并删除

```
$oldRun = (Get-ItemProperty "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run" -Name SiteWindows -EA SilentlyContinue).SiteWindows
Remove-ItemProperty "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run" -Name SiteWindows -EA SilentlyContinue
```

旧值（原文）：
```
D:\CCSwitch\claude\site-windows-r2\发布\工程管理-v3.1-2026-08-15.exe --background --db "D:\CCSwitch\claude\site-windows\data\console.db"
```

删除后复核（`Get-ItemProperty ... -Name SiteWindows`）：无返回值，确认已删除。

### 1c 现库 SHA（首次，Step 1 时点）

```
(Get-FileHash "D:\CCSwitch\claude\site-windows\data\console.db" -Algorithm SHA256).Hash
```
结果：
```
7B2AC288DD92EBA1FD92634737E379BA01CE845CC8E87942D70643A194DC5785
```
与期望值 `7B2AC288DD92EBA1FD92634737E379BA01CE845CC8E87942D70643A194DC5785` **完全匹配**。Step 1 在此时点通过。

---

## 二、Step 2 证据副本

```
New-Item -ItemType Directory -Force "...\work\b7-fix\rehearsal"
Copy-Item ...\data\console.db                              ...\work\b7-fix\live-before.db -Force
Copy-Item ...\data\备份\0bc83c3b398eb54b\win-console-2026-08-15.db  ...\work\b7-fix\baseline.db -Force
```

三份文件 SHA / 字节数（原文）：

| 文件 | SHA256 | 字节数 |
|---|---|---|
| `work\b7-fix\live-before.db`（现库副本） | `7B2AC288DD92EBA1FD92634737E379BA01CE845CC8E87942D70643A194DC5785` | 983,040 |
| `work\b7-fix\baseline.db`（基线副本） | `3A5802456621C6C8AFA7B167F036D704A79EECD9F104852323126A368EC7C319` | 978,944 |
| `work\b7-fix\rehearsal\recovered.db`（演练库，= baseline 的复制） | `3A5802456621C6C8AFA7B167F036D704A79EECD9F104852323126A368EC7C319` | 978,944 |

`baseline.db` SHA 起头 `3A580245`，与要求一致。`live-before.db` 与 Step 1c 读到的现库 SHA 一致，证明 Step 2 复制发生在写入之前（复制本身取到的是"干净"的那份现库状态）。

---

## 三、Step 3 副本演练恢复（只读，Python 3.14 sqlite3，`mode=ro`）

以下为脚本原始输出（完整未删减，来源 `work\b7-fix\rehearsal\query-output.txt`）：

```
===== [1] PRAGMA integrity_check on recovered.db =====
[('ok',)]

===== [2] PRAGMA schema_version: recovered.db vs live-before.db =====
recovered.db schema_version = [(1,)]
live-before.db schema_version = [(45,)]
一致 = False

===== [3] PRAGMA table_info(items) 列数对比 =====
recovered.db items 列数 = 46
live-before.db items 列数 = 46
（46 行列定义逐条比对，两库完全一致：id/item_type/text/photos/created_at/created_by/
site_area/linked_node/tags/updated_at/status/due_at/due_updated_at/priority/owner/
assigner/next_action/needs_report/result/closed_at/closed_by/category/severity/
rectify_photos/biz_type/source_kind/planned_date/archived/promoted_to/promoted_from/
origin_ref/sync_rev/pending_decision/remind_at/remind_updated_at/next_steps/
sj_last_status/canonical_type/canonical_status/business_date/created_at_ms/
updated_at_ms/due_updated_at_ms/remind_updated_at_ms/closed_at_ms/status_updated_at_ms）
列定义逐条一致 = True

===== [4]-[9] COUNT 查询 (recovered.db) =====
SELECT COUNT(*) FROM items => 58  (期望 58, 匹配=True)
SELECT COUNT(*) FROM timeline => 80  (期望 80, 匹配=True)
SELECT COUNT(*) FROM edit_log => 512  (期望 512, 匹配=True)
SELECT COUNT(*) FROM sync_outbox => 0  (期望 0, 匹配=True)
SELECT COUNT(*) FROM progress_nodes => 157  (期望 157, 匹配=True)
SELECT COUNT(*) FROM daily_logs => 3  (期望 3, 匹配=True)

===== [10] 目标事项字段核对 (recovered.db) =====
SELECT status,canonical_status,result,updated_at,text FROM items WHERE id='task-1781923403764-4oiks'
=> [('未处理', 'OPEN', '', '2026-08-14T22:09:03.654+08:00', '蜗壳混凝土施工协同管理')]
期望 => [('未处理', 'OPEN', '', '2026-08-14T22:09:03.654+08:00', '蜗壳混凝土施工协同管理')]
匹配 = True

===== [11] 任取2条其他真实业务 item,recovered.db 与 baseline.db 字段级对齐 =====
选取的 2 条 item id: [('pc-1778335140000-64cc5',), ('pc-1778335140000-75026',)]
item_id=pc-1778335140000-64cc5
  recovered.db => [('pc-1778335140000-64cc5', '3号机埋管缺乏加强筋\n分析：埋管未按设计要求设置加强筋，管身刚度不足，浇筑混凝土时易发生变形及轴线偏移，影响后续设备安装精度及结构耐久性。', '已闭环', 'DONE', '历史归档（手工时代）', '2026-05-09T21:59:00+08:00')]
  baseline.db  => [('pc-1778335140000-64cc5', '3号机埋管缺乏加强筋\n分析：埋管未按设计要求设置加强筋，管身刚度不足，浇筑混凝土时易发生变形及轴线偏移，影响后续设备安装精度及结构耐久性。', '已闭环', 'DONE', '历史归档（手工时代）', '2026-05-09T21:59:00+08:00')]
  一致 = True
item_id=pc-1778335140000-75026
  recovered.db => [('pc-1778335140000-75026', '3号机小埋管未在同一直线上\n分析：多根埋管轴线不重合，存在偏位，后续管道连接时对口困难，易产生强制组装应力及密封不严等质量问题，需调整至同一基准线后固定。', '已闭环', 'DONE', '历史归档（手工时代）', '2026-05-09T21:59:00+08:00')]
  baseline.db  => [('pc-1778335140000-75026', '3号机小埋管未在同一直线上\n分析：多根埋管轴线不重合，存在偏位，后续管道连接时对口困难，易产生强制组装应力及密封不严等质量问题，需调整至同一基准线后固定。', '已闭环', 'DONE', '历史归档（手工时代）', '2026-05-09T21:59:00+08:00')]
  一致 = True
```

### Step 3 结果小结

- **[1] [3]~[11] 全部匹配文档预期。** integrity_check=ok；items 46 列逐条一致；6 张表 COUNT 全中；目标事项字段全中；抽查的 2 条其他业务 item 与 baseline 字段级完全一致。
- **[2] 有偏差，如实记录、不判定为"应该没事"**：`PRAGMA schema_version` recovered.db=1，live-before.db=45，**不一致**（文档表格期望"一致"）。结合 [3] 的列定义逐条比对完全一致来看，这更像是 SQLite 内部 DDL 变更计数器的差异（两个库文件各自的历史 DDL 操作次数不同所致），而非实际表结构漂移；但这是我的推测，不是核验结论，**这条异常本身已原文记入，具体判定交设计方**。

---

## 四、停机诊断：现库 SHA 在窗口期间发生变化

Step 3 演练全部完成后，为确认整个"冻结"期间线上库确实未被写入，追加对**现库**（非副本）做了一次复核：

```
(Get-FileHash "D:\CCSwitch\claude\site-windows\data\console.db" -Algorithm SHA256).Hash
```
结果（复核两次，值相同）：
```
EE435C8640747EF88BC3797C8DBB10798D7F506BFB70FBAC25B4E7CE30ED5448
```

**与 Step 1c 读到的 `7B2AC288...5785`、与设计文档要求的期望值均不一致。** 即：Step 1c 通过之后、Step 2/3 执行期间（或之后），现库 `console.db` 又发生了写入。

诊断信息（只读命令，未对现库做任何写操作）：

| 项 | 值 |
|---|---|
| 进程检查（诊断时点，两种口径） | 均为空，未见工程管理相关进程 |
| `console.db` LastWriteTime | `2026/8/14 20:53:59` |
| `console.db` CreationTime | `2026/8/7 17:41:42` |
| `console.db` LastAccessTime | `2026/8/14 20:55:12` |
| `console.db-wal` 是否存在 | `True` |
| `console.db-shm` 是否存在 | `True` |
| 现库字节数 | 983,040（与 Step 1c 时点相同，SHA 不同） |

`-wal`/`-shm` 存在说明该库处于 WAL 模式，不能排除是某个已提交但尚未 checkpoint 的写入在此期间被 checkpoint 合并进主文件、从而改变了主文件哈希（而非全新的业务写入）；但也不能排除确有新的写操作发生。**本次执行方未对此做进一步侵入性排查**（未打开现库、未启动应用、未跑探针），因为设计文档铁律明确禁止在 Step 4 之前做任何此类操作，且 GATE 1 本身要求异常即停机上报，不许自行断案。

本次执行使用的证据副本（`live-before.db`、`baseline.db`、`recovered.db`）均已妥善保留在 `work\b7-fix\`，其 SHA 均已在上表记录，与本次异常无关（复制发生在异常出现之前，Step 2 的 `live-before.db` SHA 与 Step 1c 一致，可作为"冻结生效那一刻"的真实快照）。

---

## 五、给设计方的问题

1. `console.db` 现值 SHA 从 `7B2AC288...` 变为 `EE435C86...`，是否为已知的正常行为（例如 WAL checkpoint、另一台设备的合法同步），还是需要按"期间又有写入"处理、重新走 Step 1~2？
2. `PRAGMA schema_version`（recovered.db=1 vs live-before.db=45）是否需要额外核验，还是按 `table_info` 逐列一致的结果判定为无影响？
3. GATE 1 是否需要在确认以上两点后重新执行一遍（重新冻结、重新采证），还是可以用本次 Step 2 采到的 `live-before.db`（SHA 与 Step 1c 一致）作为有效证据继续走 GATE 2？

**本报告不代表 GATE 1 演练"顺利通过"，代表的是"按铁律触发停机条件，已停止，等待设计方审核决定下一步"。在设计方明确答复前，不会自行判断、不会自行进入 GATE 2、不会对现库做任何写操作。**
