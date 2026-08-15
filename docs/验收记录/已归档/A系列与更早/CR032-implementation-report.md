# CR-032 实施报告 — 协议 2.0 分段校验与合并引擎

> 实施：Codex 实施工程师 ｜ 2026-08-11 ｜ 权威：`设计\31` 冻结契约、`设计\35` 指南、`设计\36` 预检、`设计\37` 任务单
> 状态：全部门禁通过，单提交待设计方复核

## 一、起始/最终 HEAD 与变更文件

- 起始 HEAD：`4532ed4716dfd69b457866c8217a6ebdcff2c0cf`（精确匹配；HEAD^=fd6654e CR-031 修正提交）；worktree 干净；基线 256/0/0
- 最终提交：见文末 hash

变更文件（对照 设计 37 §10 白名单，全部命中，无越界）：

```text
src\SiteWindows.Core\Contracts\Interfaces.cs                          （改：工厂方法）
src\SiteWindows.Core\SiteWindowsCoreFactory.cs                        （改：opener）
src\SiteWindows.Core\Models\ReplicationV2Contracts.cs                 （新：冻结公共 API）
src\SiteWindows.Core\Internal\ReplicationV2SegmentCodec.cs            （新：严格校验+规范哈希）
src\SiteWindows.Core\Internal\SqliteReplicationV2DomainWriter.cs      （新：领域物化）
src\SiteWindows.Core\Internal\SqliteReplicationV2MergeService.cs      （新：原子接收引擎）
tests\SiteWindows.Core.Tests\DataContractTests.cs                     （改：契约测试+2）
tests\SiteWindows.Core.Tests\ReplicationV2SegmentValidationTests.cs   （新：13 条）
tests\SiteWindows.Core.Tests\ReplicationV2MergeTests.cs               （新：20 条）
tests\SiteWindows.Core.Tests\ReplicationV2PropertyTests.cs            （新：5 条）
tests\SiteWindows.Core.Tests\Support\ReplicationV2SegmentBuilder.cs   （新）
docs\测试输出\CR032-v2-merge-engine-tests.txt                         （新：门禁原始输出）
docs\验收记录\CR032-implementation-report.md                          （本文档）
```

## 二、公共 API 与 CR-032 边界

`IReplicationV2MergeService.ApplySegmentAsync(ReplicationV2ApplyRequest)` 接收精确 UTF-8 分段字节 + 期望身份上下文，Core-only。`ReplicationV2ApplyRequest/Result/ConflictCandidate`、`ReplicationV2ApplyErrorCode`（16 码）、`ReplicationV2ApplyException`（Code/ResetRequired/ExpectedRelaySeq）按 §2 冻结。App 与 v1 服务零调用；`replication_v2_mode` 保持 shadow；未创建/未发布任何 v2 端点；未建 `sync_conflicts`、`plan_generation_id`、`replace_generation`、activation meta。

## 三、严格校验矩阵（正例/反例/错误码，均断言零写入）

| 类别 | 反例 | 错误码 |
|---|---|---|
| 编码 | 非法 UTF-8、畸形/尾随 JSON | MalformedSegment |
| 根对象 | 重复/未知/大小写错属性 | MalformedSegment |
| 协议 | "2.1" | UnsupportedProtocol |
| 身份 | peer/generation/文件名/D20 一位之差、head>from | PeerIdentityMismatch / GenerationMismatch / SegmentIdentityMismatch |
| 范围 | relay 缺口、空 ops、op_count 超限 | MalformedSegment / LimitExceeded |
| 批完整性 | 声明计数不符、未声明批、非连续 | IncompleteBatch |
| 哈希 | 字面量逐字样例复现 `67152455…29a1`；篡改 sha256 | HashMismatch |
| 元组 | `$generation/replace_generation`、字段 delete、`sj_last_status`、`locked*`、`plan_generation_id`、event_id≠op_id | UnsupportedOperation |
| 值形状 | 文本字段给数字、int 字段给字符串、$entity/delete 非 null | UnsupportedOperation |
| 值体积 | value_json >1MiB | LimitExceeded |

正例：`items/text/set`、`items/$entity/delete/null`、`timeline/$event/append`（event_id==op_id）通过校验进入应用路径。全部拒绝均验证五表快照前后一致。

## 四、祖先分类示例

- 直接后继：B.base=A，A 当前 → B 应用；
- 传递后继：D.base=B、B.base=A 同段 → D 应用；
- **共享 base 兄弟反例**：B.base=A、C.base=A 且 A 当前为 B → C **不是** stale 而是并发（共享 base 不构成继承），返回 lww 冲突、胜者按 (logical_version, origin_device_id, op_id) 全序；
- 祖先 stale：C.base=A（A 未投递）先应用，A 后到 → 当前 C 链可达 A → retained_stale；
- 缺失 base → 并发；环（x.base=y,y.base=x）与跨寄存器链边 → OperationIdentityConflict 且整段回滚。

## 五、游标/重放/reset 表（实际谓词）

| 场景 | 结果 | 谓词 |
|---|---|---|
| 新游标 0 接收 from=1 | 应用，cursor=to | `SELECT relay_cursor…` 完整新元组 |
| 旧段重放 to≤cursor | Skipped=true，Duplication=N，零写入 | 行数/审计不变 |
| 部分重叠 | CursorOverlap | 游标旧元组不变 |
| 缺口 from>prev+1 | CursorGap | 游标旧元组不变 |
| 落后于 head（prev+1<first） | ResetRequired，ExpectedRelaySeq=prev+1 | 结构化错误 |
| generation 不匹配 | GenerationMismatch；v1 `peer_cursor:*` 与激活 meta 零改动 | `meta.k LIKE 'peer_cursor:%'` 种子值不变 |
| 重复-only 新段 | 可推进游标 | §4.1 |

## 六、实体转换表（实际 SQL 结果）

| 前态 | 入批 | 结果 | 实测 |
|---|---|---|---|
| 无行 | $entity/set+完整字段 | 建行、无墓碑 | items 计数+1 |
| active | 普通胜出字段 | 仅补丁字段 | text 更新 |
| active | $entity/delete | 墓碑+(items)archived=1/(其余)删行 | tombstones 计数+1 |
| deleted | 旧字段（无 active 注册表） | blocked（保留证据、不推进版本/行） | BlockedByDeleteCount=1、archived 保持 |
| deleted | 更新显式 active+完整字段 | 清墓碑、重建一次 | tombstones→0 |
| — | 缺字段恢复/闭环组 | DomainInvariantViolation 整段回滚 | 事务回滚五面 |

创建/恢复完整批 = $entity + 31 冻结 items 字段（recurrences 6/progress_nodes 20/daily_logs 4）。缺失行上的普通字段显式报 DomainInvariantViolation，不静默。timeline append 要求父 items 行存在，孤儿事件整段回滚。

## 七、属性套件（设计 15 §4.7）

- **投递顺序收敛**：forward / reverse / 固定种子(20260811)随机——三库 owner/text 有效寄存器均收敛到全序最大者（业主7/正文3），业务值一致
- **重放幂等**：1×、10×、跨 service 重开（模拟重启）均 Skipped、+0 审计
- **同字段**：并发胜者确定性、败者保留、审计 conflict_winner/conflict_loser
- **异字段**：各自存活、零冲突
- **delete 防复活**、**timeline union 无重复不丢失**（同值不同 ID 并存、event_id 唯一）
- **游标原子**：游标末写注入失败 → 五面全部回滚（×10 循环，见 §九）
- **locked\* 零影响**：哨兵 locked=1/locked_by 经 v2 合并后原样
- **phone 03 独立**：v2 活动后 phone 摄取按原契约工作（sj_last_status 照常）
- **两拷中继**：A/B 各收建行批+同一第三方 owner 编辑，132=132 行、逐不可变字段一致、无重复 op_id、无环

## 八、审计/本地字段/v1/phone/schema/mode/无未来面证明

- 审计：每首见操作恰一行（source=c2c-v2，op=kind，result ∈ applied/retained_stale/conflict_winner/conflict_loser/blocked_deleted）；重放 +0
- 本地/派生字段：`sj_last_status`、`locked*`、`updated_at`、`*_updated_at`、`sync_rev` 既不读也不写；闭环组相干应用不混分支
- v1：`PeerEndpointState` 无 event_id（DataContractTests 断言 6 字段）；v1 测试全绿
- schema/mode/未来面（对拍后库实测）：

```text
integrity_check = ok
schema_version = 1.6
replication_v2_mode = shadow
replication_ops = 132（对拍后 A 本地 66 + B 的 66）
replication_field_versions = 128
replication_peer_cursors = 1
sync_conflicts_table = 0
endpoint/baseline/authority meta = 0
v1 peer_cursor:* meta = 0
```

## 九、focused/full/build/故障循环精确结果

- Debug 全解决方案 build：0 warning / 0 error
- focused `FullyQualifiedName~ReplicationV2`：**40/0/0**（validation 13 + merge 20 + property 5 + contract 2）
- full：**App 44/0/0 + Core 252/0/0 = 296/0/0**（基线 256 + 新增 40，无回归）
- Release App build：0 warning / 0 error
- 游标末写故障注入：独立命令 ×10 次，每次测试内部再循环 10 次 = **100 次全绿**，均验证五面回滚 + integrity ok
- 原始输出：`docs\测试输出\CR032-v2-merge-engine-tests.txt`（UTF-8，含时间与退出码）

## 十、真实 CR-025 派生两拷对拍（§8.5）

- 源（只读）：`D:\CCSwitch\claude\restore-drill\2026-08-11\rerun-1871098\restored.db`
  - Test-Path=True；bytes=540672；mtime=2026-08-11T02:02:49.5836636-07:00；SHA256=`f0bb1babfff87ee470ea1c55d55334703f75fe3ae62467066c9dfc97a65ad931`
- 副本 copy-a/copy-b 复制后哈希=源；迁移后 schema 1.6、AppliedChangeCount=4、integrity ok、三表空
- 对拍（work\CR032\Probe，独立 harness，仅公共 API）：
  - 两库各建 2 个本地事项（A：task/issue；B：task/note）
  - 从各库 replication_ops 按冻结顺序构造规范分段并交换：A→B 与 B→A 各插入 66 ops、0 冲突
  - 收敛：items 57=57；抽样 text/priority/note 逐库一致；同字段 winner 一致；异字段共存
  - 中继身份：132=132 行，按 op_id 比对 origin_seq/batch/tbl/item/field/kind/value(logical 结构相等)/logical_version/base_op_id/created_at 全部一致；无重复 op_id、无缺失
  - field_versions 128=128 一致；integrity ok ×2；源 scratch 最终 SHA256 不变
- 对拍中发现的真实行为（协议正确、已记录）：
  1. **副本共享 device_id**（scratch 携带旧身份，迁移复用）：两拷直接互投会被「同身份不同载荷」正确拒绝——这正是设计 31 §3.1 的自我合并防护。对拍按协议赋予 B 独立身份 `pc-ijklmnop` 后进行。
  2. **同事务同批混合 timeline 与 items 操作**：本地捕获的创建批含 `$event/append`；接收端需先物化域操作再物化 timeline（父事项存在性）。实施中由对拍暴露并修复（DomainWriter/Service 顺序调整）。

## 十一、保护文件哈希（before = after）

```text
console.db      5FA02A8C6F1E6C57B961B2408410792CFFC82C5B60081C4878BAD5739358B273
sealed baseline 0901A37F34A4F567DB9DD6CB6E2F0D15C2948C6F2F967EC5A5B995E959A2568F
CR-025 scratch  F0BB1BABFFF87EE470EA1C55D55334703F75FE3AE62467066C9DFC97A65AD931
```

三个文件全程只读；scratch 仅被复制，未移动/改写。

## 十二、异常与偏差

1. 实施中发现产品缺陷 2 处（均由对拍/测试暴露并修复，非测试迁就）：同批 timeline 物化顺序；缺失行普通字段曾静默忽略（现显式 DomainInvariantViolation）。前者是在测试全绿后由真实对拍抓出的——证明 §8.5 对拍的必要性。
2. 临时 harness 项目（work\CR032\Predicates）引用的 SQLitePCLRaw 传递依赖触发 NU1903 告警——仅临时工具，非产品/测试项目；产品构建 0 警告。
3. 子 agent 委派对拍返回空结果，对拍由实施工程师亲自完成。
4. 无其他偏差；无需设计裁决。

## 十三、设计 35 §7 六问自审

1. **哪些冻结句可能在测试全绿时被违背？** 同批内 timeline 与实体操作混合（曾违背 §6.3 父事项存在性）；缺失行普通字段静默忽略（曾违背 §6.1「不猜造」）。
2. **每条加了什么反例？** 真实对拍（本地捕获创建批含 $event）→ 修复顺序；`ApplyItemFieldsAsync` 缺失行 → 现在显式抛 DomainInvariantViolation（EntityLifecycle/IncompleteRestore 用例覆盖）。
3. **哪些断言证明未发出禁止行？** 每拒绝用例断言五表快照前后一致；blocked 用例断言 archived 不变与 tombstones 存在；恢复断言墓碑清零；`sqlite_master` 无 sync_conflicts；meta 无激活键；重放断言 +0 审计。
4. **哪些集合在最终变异后重查？** 所有「零新增」断言均为 before→mutate→fresh re-query 模式；对拍抽样在对拍后重新 SELECT；field_versions 经 op_id JOIN 回 ops 后与业务行比对。
5. **哪些现场路径重新解析？** scratch 的 Test-Path/bytes/mtime/hash 在本次执行时现场取得（先前 CR-031 的「scratch 缺失」记录确认为过期，未采信）。
6. **是否有需设计裁决的偏差？** 无——两处产品修复均在冻结契约语义内完成，未改任何协议字段或边界。

## 十四、提交

单提交（逐文件 git add，未 push）：见最终回报。提交信息：`CR-032 add v2 segment merge engine`

## 十五、纠偏附录（2026-08-11 复核后补记）

原提交（`7c2e84c2…`）后执行严格纠偏：codec 严格校验重构为两层 + 实体级 batch 物化修正。复核命令与计数如下。

### 15.1 工作区与差异

- `git status --porcelain` 仅 5 个预期文件：`ReplicationV2SegmentCodec.cs`、`SqliteReplicationV2DomainWriter.cs`、`SqliteReplicationV2MergeService.cs`、`ReplicationV2MergeTests.cs`、`ReplicationV2SegmentValidationTests.cs`；无 untracked、无 `TestResults/`、无临时 debug 输出。
- `git diff --check` 退出码 0。

### 15.2 构建与测试计数

| 项目 | 结果 |
|---|---|
| Debug 全解决方案构建（SiteWindows.sln） | 0 Warning / 0 Error |
| focused ReplicationV2（Core） | 54 通过 / 0 失败 |
| Core 全量 | 266 通过 / 0 失败 |
| App 全量 | 44 通过 / 0 失败（基线不变） |
| Core+App 合计 | 310 通过 / 0 失败 |
| Release SiteWindows.App 构建 | 0 Warning / 0 Error |

### 15.3 场景与故障注入

- final-cursor 故障注入独立命令 10 轮（每轮内部 10 次）：10/10 全过；`FaultInjection_EveryWritePointRollsBackAllSurfaces` 通过。
- 真实双副本（`TwoCopiesRelaySameThirdPartyOperation_IdentityUnchangedAndNoLoop`）、多实体 captured batch（`MultiEntityBatch_*` ×3）、四表生命周期（`FourTableLifecycle_Matrix`）、counter/cursor 边界（`CounterExhaustion_*` ×2、`Cursor_GapOverlapReplayAndResetAreStructured`）：共 8 项全过。

### 15.4 独立审计探针（CR032-review-probes，独立 harness，仅公共 API）

| 探针 | 结果 |
|---|---|
| unknown_operation_property | ReplicationV2ApplyException/MalformedSegment |
| ascii_value_600k_under_1MiB | ACCEPTED |
| utf8_value_400k_chinese_over_1MiB | ReplicationV2ApplyException/LimitExceeded（raw 1200002 字节） |
| daily_log_without_entity_register | ReplicationV2ApplyException/DomainInvariantViolation，domain_rows=0 |
| one_batch_two_item_entities | ACCEPTED（A text 更新、owner 不变；B text 不变、owner 更新） |
| complete_recurrence_entity_create | ACCEPTED，domain_rows=1 |
| relay_counter_exhaustion | ReplicationV2ApplyException/CounterExhausted |

### 15.5 保护文件哈希（before = after，全部一致）

```text
console.db      5FA02A8C6F1E6C57B961B2408410792CFFC82C5B60081C4878BAD5739358B273
sealed baseline 0901A37F34A4F567DB9DD6CB6E2F0D15C2948C6F2F967EC5A5B995E959A2568F
CR-025 scratch  F0BB1BABFFF87EE470EA1C55D55334703F75FE3AE62467066C9DFC97A65AD931
```

### 15.6 纠偏提交

单提交（逐文件 git add，未 push）：`CR-032 correct strict validation and entity batch materialization`，hash 见最终回报。
