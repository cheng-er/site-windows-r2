# B2 实施报告：审计批次与关联语义

日期：2026-08-12
工作树：`D:\CCSwitch\claude\site-windows-r2`

## 交付结果

B2 已实现 `edit_log.batch_id` 的 1.8 → 1.9 迁移、审计 change-set 查询与展示、对象时间线/全局活动共用查询模型、`linked_node=id` 软链接语义和年度导入影响预览；并完成 CR-034 F1--F7。

### 数据与迁移

- schema 目标版本为 `1.9`。
- `edit_log.batch_id` 精确为 `TEXT NOT NULL DEFAULT ''`；`MigrationResult.EditLogBatchIdAdded` 仅在实际 ALTER 时为真。
- 迁移以精确 `PRAGMA table_info(edit_log)` 检查列形状。缺列时执行唯一 ADD COLUMN；已有列的 type/notnull/default/pk 任一不符会在版本写入前失败，不尝试修复畸形结构。
- 所有迁移步骤仍在同一事务中；测试覆盖重复执行、结构异常和 ALTER/版本写失败回滚。

### 审计批次与 change set

- `AuditLogEntry`、`AuditLogFilter` 与导出 JSON 支持 `batch_id`。
- `IAuditLogStore.QueryChangeSetsAsync` 使用和普通审计查询相同的过滤谓词：空 `ItemId` 是全局总览，非空 `ItemId` 是对象时间线。
- 非空 batch 按 batch 分组；历史空 batch 行逐条成为 singleton，绝不合并成一个大批次。组内按 `id` 升序，组间按最新 `id` 降序；`FirstAt`/`LastAt` 保留数据库原始时间字符串。
- 审计界面展示 change-set 标题和每条字段明细，仍保留底层条目集合。没有把“恢复”实现成数据库回滚，也没有引入冲突 UI。
- 十个产品 INSERT 写面都写入非空 `batch_id`。本地带 collector 的事务通过同一个 `ReplicationCollector.BatchId` 对齐审计和 `replication_ops`；V2 merge 复用传入操作 batch；冲突恢复审计复用新复制批。

### `linked_node` 与年度导入

- 新增 `LinkedNodeReferences`，只以 `progress_nodes.id` 使用 ordinal 匹配；支持既有 `,，;；|` 分隔符，去空白、ordinal 首见去重。不会按 sequence 或标题重绑。
- `PreviewYearlyPlanImpactAsync` 复用导入 JSON 解析规则，在写入前返回被移除且仍被事项按 ID 引用的节点、稳定排序的引用事项 ID、原 sequence 和标题。
- 导入不改写 `items.linked_node`，不加 FK；Dossier 将缺失 ID 显示为 `ID（节点已移除）`。
- Progress 页导入流程为：选文件 → preview → impact confirm → import；取消、拒绝和预览失败均不导入。

### CR-034 F1--F7

- F1：保留 DomainWriter 的删除态 restore guard，并用真实 MergeService 的 uniform logical-version restore 失败路径覆盖。
- F2：marker field-version 缺失时 barrier 自禁用并走既有 legacy 路径。
- F3：将 progress node 21 字段白名单收敛到 `ReplicationSurface.ProgressNodeFields`，由 Codec、Journal、Import、ProgressNodeWriter、DomainWriter 共用。
- F4：`ParseMarkerGeneration` 重新抛出原有 `ReplicationV2ApplyException`，不再把其 code 改写为 `OperationIdentityConflict`。
- F5：duplicate marker 的 first-seen sibling 返回精确 `RetainedStaleCount`。
- F6：修正 Codec 中折叠到 `if` 行的 brace。
- F7：custom device 由实际 Codec/MergeService 解析和持久化，而非只断言 builder。

## 验证摘要

| 验证 | 结果 | 证据 |
|---|---:|---|
| fresh Debug build | 0 warning / 0 error | `work/BATCH/b2/terra-final-debug/artifacts` |
| fresh Release build | 0 warning / 0 error | `work/BATCH/b2/terra-final-release-final/artifacts` |
| Core 全量（Debug） | 537 / 537 | `work/BATCH/b2/terra-final-debug/results/core-all-debug.trx` |
| App 全量（Debug） | 73 / 73 | `work/BATCH/b2/terra-final-debug/results/app-all-debug.trx` |
| C：审计/十写面 | 222 / 222 | `work/BATCH/b2/terra-final-focused/results/focused-c-audit-write.trx` |
| D：关联/导入/App | 16 / 16 | `work/BATCH/b2/terra-final-focused/results/focused-d-app.trx` |
| E：F1--F7 | 252 / 252 | `work/BATCH/b2/terra-final-focused/results/focused-e-f1-f7.trx` |
| migration/diagnostics | 43 / 43 | `work/BATCH/b2/terra-final-focused/results/focused-migration.trx` |

## 后置真实字节迁移复证

证据目录：`work/STATION1/b2-postcode-proof-terra-20260812-0420`

源主文件为 `work/STATION1/run-20260811-233715/source-copy.db`。它只以 FileStream 读取见证，绝不由 SQLite 打开。全新 baseline/target 主文件副本均从该 source 的主文件字节直接复制而来；当前真实 `CreateMigrator().MigrateAsync()` 对 target 连续运行两次，结果为：

- source/baseline SHA-256 均为 `4EBDAEBD30B795EC7FD694AC5B261A2E5E013549987FCB9DFD3E88F73E6959EB`，长度 `606208`，mtime 前后不变；
- 第一轮 `AppliedChangeCount=1`、`EditLogBatchIdAdded=true`；第二轮 `0`、`false`；
- `integrity_check=ok`，最终 schema 为 `1.9`；
- `batch_id` PRAGMA 结果：`cid=10, type=TEXT, notnull=1, default='', pk=0`；
- 297 条历史审计行均为 `batch_id=''`；
- 14 张用户表逐表计数不变。

结构化结果在 `proof-result.json`，标准输出在 `proof-stdout.txt`，标准错误为空。

## 差异卫生

`git diff --check -- src tests` 已通过；没有执行任何 Git 写操作。三份受保护数据库及 `site-console` 均未读取或修改。
