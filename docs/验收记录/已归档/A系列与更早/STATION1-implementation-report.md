# STATION1 · 装机站 1：1.4 → 1.8 迁移证明与 v2.3 打包实施报告

> 依据：`D:\CCSwitch\claude\site-windows\设计\39-compressed-route-to-station-1.md`（commit `0b2ee0f`）§3，Phase A 实施方部分；CR-034 已落库（HEAD `0843cbaa542ca1d311734eb3b66b194cbc2b722b`）。
> 会话模型：DeepSeek 官方 `deepseek/deepseek-v4-flash`（variant `max`）。站点日期 `2026-08-11`。
> 原始证据：`docs\测试输出\STATION1-migration-1.4-to-1.8.txt`；全部中间产物在 ignored `work\STATION1\run-20260811-233715\`。

## 1. 结论

- **九项证明全部通过**：对最新真实备份（schema 1.4）的字节副本，用真实 `SiteWindowsCoreFactory.CreateMigrator(...).MigrateAsync()` 连跑两次，`AppliedChangeCount=7` 然后 `=0`（幂等），`PRAGMA integrity_check=ok`，`schema_version=1.8`，业务计数与源完全相等，tombstones 主键 `(tbl,id)`，四个 v2 复制/冲突表全空，`replication_v2_mode=shadow`，activation/endpoint/baseline/authority meta 为 0，v1 `peer_cursor:*` 集合字节不变。**该 1.4→1.8 一跳首次被证明**（CR-025 只证明到 1.5）。
- **v2.3 已打包**：`发布\工程管理-v2.3-2026-08-11.exe`，201,730,734 字节，SHA256 `18FE1D9EC72031B51B0079C015DF4A4648D3395D20F576BD5A0B8DB3D75AA59A`；发布说明已按既有约定更新（仅 README）。
- **门禁全绿**：Debug/Release 各 0 warning / 0 error；Core 489/0/0；App 58/0/0。
- **零接触**：三个受保护库仅 `Get-Item`/`Get-FileHash`，开篇/收尾 witness 逐字节相等；无 Git 状态写操作（HEAD 未动、零 staged、无 commit/push/amend）。

## 2. Part 1 · 备份解析与 1.4 → 1.8 证明

### 2.1 选择与复制

`site-console\data\备份\` 下按 `LastWriteTimeUtc` 排序的三个候选：

| 文件 | 长度 | mtime UTC |
|---|---:|---|
| `win-console-2026-08-09.db` | 446464 | 2026-08-09T15:01:19Z |
| `win-console-2026-08-10.db` | 532480 | 2026-08-10T13:48:01Z |
| `win-console-2026-08-11.db` | 532480 | **2026-08-10T23:18:28Z（选中，最新）** |

复制（非移动）为 `work\STATION1\run-20260811-233715\source-copy.db`；源与副本 SHA256 均为 `54AF79587744151E82B10B3499BB27E76369C567AC08486EE7022A59131FD7F5`，逐字节相等。源备份从未用 SQLite 打开，一切读取只发生在字节相同的副本上。

### 2.2 迁移前（仅副本）

- `schema_version = 1.4`（否则停机，本会话未触发）；
- 行数：`items=53`、`recurrences=0`、`progress_nodes=157`、`daily_logs=3`；
- v1 `peer_cursor:*` 完整有序键值集：0 键（生产备份无 v1 游标历史）。

### 2.3 探针

`work\STATION1\run-20260811-233715\probe\`（console，net10.0）引用真实 `src\SiteWindows.Core`，仅调用 `new SiteWindowsCoreFactory().CreateMigrator(db).MigrateAsync()` 两次，不复制迁移 SQL。探针构建 0 warning / 0 error。

### 2.4 九项断言（全部 PASS）

| # | 断言 | 实测 |
|---|---|---|
| 1 | 第一次 `AppliedChangeCount > 0` | **7** |
| 2 | 第二次 `AppliedChangeCount == 0` | **0** |
| 3 | `PRAGMA integrity_check` | **ok** |
| 4 | `schema_version` | **1.8** |
| 5 | 业务计数与迁移前相等 | items **53**=53、recurrences **0**=0、progress_nodes **157**=157、daily_logs **3**=3 |
| 6 | tombstones 主键序恰为 `(tbl,id)` | **tbl,id** |
| 7 | 复制三表 + `sync_conflicts` 全空 | `replication_ops` **0**、`replication_field_versions` **0**、`replication_peer_cursors` **0**、`sync_conflicts` **0**（表名取自当前源码 `SqliteSchemaMigrator.cs:277/316/340/430`，非猜测） |
| 8 | `replication_v2_mode=shadow`；activation/endpoint/baseline/authority meta 数=0 | **shadow**；`replication_endpoint_generation`/`replication_baseline_id`/`replication_authority_device_id` 合计 **0**（键名取自设计 31 §6.3 / 37 §9） |
| 9 | v1 `peer_cursor:*` 有序键值集字节不变 | **0 键 → 0 键**，`peers-pre.txt`/`peers-post.txt` 逐字节相等 |

任一项失败即停机不打包；本会话未触发。

## 3. Part 2 · v2.3 打包与发布说明

- 发布：`dotnet publish src\SiteWindows.App\SiteWindows.App.csproj -c Release`，保留 csproj 的 `PublishSingleFile=true`、`SelfContained=true`、`RuntimeIdentifier=win-x64`；产物全部落在 `work\STATION1\run-20260811-233715\artifacts-publish\`，EXIT 0。
- 复制到 `发布\工程管理-v2.3-2026-08-11.exe`：
  - 字节长度 **201,730,734**；
  - SHA256 **`18FE1D9EC72031B51B0079C015DF4A4648D3395D20F576BD5A0B8DB3D75AA59A`**；
  - 与发布源 exe 哈希相等（复制无改写）。
- 发布说明更新：**只改 `README-工程管理系统.md`**（v2.0/v2.1/v2.2 的 `[发布]` 提交均只动 README，是唯一既有逐版本版本/日期/文件/SHA256 的发布文档；`docs\发布说明.md` 是通用流程文档、无逐版本条目，不改）。改动：安装包行 `工程管理-v2.3-2026-08-11.exe 192 MB`、SHA256 行、并写入精确句子 **`v2 复制以 shadow 出厂，惰性不联网`**。

## 4. Part 3 · 门禁（全部隔离于 `work\STATION1`，仓库 bin/obj 零写入）

| 门禁 | 精确结果 |
|---|---|
| fresh Debug solution build | 0 warning / 0 error（EXIT 0） |
| fresh Release solution build | 0 warning / 0 error（EXIT 0） |
| `SiteWindows.Core.Tests` | **489 passed / 0 failed / 0 skipped** |
| `SiteWindows.App.Tests` | **58 passed / 0 failed / 0 skipped** |
| TRX | `work\STATION1\...\out\testresults\core\core.trx`、`...\app\app.trx` |

## 5. 数据安全 witness（开篇 == 收尾）

| 保护对象 | Exists | 长度 | mtime UTC | SHA-256 |
|---|---:|---:|---|---|
| `D:\CCSwitch\claude\site-console\data\console.db` | True | 532480 | 2026-08-10T23:18:28.9977698Z | `5FA02A8C6F1E6C57B961B2408410792CFFC82C5B60081C4878BAD5739358B273` |
| `D:\CCSwitch\claude\site-console\data\M5开跑前底档-2026-08-10.db` | True | 446464 | 2026-08-10T00:47:30.5426820Z | `0901A37F34A4F567DB9DD6CB6E2F0D15C2948C6F2F967EC5A5B995E959A2568F` |
| `D:\CCSwitch\claude\restore-drill\2026-08-11\rerun-1871098\restored.db` | True | 540672 | 2026-08-11T09:02:49.5836636Z | `F0BB1BABFFF87EE470EA1C55D55334703F75FE3AE62467066C9DFC97A65AD931` |

三项只做 `Get-Item`/`Get-FileHash`，从未被 SQLite/应用代码打开；session 开篇 witness 与收尾 witness 逐项相等。

## 6. Git 状态（收尾）

- `git status --short`：` M README-工程管理系统.md`（本次唯一有意改动）+ `?? docs\验收记录\BATCH-progress.md`（root 所有、未编辑、会话前已存在）；
- staged = 0；HEAD = `0843cbaa542ca1d311734eb3b66b194cbc2b722b` 不变（无 commit/push/amend/reset 等任何 Git 变更）；
- 仓库根无 `TestResults`；仓库内 `bin/obj/TestResults` 文件数与开篇快照逐一相同（App 939/565、Core 6/31、App.Tests 387/35/0、Core.Tests 372/35/0）——所有构建/测试/发布均经 `-p:ArtifactsPath` 隔离到 `work\STATION1`；
- `git diff --check` 退出码 0（无空白错误）。

## 7. 改动文件

Tracked（root 审阅后提交）：
- `README-工程管理系统.md`（v2.3 版本/日期/文件/SHA256 + 精确句子）
- `docs\测试输出\STATION1-migration-1.4-to-1.8.txt`（新增，原始证据）
- `docs\验收记录\STATION1-implementation-report.md`（新增，本报告）

Ignored：
- `work\STATION1\**`
- `发布\工程管理-v2.3-2026-08-11.exe`

## 8. 异常与说明

- 过程异常（仅一次性探针，非产品代码）：在 ignored `work\STATION1` 内，首次 probe 编译曾失败——probe 自身装配/await 用法问题；随后只修该一次性 probe（不碰产品代码），最终 probe build 0 warning / 0 error，九项正式迁移断言首次执行即全 PASS。此异常未掩盖任何迁移失败：九项断言逐项如实记录（见 §2.4），无失败断言被跳过或重跑。
- 说明 1：源备份 `win-console-2026-08-11.db` 无任何 `peer_cursor:*` 键（单机用户从未建立 v1 对等游标），断言 9 以空集形式成立，前后逐字节相等（`peers-pre.txt`/`peers-post.txt` 均 1 字节 = 换行）。
- 说明 2：迁移在副本上开启 WAL（`source-copy.db-wal`/`-shm` 留在 ignored `work\STATION1` 内），不影响任何受保护库。
- 说明 3：README 中 `site-windows\发布\` 路径指主仓约定目录；本会话的正式 exe 按任务落在副本仓 ignored `发布\`。
