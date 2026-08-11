# CR-031 实施报告 — schema 1.6 + shadow 复制 journal

> 实施：Codex 实施工程师 ｜ 2026-08-11
>
> 权威：`设计\31-CR030-c2c-v2-protocol-schema-freeze.md`、`设计\33-CR031-replication-shadow-writer-task-order.md`、`设计\34-CR031-first-review-correction-order.md`
>
> 状态：首轮提交 `fd6654e41660db61e880b3766c4a25a5af788e79` 已按设计 34 完成纠偏，待设计方复验

## 一、提交基线与范围

| 项 | 值 |
|---|---|
| CR-031 原始起点 | `18710986a147a46f7185bdbe2e42912459e3c25f` |
| 首轮提交 / 本轮精确起点 | `fd6654e41660db61e880b3766c4a25a5af788e79` |
| 纠偏提交 | 见最终回报 hash；追加于 `fd6654e`，不 amend/reset/rewrite |
| 范围 | 仅 C1–C4、无效日报测试、精确回归和证据纠正 |
| 明确未做 | CR-032、v2 read/apply/merge/conflict/network、`/端点-v2`、schema 1.7+ |

## 二、本轮精确修改文件

产品 5、测试 1、证据 2：

```text
src/SiteWindows.Core/Internal/SqliteReplicationJournal.cs
src/SiteWindows.Core/Internal/SqliteProgressImportService.cs
src/SiteWindows.Core/Internal/SqlitePeerMergeService.cs
src/SiteWindows.Core/Internal/SqliteRecurrenceService.cs
src/SiteWindows.Core/Internal/SqliteSyncService.cs
tests/SiteWindows.Core.Tests/ReplicationShadowWriterTests.cs
docs/测试输出/CR031-shadow-replication-writer-tests.txt
docs/验收记录/CR031-implementation-report.md
```

## 三、C1–C4 纠偏实测

### C1 · persisted sequence 连续

- register no-op 先依据事务前有效值过滤，之后才分配 batch、logical version 和本机 `origin_seq`。
- 回归用例在三个事务内产生 7 条持久操作，实测 `origin_seq` 与 `relay_seq` 均严格为 `1..7`；第二事务交错放入 equal/changed register，最终只落 `status`、`template` 两条，第三事务从 7 紧接。
- all-no-op collector 不创建 operation、batch 或持久 version 状态；预置 origin/logical version、溢出与回滚测试保持绿色。

### C2 · annual progress import 最终语义差

- 清空前读取并规范化全部旧冻结值，以稳定 ID 比较最终状态。
- removed：只发 `$entity/delete`；new：active `$entity/set` + 完整冻结行；survivor：只发实际改变字段；unchanged survivor：0；CR-031 仍不发 `replace_generation`。
- migrated legacy 保留节点（无任何 field-version）原值重导实测 **0 operations**；只改标题实测恰好 **1 条 `title=set`**。
- `is_summary/is_leaf/needs_report` 按业务插入语义规范为 JSON number；`gantt/source` 按 JSON 值比较，不记录 clear/reinsert churn；`updated_at`、`locked*` 仍排除。

### C3 · v1 entity lifecycle 与 whole-row diff

- item 墓碑实测恰好写 `items/<id>/$entity/delete/null`；物理业务行仍按 v1 规则归档，`archived=set` 不再冒充删除寄存器。
- 更晚的 v1 活跃行移除获胜墓碑时写 `$entity/set {"state":"active"}`；墓碑消失、业务行解除归档。
- daily-log 新建（phone/daily ingest 与 v1 peer create）均写 active `$entity` + `front/sections/src_mtime/imported_at`。
- recurrence/progress/daily ordinary whole-row update 不写 `$entity`，且在 migrated legacy 无 shadow 基线时只写实际改变字段：
  - recurrence：`template` + `created_at`；
  - progress：`status`；
  - daily-log：`front` + `imported_at`。
- 游标跳过、输给本机值、重复时间线 tuple 继续为 0 operation。

### C4 · recurrence 行值与有效 shadow 值一致

- `UpdateAsync` 显式比较旧/新六个冻结字段；不再依赖已有 field-version 做 no-op 消除。
- `SetEnabledAsync` 同时记录实际改变的 `enabled` 与 `created_at`。
- create、update、enable/disable 后均通过 `replication_field_versions.op_id JOIN replication_ops.op_id` 校验：六个有效 `value_json` 与已提交 recurrence 业务行逐字段相等。

## 四、schema 1.6 与迁移

首轮已通过的冻结 DDL 保持不变：三表、四个复制索引、`timeline.event_id` 唯一索引和双非空触发器逐项存在；PK 分别为 `relay_seq`、`(tbl,item_id,field)`、`peer_id`。`replication_v2_mode=shadow`，无 endpoint/baseline meta。

实际 CR-025 scratch：

```text
D:\CCSwitch\claude\restore-drill\2026-08-11\rerun-1871098\restored.db
```

只读源 SHA256 前/后均为：

```text
F0BB1BABFFF87EE470EA1C55D55334703F75FE3AE62467066C9DFC97A65AD931
```

所有迁移仅发生于副本仓忽略目录 `work\CR031-correction\` 的新副本：

| 项 | 迁移前 | 首次迁移后 | 二次迁移 |
|---|---:|---:|---:|
| schema_version | 1.5 | 1.6 | 1.6 |
| AppliedChangeCount | — | 4 | 0 |
| items / edit_log / recurrences | 53 / 298 / 0 | 53 / 298 / 0 | 不变 |
| progress_nodes / daily_logs | 157 / 3 | 157 / 3 | 不变 |
| meta | 91 | 92（只增加 mode） | 92 |
| tombstones / timeline | 0 / 53 | 0 / 53 | 不变 |
| timeline 空 ID / distinct | — | 0 / 53 | 0 / 53 |
| ops / field_versions / peer_cursors | 不存在 | 0 / 0 / 0 | 0 / 0 / 0 |
| endpoint/baseline meta | 0 | 0 | 0 |
| integrity_check | ok | ok | ok |

迁移前后五项截断样本逐项相等。迁移后副本 SHA256 为 `568A90CFA8F672CA365B233908DEBCD02662E0EEFE65E0463E0B5A4AEA995486`；源 scratch 始终未变。

## 五、测试、构建与故障注入

- focused（SchemaMigration + ReplicationShadowWriter）：**64/0/0**。
- C1–C4 精确回归：**9/0/0**，控制台逐项列出方法名。
- 全量：**256/0/0**（App **44/0/0** + Core **212/0/0**）。相对首轮 248 增加 8 条纠偏测试。
- Debug 全解决方案：**0 warning / 0 error**。
- Release App：**0 warning / 0 error**。
- 迁移整体回滚 + journal 业务/审计/复制共同回滚：每轮各 1 条，连续 10 轮，合计 **20/0/0**。
- 实际 CR-025 故障副本：schema_version 更新处注入 `ABORT` 后回到 1.5，meta 91、复制对象 0、mode 空、integrity ok，`rollback_proved=true`。

## 六、v1、phone 03 与边界

- `PeerEndpointState.schema_version` 仍为 `1.0`；timeline 导出仍无 `event_id`。
- phone 03 字节、字段、解析与 `sj_last_status` 行为未改；`sj_last_status`-only、`updated_at`、`sync_rev`、`locked*` 不产 v2 操作。
- journal 仍使用调用者连接和事务，不取第二写门、不另开连接、不 commit；每个 outer transaction 只 flush 一次。
- 未添加 App SQLite、v2 read/apply/merge/conflict/network、generation、baseline、endpoint 或 schema 1.7+。

## 七、异常与偏差

1. 首轮报告“CR-025 scratch 不存在、改用 CR-021”的登记已撤销：实际 scratch 存在，本轮已按设计 34 使用其新一次性副本完成验证。
2. `recurrences.rule` 等声明为 JSON 文本但可含非 JSON 文本时，仍按既有冻结解释回退为 JSON string；本轮未扩大此行为。
3. 本轮无协议偏差、无安全边界偏差、无未执行门禁。

## 八、Git

- `git diff --check`：通过。
- `work\` 下数据库、WAL/SHM、harness 与临时证据均被忽略，不入提交。
- 逐文件暂存；在 `fd6654e` 上追加一个纠偏提交；不 push。
- 原始命令输出：`docs\测试输出\CR031-shadow-replication-writer-tests.txt`（UTF-8）。

CR-031 corrections complete; CR-032 not started; paused for design review.
