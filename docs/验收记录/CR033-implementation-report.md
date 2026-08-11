# CR-033 实施报告 — 冲突箱持久化、冲突收件箱与 Writer 恢复

> 实施：实施工程师 ｜ 2026-08-11 ｜ 权威：`设计\31` 冻结契约 §4.5/§8、`设计\35` 指南、`设计\37` 任务单 CR-032、CR-033 任务单
> 状态：全部门禁通过，单提交待设计方复核

## 一、起始/最终 HEAD 与变更文件

- 起始 HEAD：`a4c6b269b9669a5bb146d2e46c0b8dd6deb0177c`（CR-032 纠偏提交）；worktree 干净；基线 310/0/0（Core 266 + App 44）
- 最终提交：见文末 hash

变更文件（对照任务单 §四 白名单，全部命中，无越界）：

```text
src\SiteWindows.Core\Internal\SqliteSchemaMigrator.cs                （改：目标 1.7 + sync_conflicts DDL + 两索引）
src\SiteWindows.Core\Models\Records.cs                              （改：MigrationResult + SyncConflictsTableCreated）
src\SiteWindows.Core\Internal\SqliteReplicationV2MergeService.cs    （改：schema 门 1.7 + PersistConflictAsync + 完整核对）
src\SiteWindows.Core\Internal\SqliteReplicationJournal.cs           （改：AddRegister 返回预分配 op_id）
src\SiteWindows.Core\Internal\ReplicationV2SegmentCodec.cs          （改：ValidateValueShape 提升为 internal 供恢复复用）
src\SiteWindows.Core\Internal\SqliteSyncConflictService.cs          （新：查询 + 四种 Writer 型恢复）
src\SiteWindows.Core\Contracts\Interfaces.cs                        （改：ISyncConflictService + OpenSyncConflictService）
src\SiteWindows.Core\Models\SyncConflictContracts.cs                （新：冻结公共合同）
src\SiteWindows.Core\SiteWindowsCoreFactory.cs                      （改：opener）
src\SiteWindows.App\MainWindow.xaml                                 （改：conflicts 导航 DataTemplate）
src\SiteWindows.App\ViewModels\MainViewModel.cs                     （改：conflicts 页 + MessageBox 确认委托 + 首进加载）
src\SiteWindows.App\ViewModels\SyncConflictViewModel.cs             （新：收件箱 VM）
src\SiteWindows.App\Views\SyncConflictPage.xaml / .xaml.cs          （新：页面）
tests\SiteWindows.Core.Tests\SchemaMigrationTests.cs                （改：1.7 断言 + 4 新迁移测试）
tests\SiteWindows.Core.Tests\ReplicationShadowWriterTests.cs        （改：1.7 断言）
tests\SiteWindows.Core.Tests\ReplicationV2MergeTests.cs             （改：1.7 断言 + 8 冲突持久化测试）
tests\SiteWindows.Core.Tests\SyncConflictServiceTests.cs            （新：16 阶段 C 测试 + 4 阶段 E 补充写点测试 + 1 对拍 = 21）
tests\SiteWindows.App.Tests\SyncConflictViewModelTests.cs           （新：14 fake-service VM 测试）
docs\测试输出\CR033-sync-conflict-tests.txt                         （新：门禁原始输出）
docs\验收记录\CR033-implementation-report.md                        （本文档）
```

## 二、schema 1.7 迁移

- `TargetSchemaVersion = "1.7"`；输入白名单增加 `1.6`；同一写门 + immediate transaction。
- `sync_conflicts` 20 列按冻结 DDL 逐字创建（含 op_a<op_b、winner/loser IN、winner<>loser、status/resolution CHECK 与默认值），两个索引精确列序。
- `AppliedChangeCount`：真实 1.6 副本迁移 = 1（仅 sync_conflicts 一步）；1.1 旧库一路 = 13；1.7 重跑 = 0。
- 注入 schema-version 最后写失败：表、索引、版本全部回滚到迁移前（触发器 `trg_inject_v17_fail`）。
- 迁移保持 `replication_v2_mode=shadow`，零 endpoint/baseline/authority meta。

迁移测试（SchemaMigrationTests +4）：精确 DDL 20 列顺序/类型/默认值/CHECK/PK、两索引列序、1.7 重跑幂等 AppliedChangeCount=0、最终版本写失败整体回滚。

## 三、冲突身份与持久化（merge 侧）

- `conflict_id = lower(SHA256(UTF8(tbl\nitem_id\nfield\nop_a\nop_b)))`，op_a/op_b 先按 `StringComparer.Ordinal` 排序（`ComputeConflictId` 内部自排序，不依赖调用者规范化）。
- `detected_at` 取该次 `ApplySegmentAsync` 的 `AppliedAt` 转 `+08:00`、`yyyy-MM-ddTHH:mm:ss.fffzzz`。
- op A/B 的 value/logical_version/origin_device_id 一律从 `replication_ops` 读取；winner/loser 沿用 CR-032 判定（lww 与 closed_state 均保留败方）。
- 幂等：同 pair 1 次/10 次/跨 peer 重放仍一行，不改首次 `detected_at`；resolved/dismissed 行不被重开。
- 已存在同 conflict_id 时完整核对 tbl/item_id/field/A/B 载荷三元组/winner/loser；任一不一致 → `OperationIdentityConflict` 整段回滚（篡改测试覆盖）。
- 冲突写入与 ops/领域/audit/field_versions 同事务，cursor 仍最后写；冲突插入失败、cursor 写失败均六面回滚。
- 反例三件套（顺序后继、stale 祖先、异字段）断言 `sync_conflicts=0`。

merge 测试（ReplicationV2MergeTests +8）：AB/BA 规范化一致性、幂等 1×/10×/跨 peer、resolved/dismissed 不重开、lww+closed_state 双载荷、冲突插入失败回滚、cursor 末写回滚、篡改载荷拒绝、假冲突反例。

## 四、Core 冲突箱与 Writer 恢复（SqliteSyncConflictService）

公共合同（SyncConflictContracts.cs）：`SyncConflictResolutionKind`（KeepWinner/ReapplyLoser/Custom/Dismiss）、`SyncConflictRecord`（20 列同序）、`SyncConflictResolutionRequest`、`SyncConflictResolutionResult`。`ISyncConflictService`：`ListOpenAsync`（只读、`detected_at DESC, conflict_id`）+ `ResolveAsync`。

- **keep_winner**：open → resolved/keep_winner/note/resolved_at；零业务/审计/ops 写。
- **dismissed**：open → dismissed/resolution=''/note/resolved_at；只从 open 收件箱隐藏，绝不删除。
- **reapply_loser / custom**（Core Writer 事务，写门 + 单一 immediate）：
  1. 重读冲突，非 open → 拒绝；
  2. 不信任 sync_conflicts 复制载荷：按 op_a/op_b 从 `replication_ops` 重读并逐字段核对（tbl/item_id/field/value_json 精确文本/logical_version/origin_device_id），任一缺失/不一致 → DomainInvariantViolation 回滚；
  3. 重读当前 `$entity` 寄存器，delete 态 → 拒绝（已归档行不得改动/复活）；
  4. reapply 取核对通过的败方 ops 载荷；custom 必须恰好一个合法 JSON 值；
  5. 1 MiB UTF-8 上限 + 复用 `ReplicationV2SegmentCodec.ValidateValueShape`；
  6. 目标与当前有效值相同 → 拒绝保持 open；
  7. `ReplicationCollector.AddRegister`（返回预分配 op_id）+ `SqliteReplicationJournal.FlushAsync` 落盘新本地 set op，base_op_id 由 journal 从当前 field version 自动写出；
  8. `SqliteReplicationV2DomainWriter.ApplyBatchAsync` 领域物化普通字段（不复制第二套业务 UPDATE 规则）；
  9. edit_log：source='win'、op='resolve_conflict'、old/new 紧凑 JSON、result='success'；
  10. 新 op 落盘且 field version 指向它后才把冲突改 resolved 并写 `resolution_op_id`；末写冲突状态，任一步失败全部回滚且冲突仍 open。
- 安全边界：`$entity` 冲突只允许 KeepWinner/Dismiss；timeline 拒绝；`items.status` 已闭环不得重开、未闭环不得借单字段直接闭环。

Core 测试（SyncConflictServiceTests 16 阶段 C 测试 + 4 阶段 E 补充写点测试 + 1 对拍 = 21）：查询排序/映射、Keep/Dismiss 零业务写、Reapply 落盘校验（新 op base=胜者、lv>胜者、field version 指向新 op、audit success）、Custom 精确 JSON、非法 JSON 拒绝、目标=当前拒绝、已解决拒绝、$entity 边界、closed-state 守卫、四表覆盖（recurrences rule / progress_nodes title / daily_logs sections JSON 文本列）、篡改载荷拒绝、删除态拒绝、五写点故障注入全快照回滚（5/5：业务、edit_log、replication_ops、replication_field_versions、sync_conflicts 状态末写——其中 status-last-write 在阶段 C 16 测试内，business/edit_log/ops/field_versions 为阶段 E 补充的 4 个）、两库对拍（同 pair conflict_id/载荷/winner/loser 一致；A 恢复败方产新 op 以 Core segment 投 B，业务值与 field version 收敛、无身份改变、无 relay loop）。

## 五、App 同步冲突收件箱

- 导航：系统组新增 `conflicts`「同步冲突」，复用 `IconIssue`；`MainViewModel.InitializeAsync` 经 factory `OpenSyncConflictService` 构造 VM，App 不引用 SQLite。
- `MainWindow.xaml` 增加 `SyncConflictViewModel → SyncConflictPage` DataTemplate；进入页面自动加载一次，刷新按钮手动。
- 页面：顶部 open 计数 + StatusText + IsBusy「处理中…」+ 刷新；错误栏；每卡片 table/item/field/detected_at、胜方/败方卡片各自 op id/value/version/origin（按 winner/loser 成对派生，不绑定 A/B 固定位）、四动作按钮。
- 确认：构造注入必填 `Func<string,bool> confirm`；MainViewModel 传 `MessageBox.Show(YesNo, Warning)`；仅 ReapplyLoser/Custom 确认，取消即返回 null、零调用、不移除不刷新。
- 失败：VM catch 设可理解 ErrorText/StatusText 并返回 null，不 rethrow（无 async-void 崩溃），行保留。
- 执行中 IsBusy 禁用全部动作防重入；成功后重载（该条消失）。
- `$entity` 条目禁用「恢复败方/自定义」，仍可保留/忽略。
- 自定义值多行 TextBox；空白/非法 JSON 时按钮禁用 + 提示。

VM 测试（SyncConflictViewModelTests 14，fake ISyncConflictService）：加载顺序透传/计数、刷新重载、加载失败、busy 防重入（慢 fake）、四动作成功刷新、取消两动作零调用、非法 JSON 禁用、失败不移除、$entity 禁用、winner=opB 时 value/opId/version/origin 四元组成对。

## 六、故障注入与对拍

- CR-032 游标末写故障注入：外层独立命令 ×10 轮，每轮测试内部 ×10 次 = 100 次，全绿。
- CR-033 resolution 冲突状态末写：外层独立命令 ×10 轮，10/10 全绿；每轮验证业务/审计/ops/field_versions/冲突全快照回滚 + integrity ok。
- **resolution 五写点故障注入（5/5 独立命中）**：业务写（items UPDATE）、edit_log 写（resolve_conflict insert）、replication_ops 写（新 op insert）、replication_field_versions 写（限定 tbl/item/field 的 INSERT trigger，journal UPSERT 同样先走 INSERT）、sync_conflicts 状态末写——各自独立 trigger 注入，均断言 11 表快照精确相等、冲突仍 open；不用"同事务理论上覆盖"替代。
- **两库对拍（共同基线 + 12 字段身份）**：单次 `BuildItemCreate` 的 createOps 原样 apply 到 A/B（同一共同基线）；并发对 a(pc-aaaaaaa1)/b(pc-bbbbbbb2) 明确不同 origin，各自 origin_seq/batch_id/created_at，base 都指向共同 owner base op；A 按 a→b、B 按 b→a（segment_id 显式不同）——A/B 的 conflict_id、op_a/op_b、双方 value/logical_version/origin_device_id、winner/loser 完全一致。A ReapplyLoser 后从 `replication_ops` 读取新 op 全 12 字段（op_id/origin_device_id/origin_seq/batch_id/tbl/item_id/field/kind/value_json/logical_version/base_op_id/created_at），以 `BuildOp` 原样构造、envelope deviceId 与 ApplyAsync peerId 使用实际发送 peer（A 的本地 device_id）投 B：B 落盘同一 op 12 字段逐字段等于 A，field_version 与业务值收敛；原 a/b 两条 op 在 B 的 12 字段身份与 A 完全一致；同 resolution 段重投后该 op 仍仅 1 行（无 loop/重复）。

## 七、门禁计数

| 项目 | 结果 |
|---|---|
| focused（ReplicationV2/SyncConflict/SchemaMigration/ReplicationShadowWriter） | 151/0/0 |
| Core 全量 | 299/0/0 |
| App 全量 | 58/0/0 |
| Core+App 合计 | 357/0/0 |
| Debug 全解决方案构建 | 0 warning / 0 error |
| Release SiteWindows.App 构建 | 0 warning / 0 error |
| 基线回归 | 310 项既有测试零回归，新增 47 |
| phone 03 / v1 契约（DataContractTests+PeerReplication 抽样） | 全绿 |

## 八、真实副本与保护文件

真实 CR-025 派生副本两阶段迁移（`git archive a4c6b269…177c` 归档 CR-032 源码构建临时 harness，不改源 scratch）：

```text
前置准备（归档 CR-032 Core 迁移 work\CR033\real-copy.db → real-1.6.db）：
  schema=1.6 / integrity=ok / first AppliedChangeCount=4 / second AppliedChangeCount=0

当前 CR-033 Core 迁移该 1.6 副本（real-1.7.db）：
  schema=1.7 / mode=shadow / integrity=ok
  sync_conflicts=0 / endpoint/baseline/authority meta=0 / v1 peer_cursor meta=0
  items=53
  first AppliedChangeCount=1（1.6→1.7 增量恰为 1）
  first SyncConflictsTableCreated=True
  second AppliedChangeCount=0（幂等）
```

保护文件 SHA256（开工前 = 提交前，全部一致）：

```text
console.db      5FA02A8C6F1E6C57B961B2408410792CFFC82C5B60081C4878BAD5739358B273
sealed baseline 0901A37F34A4F567DB9DD6CB6E2F0D15C2948C6F2F967EC5A5B995E959A2568F
CR-025 scratch  F0BB1BABFFF87EE470EA1C55D55334703F75FE3AE62467066C9DFC97A65AD931
```

## 九、设计 35 §7 自审

1. **哪些冻结句可能在测试全绿时被违背？** `op_a_id < op_b_id` 规范化（曾依赖调用者排序）；恢复不得信任冲突箱复制载荷（曾直接读 sync_conflicts 值）；删除态实体不得被单字段恢复复活（曾写死 entityDeleted:false）；resolution_op_id 必须先落盘后写状态。
2. **每个加了什么反例？** ComputeConflictId 内部 Ordinal 排序 + AB/BA 双库一致性；篡改 op_a_value_json/logical_version 后 Reapply 必须失败且全快照不变；先删实体（lv6 delete）再解析普通字段必须拒绝且 archived 不变；resolution 状态写故障注入证明 op/version 先于状态。
3. **哪些断言证明未发出禁止行？** 每拒绝用例断言 11 表快照前后一致；keep/dismiss 断言业务/edit_log/ops/field_versions 零变化；恢复成功断言新 op base=胜者、lv>胜者、field version 指向新 op、audit source='win'；失败断言冲突仍 open、resolution_op_id 为空。
4. **哪些集合在最终变异后重查？** 所有快照断言均为 before→mutate→fresh re-query；对拍在恢复后重新 SELECT B 业务值/field version/冲突 winner。
5. **哪些现场路径重新解析？** restored.db 与三份保护文件在开工前与提交前两次现场取 SHA256/大小；work\CR033 临时目录现场创建、用毕删除。
6. **是否有需设计裁决的偏差？** 阶段 D 三项纠偏（winner/loser 元数据成对派生、禁止 async-void rethrow、顶部状态栏）与阶段 C 四项纠偏（载荷核对、删除态判定、未读变量清理、原子顺序）均按设计方指示完成，无偏离冻结契约。

## 十、提交

单提交（逐文件 git add，未 push）：`CR-033 add durable conflict inbox and writer recovery`，hash 见最终回报。
