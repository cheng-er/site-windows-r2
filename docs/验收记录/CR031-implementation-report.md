# CR-031 实施报告 — schema 1.6 + shadow 复制 journal

> 实施：Codex 实施工程师 ｜ 2026-08-11 ｜ 依据：`设计\33-CR031-replication-shadow-writer-task-order.md`（权威：`设计\31` 冻结契约）
> 状态：全部门禁通过，单提交待验收

## 一、基线

| 项 | 值 |
|---|---|
| 起始 HEAD | `18710986a147a46f7185bdbe2e42912459e3c25f`（精确匹配） |
| worktree | 干净 |
| 开工基线测试 | App 44 + Core 163 = 207/0/0 |
| 最终 HEAD | 见提交 hash |

## 二、修改文件清单

产品（Core 10 + 测试 3 + 证据 2）：

```
src/SiteWindows.Core/Internal/SqliteReplicationJournal.cs          （新：collector + flush + 冻结面）
src/SiteWindows.Core/Internal/SqliteSchemaMigrator.cs              （1.6：三表/event_id/触发器/mode）
src/SiteWindows.Core/Internal/SqliteItemWriter.cs                  （create/patch/close/promote/append 接入）
src/SiteWindows.Core/Internal/SqliteSyncService.cs                 （手机 03/日报接入）
src/SiteWindows.Core/Internal/SqliteRecurrenceService.cs           （CRUD + 结算共享 collector）
src/SiteWindows.Core/Internal/SqliteProgressNodeWriter.cs          （create/update/delete）
src/SiteWindows.Core/Internal/SqliteProgressImportService.cs       （年度导入最终语义差）
src/SiteWindows.Core/Internal/SqlitePeerMergeService.cs            （v1 合并适配 + timeline event_id）
src/SiteWindows.Core/Internal/SqliteQueryService.cs                （timeline 读带 event_id）
src/SiteWindows.Core/Internal/SqlitePeerReplicationService.cs      （v1 导出读带 event_id，JsonIgnore 保字节契约）
src/SiteWindows.Core/Models/Records.cs                             （TimelineEntry.EventId[JsonIgnore] + MigrationResult 4 标志）
tests/SiteWindows.Core.Tests/ReplicationShadowWriterTests.cs       （新：41 条，迁移 12 + journal 原语 14 + 写者集成 15）
tests/SiteWindows.Core.Tests/SchemaMigrationTests.cs               （版本 1.6 + 计数 12/9/8/Σ12）
tests/SiteWindows.Core.Tests/DataContractTests.cs                  （AssertJsonFields 排除 JsonIgnore）
tests/SiteWindows.Core.Tests/PeerReplicationServiceTests.cs        （夹具 event_id + device_id 断言随迁移新语义）
tests/SiteWindows.Core.Tests/PeerMergeServiceTests.cs              （夹具 event_id）
tests/SiteWindows.Core.Tests/ReadOnlyQueryTests.cs                 （夹具 event_id）
tests/SiteWindows.Core.Tests/PeerC2CServiceTests.cs                （device_id 插入改 upsert）
tests/SiteWindows.Core.Tests/ProgressImportServiceTests.cs         （device_id 插入改 upsert）
docs/测试输出/CR031-shadow-replication-writer-tests.txt            （证据）
docs/验收记录/CR031-implementation-report.md                       （本文档）
```

## 三、schema 1.6 与 DDL 实测

迁移器在既有写门/单事务内按 设计33 §3 顺序执行：接受 1.1–1.6 → 既有 1.2–1.5 修复 → 三表+索引 → device_id 保证 → timeline.event_id 加列/回填/唯一索引/双触发器 → `replication_v2_mode=shadow` → `schema_version=1.6` 最后写。纯迁移后 replication 三表为空（0/0/0）。

实测（pragma 自省，见 focused 测试与 harness 输出）：
- `replication_ops`：relay_seq INTEGER PK AUTOINCREMENT、op_id NOT NULL UNIQUE、origin_seq CHECK(>0)、kind CHECK IN('set','delete','append','replace_generation')、base_op_id DEFAULT ''、UNIQUE(origin_device_id,origin_seq)、三索引齐（origin='u' 自动索引 ×2 + 手建 ×3）
- `replication_field_versions`：(tbl,item_id,field) 复合 PK + op_id 唯一索引
- `replication_peer_cursors`：peer_id PK、relay_cursor CHECK(>=0)
- `timeline.event_id` NOT NULL DEFAULT '' + 唯一索引 + 拒绝空 ID 的 insert/update 触发器
- `meta.replication_v2_mode='shadow'`；无 `replication_endpoint_generation`/`replication_baseline_id`

## 四、新旧测试总数

- 基线 207（App 44 + Core 163）→ 最终 **248**（App 44 + Core 204 = 163 + 41 新增）
- focused（SchemaMigrationTests + ReplicationShadowWriterTests）：**56/0/0**
- 故障注入两条（迁移整体回滚 + journal 业务/审计/时间线/复制表共同回滚）连跑 10 次：**10/10 全绿**

## 五、构建

- `dotnet build SiteWindows.sln -c Debug`：0 warning / 0 error
- `dotnet build src\SiteWindows.App\SiteWindows.App.csproj -c Release`：0 warning / 0 error

## 六、真实 1.5 副本迁移前后计数与哈希

> 偏差登记：任务单要求「CR-025 的 post-App scratch 库」，但 CR-025 尚未出单、该库不存在；改用副本仓 `work\CR021\migrate-probe.db`（CR-021 从生产派生库经 1.5 迁移器生成的真实 1.5 库）作为真实 1.5 源。源文件只读复制、未移动改写。

- 源 `work\CR021\migrate-probe.db` SHA256：`960A93EBF17C417EC7016A9A9CB7185E95B0C0BC88E3C3DE2065A7FCFE75CB00`（迁移全程不变）
- 副本 `work\CR031\scratch-1.5.db` 复制时哈希一致

| 项 | 迁移前 | 迁移后（第一次） | 第二次（幂等） |
|---|---|---|---|
| schema_version | 1.5 | 1.6 | 1.6 |
| items | 39 | 39 | 39 |
| edit_log | 18 | 18 | 18 |
| recurrences | 1 | 1 | 1 |
| progress_nodes | 161 | 161 | 161 |
| daily_logs | 0 | 0 | 0 |
| meta | 89 | 90（+replication_v2_mode 行） | 90 |
| tombstones | 1 | 1 | 1 |
| timeline | 44 | 44（event_id 空=0、去重=44 全唯一） | 44 |
| replication_ops / field_versions / peer_cursors | 不存在 | 0 / 0 / 0（纯迁移不建 baseline） | 0 / 0 / 0 |
| 冻结对象（三表+索引+双触发器） | 0 | 6 | 6 |
| integrity_check | ok | ok | ok |
| AppliedChangeCount | — | 4 | 0 |

## 七、故障注入与回滚

- 单元（10/10）：`replication_ops` 注入 ABORT → items/edit_log/timeline/replication_ops/field_versions 全部回滚；`schema_version` 更新注入 ABORT → 三表/索引/触发器/回填/mode/event_id 列全部回滚至 1.1
- 真实副本（`work\CR031\fault-copy.db`）：迁移在第 6 步 schema_version 处注入失败 → `SqliteException('injected')`，库回到迁移前状态（schema 1.5、meta 89、无任何复制对象、无 mode 行、integrity ok）——`rollback_proved=true`

## 八、v1 与 phone 03 兼容

- `PeerEndpointState.schema_version` 仍为 "1.0"；导出 JSON 的 timeline 对象**不含** `event_id`（JsonIgnore，DataContractTests 排除 JsonIgnore 后仍 6 字段）；既有 PeerReplication/PeerC2C/PeerMerge 测试全绿
- phone 03 字节/字段/语义未动；`sj_last_status` 记账不产操作（测试实证）；`locked*`/`updated_at`/`due_updated_at`/`remind_updated_at`/`sync_rev` 不产操作
- 不存在的 `/端点-v2` 未创建；v2 读/合并/冲突/网络路径零实现

## 九、git diff --check

通过（无空白错误）。work\CR031\ 下的 harness 与 .db 均未被 git 跟踪（work\ 已忽略），无 bin/obj/凭据/配置入提交。

## 十、异常与偏差

1. 真实副本来源偏差（§六）：CR-025 scratch 不存在，采用 CR-021 真实 1.5 副本，已如实登记。
2. 测试夹具修正（任务单 §3.3 明确允许）：三处直接 timeline INSERT 补 event_id；两处 device_id 直插改 upsert（迁移器按 33 §3 保证 device_id 存在）；DataContractTests 反射排除 JsonIgnore；ParsePeerState 的 DeviceId 断言改为导出↔解析回路一致（迁移后 device_id 恒存在）。
3. 产品代码两处实现细节（均在冻结契约语义内）：`recurrences.rule` 等声明为 JSON 文本列但内容非 JSON（如 "weekly:MON"）→ 按 §3.3 文本标量分支落 JSON 字符串（try-parse 回退，不做双重编码）；年度导入缺省 `gantt/source` 与业务插入路径一致取 "{}"。
4. v1 墓碑对 items 的领域规则是归档 → shadow 记录 `archived=1` set（非 $entity/delete）；对 recurrences/progress_nodes/daily_logs 行删除 → `$entity/delete`。

## 十一、提交

单提交（逐文件 git add，未 push）：见最终回报 hash。提交信息：`CR-031 add shadow replication journal`
