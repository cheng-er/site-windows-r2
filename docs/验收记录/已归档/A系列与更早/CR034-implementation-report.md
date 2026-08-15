# CR-034 年度计划代际屏障实施报告（阶段 F，pre-commit）

## 1. 结论与提交状态

CR-034 的 schema 1.8、年度完整 generation batch、v2 原子替换、普通节点代际屏障、本地/v1 兼容入口、冲突限制、真实副本收敛与故障回滚均已实现并通过最终门禁。完整 diff 已复核，未发现 wire 属性、`replication_ops` schema、App/API/factory/envelope 或主设计文档漂移。

- starting HEAD：`4cbf0296a07673e00f1e7619670ac6f3d23b9a0a`
- 当前 HEAD：`4cbf0296a07673e00f1e7619670ac6f3d23b9a0a`
- staged：0；push：未执行；CR-035：未开始
- 提交状态：按冻结任务单 §13，尚未收到精确的“阶段 F 可提交”，因此当前有意保持未暂存、未提交状态，不能伪报 clean tree/最终 commit hash。
- 计划的唯一提交信息：`CR-034 add annual plan generation barrier`
- commit hash 与提交后 clean-tree 结果必须在设计方审查本报告和完整 diff、明确放行后由 `git rev-parse HEAD` / `git status --short` 现场给出；commit 不能在自身内容中自引用自己的 hash。

### 精确文件清单

产品（11）：

```text
src\SiteWindows.Core\Models\Records.cs
src\SiteWindows.Core\Internal\SqliteSchemaMigrator.cs
src\SiteWindows.Core\Internal\SqliteQueryService.cs
src\SiteWindows.Core\Internal\SqliteProgressImportService.cs
src\SiteWindows.Core\Internal\SqliteProgressNodeWriter.cs
src\SiteWindows.Core\Internal\SqlitePeerMergeService.cs
src\SiteWindows.Core\Internal\ReplicationV2SegmentCodec.cs
src\SiteWindows.Core\Internal\SqliteReplicationJournal.cs
src\SiteWindows.Core\Internal\SqliteReplicationV2MergeService.cs
src\SiteWindows.Core\Internal\SqliteReplicationV2DomainWriter.cs
src\SiteWindows.Core\Internal\SqliteSyncConflictService.cs
```

测试/支持（11）：

```text
tests\SiteWindows.Core.Tests\DataContractTests.cs
tests\SiteWindows.Core.Tests\SchemaMigrationTests.cs
tests\SiteWindows.Core.Tests\ProgressImportServiceTests.cs
tests\SiteWindows.Core.Tests\ProgressNodeWriterTests.cs
tests\SiteWindows.Core.Tests\PeerReplicationServiceTests.cs
tests\SiteWindows.Core.Tests\ReplicationV2SegmentValidationTests.cs
tests\SiteWindows.Core.Tests\ReplicationV2MergeTests.cs
tests\SiteWindows.Core.Tests\SyncConflictServiceTests.cs
tests\SiteWindows.Core.Tests\Support\ReplicationV2SegmentBuilder.cs
tests\SiteWindows.Core.Tests\ReplicationV2GenerationTests.cs
tests\SiteWindows.Core.Tests\ReplicationShadowWriterTests.cs
```

证据（2）：

```text
docs\测试输出\CR034-plan-generation-tests.txt
docs\验收记录\CR034-implementation-report.md
```

全部位于冻结任务单 §9 白名单；`ReplicationV2PropertyTests.cs` 虽在允许清单内但无需修改。

## 2. Schema 1.8 与迁移证据

精确 DDL：

```sql
ALTER TABLE progress_nodes
  ADD COLUMN plan_generation_id TEXT NOT NULL DEFAULT '';

CREATE INDEX idx_progress_nodes_generation
  ON progress_nodes(plan_generation_id, id);
```

- 精确 1.7 派生基线：`MigrateAsync_FromV17Baseline_*` 证明首次 `AppliedChangeCount=1`，`schema_version=1.8`，列 `TEXT NOT NULL DEFAULT ''` 且非 PK，索引唯一键序为 `(plan_generation_id, id)`；第二次运行 `AppliedChangeCount=0`。版本末写、畸形同名列、错误索引顺序/排序/第三列/NOCASE 等反例均保持 1.7 并整体回滚。
- 既有节点迁移后 `plan_generation_id=''`；`ProgressNode.PlanGenerationId` 仅供 Core 内部读取并标注 `[JsonIgnore]`，v1 JSON 精确字段集不变。
- CR-025 真实派生源：`D:\CCSwitch\claude\restore-drill\2026-08-11\rerun-1871098\restored.db`，源 schema 1.5、157 个 `progress_nodes`、device `pc-h238uytn`。探针只复制源字节到 ignored `work\CR034`，每台机器再调用真实 `CreateMigrator(...).MigrateAsync()` 到 1.8；随后真实年度导入、v2 正反顺序和第三方 relay 均通过，`PRAGMA integrity_check=ok`。
- 迁移/年度入口保持 `replication_v2_mode=shadow`；endpoint/baseline/authority meta 数为 0；既有 v1 `peer_cursor:*` 不新增、不改写。

## 3. Marker、value 与 batch 正负验证

| 验证面 | 正例 | 反例 | 精确错误码/边界 |
|---|---|---|---|
| marker tuple | `progress_nodes/$plan/$generation/replace_generation` | table/item/field/kind 任一变化 | `UnsupportedOperation` |
| marker generation | JSON string，`[0-9a-f]{32}` | 空、短、大写、number、null | `UnsupportedOperation` |
| marker value | 恰有 `plan_generation_id`、`node_ids` | 未知/重复属性、错误大小写、非对象 | `UnsupportedOperation` |
| `node_ids` | 可空字符串数组；每项非空、非 `$` 前缀、UTF-8 ≤128B、唯一 | 非数组、非字符串、重复、超长、`$` ID | `UnsupportedOperation` |
| 普通代际锚 | `progress_nodes/<非$ id>/plan_generation_id/set` + 32 位小写 hex | 其他表/item/kind/value | `UnsupportedOperation` |
| 完整 replacement batch | 恰 1 marker；每声明节点 `$entity/set` + 21 个精确字段；同 batch/origin/lv/created_at | 缺/双 marker、缺 entity/字段、重复寄存器、锚与 marker 不同、混入其他表 | `DomainInvariantViolation`，写门前零写入 |
| 集合外节点 | 仅 `$entity/delete null` | 普通字段或 `$entity/set` | `DomainInvariantViolation` |
| 身份/祖先图 | 同身份同载荷；同寄存器无环 base 链 | 同身份异载荷、多锚/非法锚、cycle、cross-register | `OperationIdentityConflict`，整段回滚 |
| 上限 | operations ≤10,000；value ≤1 MiB；segment ≤16 MiB | 任一超限 | 本地 preflight `InvalidOperationException`；wire `LimitExceeded` |

所有结构验证先于数据库接触；普通同代 create 的 generation anchor（无 marker）不会被误当 replacement batch。

## 4. Generation batch 计数

设声明节点数为 `N`，发送端已知且不在新集合的显式删除数为 `D`：

```text
operations = 1 marker + N × (1 $entity/set + 21 field/set) + D × $entity/delete
           = 1 + 22N + D
```

实际样本：

- 两节点真实败代批：`1 + 22×2 + 157 = 202` ops。
- 一节点真实 winner 批：`1 + 22×1 + 157 = 180` ops。
- 本地当前代新增节点的完整 create batch：`1 $entity + 21 fields = 22` ops；legacy 无 marker 时为 `$entity + 20 fields = 21`，绝不发送空 generation 锚。
- 败代离线 `update + add + delete`：`1 + 22 + 1 = 24` ops。

同一年度 batch 共用 `batch_id`、`logical_version`、`created_at`，并按冻结 ordinal 分配 origin sequence；每次导入（即便内容相同或恢复旧计划）都使用新的随机 32-hex generation，不复用旧 ID。

## 5. 代际锚解析示例

| 路径 | 证据与结果 |
|---|---|
| 同批 sibling | 同 node/batch 唯一 `plan_generation_id/set` 直接给出归属；合法同代完整 create/restore 写物理 generation 与 22 个 FV。 |
| direct base | 普通字段的 `base_op_id` 指向带 sibling 锚的上一 op；解析为 current 后应用，物理值/FV/audit/cursor 全部重查。 |
| transitive base | 两跳 base 链经第三方 peer relay 仍解析到原锚；relay 保留 origin identity，重复段零重复物化。 |
| missing/empty base | 当前代存在时解析为 unknown，operation 仅 `retained_stale`；业务行、tombstone、node FV、冲突均不变。 |
| cycle | `OperationIdentityConflict`；12 表快照前后逐行相等。 |
| cross-register | 链上 `(tbl,item_id,field)` 改变即 `OperationIdentityConflict`；不得降级猜测。 |

当前 generation 只从 `replication_field_versions('progress_nodes','$plan','$generation')` 指向的 marker op payload 读取，绝不从业务行猜测。

## 6. Winning、losing 与 concurrent generation

- successor 胜、ancestor/stale 败；真并发只按 `(logical_version, origin_device_id, op_id)` 冻结总序，generation 字符串不参与比较。
- winner：首次 immutable ops 原身份落库；完整替换 node set/21 字段；物理 generation、marker/node FV 指向 winner；清声明节点 tombstone；删除 receiver-only/显式旧节点；audit、冲突、cursor 在同一事务，cursor 最后。
- loser：首次 ops 和逐 op audit/cursor 保留以便 relay；marker 为 `conflict_loser`/`retained_stale`，子 op 为 `retained_stale`；业务行、tombstone、node FV 均不改变。
- 真并发恰一条 `progress_nodes/$plan/$generation` 冲突，`field<>'$generation'` 的 generation 风暴计数为 0。`reapply_loser/custom` 被拒绝且冲突保持 open；`keep_winner/dismiss` 可用。
- 正序与反序独立库最终在 current generation、node set、21 字段、物理 generation、marker/node FV、冲突 winner/loser 和 immutable op 身份上收敛。`relay_seq` 是接收侧到达序号，不作为跨库 immutable 收敛字段。
- 固定 property seed `20260811` 跑 10 轮 forward/reverse、dup-head/dup-tail、restart、second-peer 组合，最终 1/0/0。
- 第三代恢复用全新 generation C（base 指向当前 B marker）重新导入 A 内容；不是冲突 reapply，旧冲突证据保持 open。

## 7. 旧代 update/create/delete 不复活谓词

代际 barrier 在普通 `ClassifyAsync`/LWW/entity materialization 之前：

```text
current_generation != null
AND operation.tbl = 'progress_nodes'
AND resolved_operation_generation != current_generation
=> outcome = retained_stale; continue
```

最后 mutation 后重新查询的 SQL/状态谓词包括：

```sql
SELECT COUNT(*) FROM progress_nodes WHERE id IN (<旧代 create/delete/update 目标>);
SELECT * FROM progress_nodes ORDER BY id;
SELECT * FROM tombstones WHERE tbl='progress_nodes' ORDER BY id;
SELECT * FROM replication_field_versions ORDER BY tbl,item_id,field;
SELECT COUNT(*) FROM sync_conflicts WHERE tbl='progress_nodes' AND field<>'$generation';
SELECT result FROM edit_log
WHERE source='c2c-v2' AND item_id=<目标节点> AND field=<目标字段>
ORDER BY id DESC LIMIT 1;
SELECT relay_cursor FROM replication_peer_cursors WHERE peer_id=<sender>;
```

断言结果：旧代高 logical-version update 不改物理值/FV；旧代 create 不建行、不清 tombstone；旧代 delete 不删 current 行、不写 tombstone；同代节点已被本代 `$entity/delete` 后，普通字段受 entity-delete barrier，不能复活。

## 8. Receiver-only 清除与原子写面

- `progress_nodes.id NOT IN marker.node_ids` 的本地独有行全部删除；tombstone 的 `deleted_at/by_device` 精确使用 marker `created_at/origin_device_id`。
- receiver-only 删除不伪造 `replication_ops`/FV；历史 op/FV 可保留，后续由 generation barrier 阻止旧代物化。
- 声明节点的 `$entity + 21 fields` FV 逐一 join 到 batch 内对应 op；marker FV 指向 marker。现有同 ID 行只覆盖冻结字段并保留本机 `locked/locked_at/locked_by`，新行使用 schema 默认。
- wire 中显式 delete 与 receiver-only delete 均写 marker 身份 tombstone；只有 wire 真实 op 进入 `replication_ops`。
- 写面顺序由同一 immediate transaction 覆盖：op insert → domain delete/insert → FV → audit → conflict → cursor。ops/domain/FV/audit/conflict/cursor 六面 trigger 注入及 cursor-last 独立循环均证明 12 表快照、`PRAGMA integrity_check` 与同段重试。

## 9. 本地 import、Writer、v1 与兼容面

- 年度 import 在原 write gate/immediate transaction 中完成解析、ID/`$`/limit preflight、新 generation、clear/tombstone/完整 insert、年度 audit、marker+完整 node ops、FV；generation FV 最后写失败测试证明整事务回滚，删除 trigger 后同一导入成功。
- `AddLocalNodeAsync`：有 current marker 时物理列写 current、完整 create batch 发 generation anchor；无 marker 时保持 legacy `''` 且不发非法锚。
- `UpdateNodeAsync`/`DeleteNodeAsync` 不重发 `plan_generation_id`，沿字段/entity base 链继承；patch 模型没有可编辑 generation 属性。
- v1 create 归属 current 并发锚；v1 update 保留本机物理 generation，不接受远端覆盖；v1 JSON 字段集合无 `plan_generation_id`。
- phone 03 fixture/envelope 与既有 v2 埋点包含在 writer/peer/merge 35/0/0 及最终 Core/App 门禁中。
- generation replacement 不读取、比较、传输或显式赋值 `locked*`、`sj_last_status`；年度导入/迁移不新增 endpoint/baseline/authority meta 或 `peer_cursor:*`。

## 10. 双拷、收敛与 relay identity

保护源和 disposable work 副本：

| 用途 | 路径 | 长度 | mtime UTC | SHA-256 |
|---|---|---:|---|---|
| CR-025 保护源 | `D:\CCSwitch\claude\restore-drill\2026-08-11\rerun-1871098\restored.db` | 540672 | `2026-08-11T09:02:49.5836636Z` | `F0BB1BABFFF87EE470EA1C55D55334703F75FE3AE62467066C9DFC97A65AD931` |
| 真实探针副本 | `D:\CCSwitch\claude\site-windows-r2\work\CR034\restored-e-copy.db` | 540672 | `2026-08-11T09:02:49.5836636Z` | `F0BB1BABFFF87EE470EA1C55D55334703F75FE3AE62467066C9DFC97A65AD931` |

每次探针只在 `work\CR034\e-probes\<unique>\` 内从副本创建并最终删除 A/B 数据库。F 将探针改为双模式：默认生成自包含 v1.1 源；只有显式 `CR034_REAL_PROBE_SOURCE=work\CR034\restored-e-copy.db` 才使用真实 work 副本；路径必须严格位于 work、文件及祖先目录均不得为 reparse point，非法路径硬失败且不静默 fallback。默认、真实、真实路径硬化复跑均 3/0/0，TRX 记录 mode/path/hash。

收敛计数：败代 202 ops 全 retained 并产生恰 1 generation 冲突；winner 180 ops 首见应用；败代离线 24 ops 首见落盘且 24 retained，四个 domain/FV/conflict 快照不变；winner 段回传时 180 首见、既存 relay 身份均 duplicate/skipped。winner 普通 edit 经第三方 `pc-r0000003` relay 后，以下 12 列逐字段全等：`op_id, origin_device_id, origin_seq, batch_id, tbl, item_id, field, kind, value_json, logical_version, base_op_id, created_at`；接收业务值/FV 生效、第三方 cursor=1。

## 11. 最终门禁与原始输出

所有正式 F 命令均由 `work\CR034\f-runner.ps1` 记录命令、workdir、起止时间、duration、stdout/stderr 和真实 process exit code；runner 自测逐字结果为 `cmd /c exit 7 -> EXIT CODE : 7`、`cmd /c exit 0 -> EXIT CODE : 0`，原件为 `work\CR034\f-runner-selftest-transcript.txt`。

| 门禁 | 精确结果 |
|---|---|
| fresh Debug solution build | 0 warning / 0 error |
| focused Generation + ProgressImport + SchemaMigration | 176 passed / 0 failed / 0 skipped |
| Core 全量 | 489 / 0 / 0 |
| App 全量 | 58 / 0 / 0 |
| Release App build | 0 warning / 0 error |
| CR-032 cursor final-write 外层 10（每测试内部 10） | 10× 1/0/0，内部共 100 次 |
| CR-033 resolution last-write 外层 10 | 10× 1/0/0 |
| CR-034 generation cursor-last 外层 10 | 10× 10/0/0，DataRow 0..9 共 100 次 |
| CR-034 annual generation-FV last-write 外层 10 | 10× 1/0/0 |
| property seed 20260811 | 1/0/0 |
| `git diff --check` | exit 0 |

tracked 原始输出：`docs\测试输出\CR034-plan-generation-tests.txt`（完整 F transcript，包含有效结果及如实保留的失败尝试）；独立 TRX/stdout/stderr 位于 ignored `work\CR034\results-f\`。

## 12. 数据安全 witness

最终有效 witness 是 transcript 中 `2026-08-11T22:34:13.3213034-07:00` 开始、runner exit 0 的 exact-literal audit：

| 保护对象 | Test-Path | 长度 | mtime UTC | SHA-256（前后相同） |
|---|---:|---:|---|---|
| `D:\CCSwitch\claude\site-console\data\console.db` | True | 532480 | `2026-08-10T23:18:28.9977698Z` | `5FA02A8C6F1E6C57B961B2408410792CFFC82C5B60081C4878BAD5739358B273` |
| `D:\CCSwitch\claude\site-console\data\M5开跑前底档-2026-08-10.db` | True | 446464 | `2026-08-10T00:47:30.5426820Z` | `0901A37F34A4F567DB9DD6CB6E2F0D15C2948C6F2F967EC5A5B995E959A2568F` |
| `D:\CCSwitch\claude\restore-drill\2026-08-11\rerun-1871098\restored.db` | True | 540672 | `2026-08-11T09:02:49.5836636Z` | `F0BB1BABFFF87EE470EA1C55D55334703F75FE3AE62467066C9DFC97A65AD931` |

同一 audit 还证明：work 副本 hash 相同；staged=0；Core/App 根 `TestResults` 均不存在；`e-probes=0`；F0 hold 不存在；已知 Temp runner/diff helper 全部不存在。保护源只做 `Get-Item/Get-FileHash`，从未作为写库打开。

## 13. 设计 35 §7 六问

1. **哪些冻结句子可能在旧测试全绿时仍被违反？** 主要是：generation ID 被误作排序键；barrier 晚于 LWW；败代推进 node FV/复活；receiver-only node 未清；完整 replace 退化为 diff；current create 缺 generation anchor；`$generation` 被普通冲突恢复；真实探针硬编码 ignored 副本；cursor/FV 末写未整事务回滚。
2. **每句增加了什么反例？** 正反并发且故意让 generation 字符串序与 tuple winner 相反；旧代高 lv update/create/delete；loser-before/after/dup/restart/second-peer；不同 node set 与 receiver-only；每次相同内容年度导入仍新 generation；残缺/败锚 create DVI；reapply/custom 拒绝；副本缺失 F0 2F/1P 后双模式；六写面及四组外层 10 fault loops。
3. **什么断言证明禁止行未发出？** `replication_ops` 仅含 wire op_id；receiver-only 无伪造 op；legacy add 无 `plan_generation_id` op；update/delete 不重发 anchor；`sync_conflicts WHERE field<>'$generation'=0`；endpoint/baseline/authority 与新增 `peer_cursor:*` 计数为 0；v1 JSON 无 generation 字段。
4. **哪些集合在最后 mutation 后重查？** 12 表全表快照、`progress_nodes`、tombstones、`replication_field_versions`、`replication_ops`、apply audit、sync conflicts、peer cursors、meta 与 `PRAGMA integrity_check`；测试不复用 mutation 前缓存对象作为“无写入”证据。
5. **哪些 live path 是现场重新解析的？** 生产 console、sealed baseline、CR-025 restored 源均由最终 safety script 现场构造/精确 `LiteralPath` 解析；probe repo/work root 从运行时 `SiteWindows.sln` 向上定位；真实 probe source 从显式环境变量重新 canonicalize 并检查 reparse 链。
6. **是否有偏差需要 commit 前设计裁决？** 没有产品/协议偏差需要新裁决；唯一待裁决事项是冻结流程本身要求的 pre-commit diff 放行。未收到“阶段 F 可提交”前不得提交。

## 14. 异常、真实缺陷与裁决

### 实施中暴露并修复的真实缺陷

- D1：generation marker reader 接受损坏 payload、replay identity guard 可绕过；补精确 reader 与数据库内 batch identity guard。
- D2/D3：临时安全门阻止真实 replacement/ordinary barrier；补原子 winner/loser、resolver、barrier、完整 create/restore 与同段 ordering。
- E：本地/v1 create 缺 generation anchor/物理 generation（真实红 6/23）；补 Writer 与 v1 merge create，update/delete 继续通过 base 链继承。
- F：TwoCopyProbe 硬依赖 ignored `restored-e-copy.db`，在干净 checkout 不可移植。有效 pre-fix 红灯为 2 failed / 1 passed、test/runner exit 1；修为严格双模式并保留真实 work-copy 覆盖。

### 非产品失败与证据异常（全部如实保留）

- D4b 初始红灯全部归因于 batch/device/relay cursor/arrival-order oracle 等测试装配，修正后未改产品即 114/0/0；没有用夹具假红制造产品改动。
- 早期 F 独立 review 会话写了仓外 Temp diff，并运行 build/test，违反严格只读范围；会话结果作废，Temp 已清理，最终结论来自根代理完整 diff 审查与正式 runner。
- runner 早期 pipeline/`ErrorActionPreference` 把 native 非零归一为 0/1；修复后以 child process `ExitCode` 为唯一事实源，并通过精确 7/0 自测。
- 一次清空 artifacts 后的 `--no-build` F0 未执行有效测试，归档为 `work\CR034\f-invalid-prebuild-attempt-transcript.txt`，不作为证据；随后 fresh build 重取真实 2F/1P、exit 1。
- 有效 F0 红 TRX 后来被同名 green rerun 覆盖，不能伪造恢复；原始失败命令、2F/1P、异常栈、`F0_TEST_EXIT=1`、runner exit 1 完整保留在 tracked transcript。覆盖后的绿 TRX 改名为 `f-portability-missing-copy-green.trx`，报告以 transcript 的有效红块为权威。
- safety audit 先后出现无 BOM 中文路径 mojibake（错误 `exists=False`）、`M5*` 匹配两个文件（exit 1）、char-array cast 插入空格（exit 1）。这些块均不是有效 witness，也未触碰源；最终用 `-join` 构造精确 sealed 名称并取得 §12 的 exit-0 witness。

没有 silent fallback、吞异常、假绿或弱化旧断言；无需产品设计裁决。当前唯一剩余动作是设计方完整 diff 审查与明确提交授权。
