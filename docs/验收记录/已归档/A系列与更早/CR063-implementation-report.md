# CR-063 Implementation Report — Visual Refresh + All Deferred Technical Measures

> 依据：`设计\40-CR063-visual-refresh-and-deferred-measures.md`（唯一依据，只读）
> 主仓补充裁定：`site-windows\docs\验收记录\CR063-设计方验收批注（V1 通过 + T1 裁定）.md`
> 基线：`3bce6b8`（RELEASE v2.4）｜ 会话：2026-08-12 ｜ 提交 8 个，未 push、未 amend、全部逐文件 add

## 0. 总览

| 块 | 提交 | Debug | Release | Core | App | 真字节证明 |
|---|---|---|---|---|---|---|
| V1 视觉改版 | `17cbb8a`（+进度行 `498400a`） | 0/0 | 0/0 | 538/0/0 | 79/0/0 | — |
| T1（C1）option 3 | `cf4dd13` | 0/0 | 0/0 | 545/0/0 | 79/0/0 | `CR063-T1-c1-status-baseline.txt` ALL_PASS |
| T2（R1+R2+R3+L-4） | `668e04a` | 0/0 | 0/0 | 549/0/0 | 79/0/0 | `CR063-T2-write-path-proof.txt` ALL_PASS |
| T3（R4+R5+R6） | `f464024` | 0/0 | 0/0 | 549/0/0 | 86/0/0 | — |
| T4（O 系列+L-2/3/11） | `1f92881` | 0/0 | 0/0 | 552/0/0 | 86/0/0 | `CR063-T4-O7-pre-migration-snapshot.txt` ALL_PASS |
| T5（Nit+L 余项） | `d62f5e5` | 0/0 | 0/0 | 554/0/0 | 87/0/0 | — |
| T6（R7 拆分） | `8483dd7` | 0/0 | 0/0 | 554/0/0 | 87/0/0 | — |

最终提交 `8483dd7` 全量门禁复测：Debug 0 warning/0 error、Release 0 warning/0 error、Core 554/0/0、App 87/0/0（另以树外 ArtifactsPath 复测 App 87/0/0，验证 L-16）。每个块的 `git diff-tree --check` 干净；BATCH-progress.md 每块一行。

## 1. 保护文件（批注 §0 新规则）

| 文件 | 会话开始 | 会话结束 | 判定 |
|---|---|---|---|
| `console.db`（在用活库） | `A8BED12C…`（647168 B，mtime 2026-08-12 09:00） | `A8BED12C…` 逐字节一致 | 本会话零接触（只读探针全部跑在 `work\CR063\**` 副本上）。与单据所述 `5FA02A8C…` 的差异是**会话前**生产自行推进（设计方取证已解释：1.9 首启迁移、手机两条 `win-ingest` 记录、23:57/00:00 两次 `win` daily_backup），非本会话行为，不按门禁红计。 |
| 封存底档 `M5开跑前底档-2026-08-10.db` | `0901A37F…` | `0901A37F…` ✓ | 逐字节一致 |
| `restored.db`（CR-025 演练） | `F0BB1BAB…` | `F0BB1BAB…` ✓ | 逐字节一致 |

会话结束对 console.db 副本的只读审计尾部检查（`docs\测试输出\CR063-session-end-console-audit-check.txt`）：最新 5 行 edit_log 全部为应用自身来源（`win` daily_backup ×2、`win-ingest` create ×2、`win` daily_backup），零实施方/测试来源行；items 仍 55。

## 2. 块级记录

### V1 视觉改版（`17cbb8a`）
- 字号 8→5 档（14/15/15/12.5/12.5/11.5/11.5/11.5 + 新 `FontPageTitle` 19，唯一消费者顶栏页名）；键名与 249 处引用零改动。
- PillToggle → 44×24 全圆 + 18px 正圆滑块 + 0.15s 滑移（Enter/ExitActions 附加式，未重构模板）；`SwitchThumbBrush` 双调色板新增（#FFFFFF/#E8EAED），顺带关闭 L-8。
- 圆角四档归并（8/12/16/999），抽屉左角 `16,0,0,16`；合同扫描允许清单（10=NavItem 按 V1-e 指令、9/3/2/`3,3,0,0`=pill 等价几何）以注释记录在测试中——按设计方批注修正，豁免记录的位置是测试注释而非实现报告。
- 卡片 1px HairBrush 描边 + 阴影 16/2/0.10（两主题无条件同设）；导航 44/10/图标 17/描边 1.7 + 选中 1.95；侧栏 240 + 内边距 10；品牌 30px 圆角渐变方块 + 三杠线标（BrandMarkAccentBrush 键保留未用）；顶栏 68 高双行。
- 四枚统计瓦片：全部取 Build 已载入内存数据（无新查询、零 Core 改动）；周口径周一开周。
- 决策记录：选中态文字/半粗本就存在（审计行号漂移），只补了图标 1.95；`BuildStatTiles` 的 today 由 Build 传入（T3/R4 已按批注一并清扫）。
- V1 曾产生独立进度行提交 `498400a`；此后各块进度行并入块提交。

### T1（C1）option 3（`cf4dd13`）
- 停机报告 `de529c8` 被设计方确认为正确；按裁定实施 option 3：`BuildMobileSnapshotAsync` 返回 `(Html, Seeds)`（连接保持只读），`ExportAsync` 在 `MobileSnapshotPutSucceeded` 后经正常写门执行 `UPDATE items SET sj_last_status=$s WHERE id=$id AND sj_last_status='' AND item_type<>'note'`，无审计、无复制记账、幂等、绝不覆盖活基线。
- 7 项回归测试全绿（`CR063T1StatusBaselineTests`）；`FakeRemoteStore` 增定向失败注入（`FailNextPutContainingPath`）用于测试 6。
- 真字节证明：生产现势副本（备份链 `1173d3fa…\win-console-2026-08-13.db`，sha256 `1301342C…`）播种前后全列对比——4 行合格空基线行（非 note/非闭环/未归档）被播种，仅 `sj_last_status` 列变化，其余 9 表计数不变，源文件前后哈希一致。

### T2（R1+R2+R3+L-4）（`668e04a`）
- R1：`SqliteWriteTransaction.RunAsync`（无复制版）+ `RunWithReplicationAsync`（collector/batch 绑定/Flush 版），七个写事务入口全部改路由；PeerMerge 早期跳过路径行为不变（空 collector 下 Flush 为 no-op）。
- L-4：选择「助手拥有顺序」——`FlushThenAuditResolutionAsync` 具名方法固化 Flush→审计。
- R2：`ItemSurface`（36 列全列序 + 31 复制面 + ReadSiteItem + ToValues + SelectClause），五个服务的三份清单/四份行映射/两份值字典全部收敛；`ReplicationSurface.ItemFields` 改为消费 ItemSurface；四条协议测试（列形状/集合一致/ToValues 键/真实库回环）。
- R3：`MigrationResult` 具名构造。
- 真字节证明：装机前 1.4 底档副本（`5FA02A8C…`，纯文件复制、源未动）跑真实迁移器两次——AppliedChangeCount 8 后 0、integrity ok、1.9、计数不变、tombstones 主键 `(tbl,id)`、v2 表空、shadow、edit_log batch 形状 `TEXT|1|''|0`，与 RELEASE24 逐断言同形全 PASS（edit_log 298 vs 297 系装前用户自用新增一行，已在证据头注明）。

### T3（R4+R5+R6）（`f464024`）
- R4：11 处 `DateTime.Today` → `DateOnly.FromDateTime(TimeText.SiteNow().DateTime)`，含批注追加的 V1 `BuildStatTiles`（经 Build 的 today）与 `AppEnvironment.SectionHeader`（同缺陷类，超出单列清单，已记录）；合同扫描「页面 VM 零 DateTime.Today」+ 站点今天不变量测试。
- R5：`RelayCommand` 增 `Func<object?, Task>` 重载（Execute 内 try/catch → onError），C# 自然类型使全部 35 个异步命令自动落到安全重载（零 async void 残留）；两个点名路径挂宿主错误通道（TimeStream RingCommand → `_host.ShowToast`；主窗卷宗火忘 → `LoadDossierSafelyAsync`）；4 项测试。
- R6：`IAppInteraction`/`AppInteraction.Current`（可替换单例）——新建/闭环/补全/升格/推迟/审计/WebDAV/Confirm/Alert；八个 VM 全部改路由，VM 内零 `MessageBox.Show`、零 `using SiteWindows.App.Views`（合同扫描守卫）；`Alert` 沿用 `PlaceholderWindow.Show` 作为既有错误面板。
- 决策记录：同步命令扫尾超出点名两处的范围，一并收敛（R5 标题即「命令不得吞崩溃」）。

### T4（O1-O8、O10-O12、L-2、L-3、L-11）（`1f92881`）
- O1 搜索 300ms 防抖 + 取消 + 按日缓存；O2 脏页切片刷新（`RefreshAfterItemWrite(s)Async` 取代 `RefreshOthersAsync`，issue 写才刷问题页、卷宗按 id 定向重载）；O3 v1 上行同 v2 硬上限（16 MiB/10 000/深度 64，复用 `ReplicationV2Limits`）；O4 日报匹配按 ±30 天日期窗口预过滤（「batch」解释为窗口化单查询+候选内相似度，已记录）；O5 寄存器回读改一条 JOIN；O6 field_versions 按 segment 键（op 字段+$entity+$generation）查询；O7 版本变更时迁移前快照（`.pre-migration-{版本}.db`，复用在线备份机制+目标完整性校验，旧 schema edit_log 无 batch_id 故不写审计——决策记录）+ 迁移事务内提交前 integrity_check 非 ok 回滚大声失败（「after」实现为提交前，回滚更干净——决策记录）；O8 摘要与落盘移出写门、审计再短暂取门；O10 keep/dismiss 各写一条 resolve_conflict 审计（LWW 判胜方；4 个既有测试改断言以匹配新口径）；O11 脏整数带字段名大声失败（缺失仍默认 0）；L-2 导入前服务侧重校验影响一致否则中止（同一读文件只读一次，竞态自消）；L-3 删除死重载与旧构造；L-11 提醒诊断干净扫描复位 + (item,kind) 去重。
- O12 偏差记录：`DownlinkEvent`/`DownlinkBundle` 确认零引用已删；`PeerEndpointTransport.cs` **有引用**（`SiteWindowsCoreFactory.OpenPeerEndpointTransport` + `IPeerEndpointTransport` + 2 个测试），按「确认后删除」的确认结果**保留**，未删。
- O7 真字节证明：1.4 底档副本跑真实迁移器，`.pre-migration-1.4.db` 生成、schema 1.4、完整性 ok，随后 1.4→1.9 全断言 PASS（`CR063-T4-O7-pre-migration-snapshot.txt`）。

### T5（Nit 1-12 + L-1、L-7、L-10、L-12~L-18）（`d62f5e5`）
- Nit 1 `TargetSchemaVersion` 内部常量单一来源；Nit 2 当前代码已是站点时间（审计行号漂移），并入 SiteClock 同源（零行为变化）；Nit 3 备份审计 JSON 改 `JsonSerializer.Serialize`；Nit 4 `SiteClock`/`IdGen`（6 处 Now、5 处 ChinaOffset、9 处 Guid 收敛）；Nit 5 `GetAsync` 加 ct（反射冻结测试适配两种签名）；Nit 6 失败退避 2^n×interval（上限 8×）+ 异常类别（测试断言更新）；Nit 7 AI 响应体 1 MiB 硬上限 + 配置 IO 包装 `AiClientException`；Nit 8 中文数词到 99（十五/十一等）；Nit 9 `TextUtil.FirstLine`（4 份归 1，进度页占位符归调用方）；Nit 10 同步卡/图例绑定真实 `SyncOutageWarning`（IWriteHost 增属性）；Nit 11 `GetByStatusAsync` 收紧空白；Nit 12 `Select()` 显式导航（OneWay 绑定 + Checked 事件，ShowPage 统一维护选中态）。
- L-1 变更集首尾按解析时刻排序（展示保留原字符串）；L-7 `InfoSoftBrush` 双调色板改 info 色相（键保留）；L-10 Freezable 渲染断言**真的抓到了缺陷**——CardShadow 在深色切换后仍持浅色色值，以 `x:Shared="False"` 修复（模板内 SegRadio 投影按实例解析，测试证明两主题正确）；L-12 `ReminderTimeText` 选择**标记为冻结待接线**（接线列表页属可见业务规则改动，不在本批授权内）；L-13 三连结算+毫秒错开+MAX 一致性断言；L-14 「下周三」+7 天守卫 + 「周三」当日吸收备案；L-16 仓库根以 `AssemblyMetadata` 构建期固化（树外产物下 8 项扫描测试由挂变绿）；L-17 注释 B1/R5→B1/R3；L-18 删死代码 `OfCategory`，`Coordination` 改用新 `CoordinationBrush` 专属色相（双调色板 + 必需键清单）。

### T6（R7 MainViewModel 拆分）（`8483dd7`）
- 纯移动拆出 `AiSessionHost`（AI 三 gate + 客户端创建/退休/释放 + 表面刷新）、`SyncHost`（手机 03 + C2C 编排、配置门、断流快照回调）、`DailyOperationsHost`（备份/结算/提醒 + 三个 gate + 跨日门禁 + 托盘注意态）。
- MainViewModel 1481→838 行，保留导航 + 页面注册表 + IWriteHost 门面 + 脏页刷新 + Toast/托盘/验收钩子。
- 公共行为/签名全部保留（SyncNowWithOutcomeAsync、ApplyPeerConfigurationChangedAsync、ReloadAiClientAsync、TestAiAsync、BackupNowAsync、EnsureDailyBackupAsync、Postpone/CompleteFromToastAsync、GetMiniPanelEntriesAsync）；七个关停步骤主体原样移入宿主、步骤顺序与 gate 获取/释放配对逐字不变；宿主经 Func/Action 回调读 `_isStopping` 与页面实例。
- 全量测试绿（含启动/关停相关既有测试），未触及 CR-022 关停语义。

## 3. 有意识地未做（均已记录）

1. T1 原 option 1 不可实施（下行 payload 五种形态均无 status）——已停机、设计方改判 option 3 并验收。
2. O12 的 `PeerEndpointTransport.cs` 有引用，未删（见 §2 T4）。
3. L-12 `ReminderTimeText` 选择标记冻结而非擅自接线（设计方未裁定，属可见业务规则改动）。
4. `代码审核报告与修改建议.md` 保持未跟踪（输入文档，不入库）。
5. O9 按单子 §2 明确出界（Phase C），未动 WebDAV 写路径。
6. `_stopDesktopServicesTask`、`ShutdownSequencer` 结构与 CR-022 语义零改动（T6 规则）。

## 4. 装机后需人眼走查清单（本环境无交互桌面）

- **分辨率**：1440×900、1920×1080、最小窗口（1200×720）各跑一遍六页+设置；重点看顶栏 68 高双行、四瓦片行、今日概览六格在窄窗口的换行/裁切。
- **主题切换**：浅↔深；切换时保持抽屉打开 + 一个弹窗打开，看抽屉/弹窗背景、卡片 1px 描边、开关滑块（SwitchThumbBrush）、状态点、统计瓦片色帽是否跟随；切换后**新渲染**的卡片投影色是否正确（L-10 修复点）。
- **字号加大后的裁切点**（正文 13→14、标题 15、页名 19）：待办行内状态/优先级下拉、列头 36 高、工作台提醒行、问题墙复查条、时间流节头徽标、MiniPanel 提醒条、各弹窗按钮排；任何截断请截图（修复方向是加高容器，不是缩字）。
- **开关药丸**：设置页两处 + WebDAV 弹窗一处，检查滑移动画、两态滑块位置、禁用态。
- **导航**：三组八项选中态（强调色文字+半粗+图标 1.95）、角标药丸、44 高悬停；点击切换与程序切页（托盘直达）选中态一致。
- **圆角四档**：弹窗 16、卡片 12、按钮/输入 8、徽标全圆，抽查新建弹窗/抽屉/组合框下拉/统计瓦片。
- **DPI**：100/125/150% 各截一屏，看固定像素尺寸（顶栏 68、导航 44、开关 44×24、品牌 30）与字号缩放是否协调。
- **文字对比度**：深色下 Ink2/Ink3/Ink4 层级、浅色下 Crit 红条与脚注灰；断流红条与「较上周 +N」脚注。
- **键盘焦点环**：输入框获焦外圈、按钮 Tab 焦点、组合框展开态。
- **同步卡真实性**（Nit 10）：断流时工作台同步卡应显示断流文案而非旧「W2 交付」占位。
- **新建/闭环/推迟/升格/补全弹窗**：16 圆角、ESC/遮罩关闭、错误红条不关窗（R5/R6 改动后回归一遍）。

## 5. 最终行

保护文件会话末哈希：`console.db` `A8BED12CFB46C87E72DFF5EFBCAB7447DF65EC2B1461EFD82B493DEFA276C455`（活库，会话前后一致；单据时代值 `5FA02A8C…` 的差异系生产自行推进，已按批注 §0 用审计尾部解释）｜封存底档 `0901A37F34A4F567DB9DD6CB6E2F0D15C2948C6F2F967EC5A5B995E959A2568F` 逐字节一致｜`restored.db` `F0BB1BABFFF87EE470EA1C55D55334703F75FE3AE62467066C9DFC97A65AD931` 逐字节一致。

已暂停，等待设计方验收。
