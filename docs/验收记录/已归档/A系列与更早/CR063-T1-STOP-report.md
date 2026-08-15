# CR-063 · T1（C1）— 停止并报告：下行确认路径看不到「实际发送给手机的状态」

> 依据：`设计\40-CR063-visual-refresh-and-deferred-measures.md` §4 T1 的明确停机条款
> 「**If — and only if — the ack path cannot see the delivered status** without changing
> the frozen phone protocol or the outbox record shape: **stop and report**, with the exact
> structures you found. Do not silently fall back.」
> 本报告不实施任何代码改动；不猜测、不代行设计方裁定。

## 1. 任务与裁定

- 设计方裁定（option 1）：在**下行侧**、`AcknowledgeOutboxAsync` 把 create/update 确认为
  delivered 的时刻，用「**实际发送给手机的那个状态**」种下 `sj_last_status` 基线。
- 硬约束：手机侧协议（`site-console\设计\03-同步协议.md`）冻结——一字节不改；不新增 schema、不新增列。

## 2. 实测发现的结构（全部来自只读证据）

### 2.1 `sync_outbox` 表结构（生产副本 `work\CR063\t1-probe\probe-copy.db` 只读探针，源文件未动）

```sql
CREATE TABLE sync_outbox (
  id        INTEGER PRIMARY KEY AUTOINCREMENT,
  at        TEXT NOT NULL,
  event     TEXT NOT NULL,
  item_id   TEXT NOT NULL,
  payload   TEXT NOT NULL DEFAULT '{}',
  delivered INTEGER NOT NULL DEFAULT 0
)
```

**没有任何 status 列。**

### 2.2 全部五种下行事件的 payload 形态（冻结协议 §三 + 代码核实）

| 事件 | 生产点（代码） | payload 字段 | 是否携带状态 |
|---|---|---|---|
| `create` | `SqliteItemWriter.cs:145-158` | `text` / `item_type` / `due_at` / `remind_at` | **无** |
| `promote` | `SqliteItemWriter.cs:844-856` | `from_note` / `text` / `due_at` | **无** |
| `due` | `SqliteItemWriter.cs:364-376` | `due_at` / `due_updated_at` | **无** |
| `remind` | `SqliteItemWriter.cs:380-392`、`:860-871` | `remind_at` / `remind_updated_at` | **无** |
| `close` | `SqliteItemWriter.cs:396-408`、`:629-640`、`SqlitePeerMergeService.cs:921-923` | `closed_at` / `result` | 仅隐含「已闭环」 |

冻结协议 §三对 `create` 事件的明文规范：

```json
{"event":"create","item_id":"pc-...","payload":{"text":"...","item_type":"task","due_at":"2026-08-10 09:00"}}
```

`BuildDownlink`（`SqliteSyncService.cs:1055-1074`）原样序列化 `sync_outbox.payload` 发给手机——
**下行链路从未发送过任何中间态 status**。协议 §四「status」行也写明：下行 =「否（仅 close）」。

### 2.3 唯一携带状态的下行文件是快照，且是瞬态的

`BuildMobileSnapshotAsync`（`SqliteSyncService.cs:1085-1137`）每轮 `ExportAsync` 重新生成
`手机快照.html`，内含每条的 `status`（`:1098-1100`）；该文件内容**从不落库**，历史快照内容在
ack 时刻不可恢复。

### 2.4 ack 路径此刻能看到什么（`AcknowledgeOutboxAsync`，`SqliteSyncService.cs:945-1009`）

1. `row.Payload`——上面五种形态，**没有 status**；
2. `incoming[row.ItemId]`——手机本轮上报快照里的**手机当前状态**（这是手机发给 PC 的，不是发给手机的）；
3. `items` 表当前行——PC 此刻的状态，**可能已比导出时刻前进**（PC 在导出与 ack 之间可能又改过）。

三者都不等于「实际发送给手机的那个状态」（= 导出时刻 PC 状态）。用 2 种基线等价于现行
`:815-817`（同轮同值，零修复效果）；用 3 种基线会在手机默认态 ≠ PC 状态时违反 T1 回归测试 4
（CR-011 保护：手机未改的状态不得覆盖 PC 更新）。

### 2.5 结构性缺口：日报创建事项根本没有 outbox 行

日报路径（`SqliteSyncService.cs:1390/1403`，`isPhoneUplink: false`）创建的条目**不产生任何
sync_outbox 行**（全仓 `InsertOutboxAsync` 只存在于 `SqliteItemWriter`，日报路径不调用）。
因此 option 1 对 T1 回归测试 3（日报创建条目与 PC 创建同待遇）**连可挂钩的 ack 行都不存在**。

### 2.6 生产实据

生产副本探针（只读）：
- `items.sj_last_status=''` 的行数：**36**（即当前生产库有 36 条 PC/日报创建的未闭环事项基线为空，
  正是 C1 缺陷的现存面）。样本见 `docs\测试输出\CR063-T1-probe-empty-baseline.txt`。
- 当前 `sync_outbox` 行数：0（已投递的 30 天后被 `PruneDeliveredOutboxAsync` 清除）。

## 3. 结论：option 1 按字面不可实施

- 下行 payload 从不含状态 → 「实际发送给手机的状态」在 ack 路径**不可见**；
- 补上它需要：① 给 create/promote payload 加 status 字段（改冻结协议字节，禁）；或
  ② 给 sync_outbox 加列或新 schema（禁）；或 ③ 持久化历史快照内容（等于新 schema，禁）；
- 日报创建条目连 ack 行都没有，option 1 天然覆盖不到 T1 测试 3。

## 4. 等待设计方裁定（单子里已预置的候选项，我不代行）

单子预留的替代口径：**「基线为空且状态不同时，接受首次上报并在接受的同时种基线」**——
该口径的取舍（首报即变更 vs 首报为默认态不可区分）由设计方决定。

另请裁定是否允许最小的协议/结构改动（例如 create payload 增补 status、或同步写入时在
`items` 行内已有字段外扩一列），或维持候选项口径并给出 T1 回归测试 4 的判定基准。

## 5. 本块状态

- **代码零改动**；无提交可回退。
- 探针证据：`docs\测试输出\CR063-T1-probe-empty-baseline.txt`（附只读 SQL 输出与源文件哈希）。
- 生产三保护库哈希在探针前后无变化（探针只读副本）。
