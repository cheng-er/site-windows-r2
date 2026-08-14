# B5-F 实施报告

> 依据：`设计\53-CR-B5-F-visual-polish.md`（唯一执行依据）｜ 基线：`b117ab6`（`[验收] CR-B5 通过 + 出 CR-B5-F 精修单`）｜ 会话：2026-08-14
> 提交：归档已在基线 `b117ab6` 收入 `设计\53`，本会话不再空提交归档；实施 1 个（本报告所在提交）。未 push、未 amend、未出包。生产库 `D:\CCSwitch\claude\site-windows\data\console.db` 零工具接触。
> 性质：纯打磨。未新增功能、未改业务逻辑、未动 Core、未碰同步/迁移/审计。`NonTerminalLifecycleChoices` / `ItemTypeSemantics.cs` 一个字未改。

## 0. 门禁

| 项 | 结果 |
|---|---|
| Debug 全量构建（树外 ArtifactsPath 全新，`-warnaserror`） | 0 warning / 0 error |
| Release 全量构建（树外 ArtifactsPath 全新，`-warnaserror`） | 0 warning / 0 error |
| Core 全量 | 623 / 0 / 0（数目无变化） |
| App 全量（含金标互锁、主窗 2×2、单壳冒烟、契约） | 115 / 0 / 0（数目无变化） |
| 生产库 | 任何工具未打开 `site-windows\data\console.db` |
| 出包 / push / amend | 未做 |

树外产物根：`%TEMP%\site-windows-b5f\artifacts-debug` 与 `artifacts-release`。

App 冒烟 `SidebarCombos` 期望色随 P15 `NavBrush` 从 `#1E2126` 改为 `#101317`（只改断言值，不增删 `[TestMethod]`）。

## 1. P1 展开分条后整行错位

- `TodoLive.razor` 行 class 改为 `row @(row.IsChecklistExpanded ? "expanded" : null)`。
- `app.css` 加 `.row.expanded{align-items:flex-start}`，并对 `.cbx` / `.ringbtn` / `.selectbox` / `.duecol` 加 `margin-top:13px`。
- **最终数值：13px**（未在 11~15 内另调）。
- 折叠态 class / 对齐未改。截图 `03-待办-浅色` 展开「引水发电系统摄像头位置调整」，CDP：`.row.expanded` 在、`.step`=3。
- 判据：展开态控件贴标题首行；折叠态与基线一致。达成。

## 2. P2 「1/3」徽标位置

- `qbtn` 从 `.checks` 开头移到 `<span class="m">` 末尾（`NextLineText` 之后），补 `@onclick:stopPropagation="true"`。
- `.checks` 只留展开区；外层 `@if (row.HasChecklist)` 保留。
- CSS：`.row .m .qbtn{margin-left:2px;height:22px;padding:0 9px;font-size:12px}`。
- CDP：`qbtnInM=true`，点击后 `.step`=3，未误开卷宗。
- Binding-parity：`NextLineText` 在有清单时现行已含「第一步　进度」文案，本单未改 VM；徽标按钮另立在 meta 行末。
- 判据：徽标与类型/下一步同一行；只展开/收起。达成。

## 3. P3 状态下拉空白【真缺陷】

- 只在两个 `<select>` 的 option 循环前补当前值兜底项（`disabled` + `selected`）。优先级下拉同法。`IsListed` 是 razor 私有扫描，不用 LINQ 改 VM。
- **`NonTerminalLifecycleChoices` 未改。**

**两行真实状态（探针副本只读，未打开原备份、未打开生产库）：**

| 标题 | id | `status` | `canonical_status` | 运行时 `SelectedStatus`（= `StatusLabel`） |
|---|---|---|---|---|
| 副厂房装修质量提升和标准制定 | `task-1781919567311-s8xzn` | 跟进中 | `FOLLOW_UP` | **跟进中** |
| 引水发电系统养护视频 | `task-1782208662741-lvde8` | 跟进中 | `FOLLOW_UP` | **跟进中** |

病根（供设计方裁定，本单不改 semantics）：`StatusChoices` 四标签是 未处理 / 进行中 / 等待中 / **仍需跟踪**；`StatusLabel(FOLLOW_UP)` 产出 **「跟进中」**，不在四选项里，所以空框。CDP 修后：两行 `select.value=跟进中`，5 个 option（兜底 disabled + 四可选项），能改的行仍一选就写库。

判据：状态框不再空。达成。是否把「跟进中」与「仍需跟踪」收成同一标签，另开业务单。

## 4. P4 「缺下一步」改琥珀片

- `nxt warn` 改为 `chip warn-chip`。
- CSS：`.chip.warn-chip{background:var(--warn-bg);color:var(--warn-ink);font-size:12px;height:22px}`。
- `--warn-bg` 浅色已有 `rgba(192,124,16,.12)`；深色随 P15 提到 `rgba(229,163,58,.18)`。
- 判据：与 R6 琥珀片一致。达成。

## 5. P5 抽屉遮罩

- `:root --scrim`：`rgba(30,60,110,.28)` → `rgba(20,32,54,.16)`。
- `.dark --scrim`：`rgba(0,0,0,.45)` → `rgba(0,0,0,.38)`。
- 截图 `07-抽屉-浅色` 月历被压暗、不再发蓝紫。达成。

## 6. P6 「照片缺失」占位过大

- `DossierLive.razor` 的 `<i class="ph-miss">` **已有**，只补样式：`.dphotos i.ph-miss{height:56px;font-size:12.5px;border-radius:8px}`。
- 真照片仍 220px。达成。

## 7. P7 正文首行与标题重复

- 渲染前：第一行 trim 后与 `TitleText.Trim()` 完全相等则跳过该行；否则原样。只做字符串相等。
- `TitleText` 现行：第一非空行，超 40 字截断加省略号。长文第一行 ≠ 截断标题，不会误删。
- **探针副本 58 条 `items`，命中 57 条**；其中 27 条跳过首行后仍有其余正文。
- 未命中 1 条：`record-2e77b7c0-9f89-4a61-9f93-d468b517e014`，首行 59 字，`TitleText` 为前 40 字 +「…」，不相等，全文保留。
- 截图 `07` 标题「3号机埋管缺乏加强筋」，正文不再重复该句。达成。

## 8. P8 问题库卡片

- 按单改 `.wallcards`：`minmax(280px,1fr)`、`align-items:stretch`、卡片/ rbody 纵向 flex、`.meta{margin-top:auto}`、`.wallband + .wallband` 26→30px。
- IssuesLive 确有 `.rbody` / `.meta`。
- 适配：现行 `.rcard` 带 `align-items:flex-start`，墙卡补 `align-items:stretch`，否则列方向无法拉满等高。
- 截图 `04-问题库-浅色`。达成。

## 9. P9 「—」空值

- `SettingsLive.razor` 私有 `Has(string? s)`：空、纯空白、trim 后等于 `—` 则不渲染承载元素。
- 已覆盖：`SyncAgeText`、`SyncFailureText`、`LastBackupText`、`LastSettlementText`、`ReminderDiagnosticsText`、`PeerStatusText`。
- 截图 `06` 同步区「尚无成功记录」下不再吊「—」。达成。

## 10. P10 AI 区文字被按钮压住

- `.set-row` 加 `flex-wrap:wrap;row-gap:10px`；`> .tx` / `> span:first-child` 为 `flex:1 1 280px;min-width:0`；`.acts-inline` `flex:none`。
- 主题开关行仍是 `.tx` + switch，未乱。达成。

## 11. P11 Base URL 过宽

- AI `set-grid`：`grid-template-columns:minmax(300px,520px) 230px`，并 `justify-content:start`。达成。

## 12. P12 弹窗底栏 1080p 看不见

- `NewItemDialog` / `PromoteDialog`：Grid 两行，表单进 ScrollViewer，按钮条在外；顶边 `Hair2Brush` 1px + `Padding="0,14,0,0"`（外层 Border `24,14,24,20`）。
- `MaxHeight` 代码后置：`SystemParameters.WorkArea.Height - 120`（下限 480）；XAML 回退 880。
- 按钮文案按源码是「创建/取消」，不是「保存/取消」。
- 截图 `08-新建弹窗-浅色`（1920×1080）：创建/取消始终可见。达成。

## 13. P13 弹窗遮罩

- **已有**：`DialogWindow` 全屏 `DrawerScrimBrush`，点遮罩仍 `Dismiss()`（既有 ESC/点遮罩关，本单不改交互）。
- 只调不透明度对齐 web `--scrim`：浅色 `#29142036`（= `rgba(20,32,54,.16)`）；深色 **`#61000000`**（38% 黑）。单里「没有遮罩」分支的 `#00000061` 在 WPF 是 A=0，未照抄。
- 截图 `08` 背景压暗。达成。

## 14. P14 弹窗冗余文案

- 删标签下灰字「逗号分隔」（placeholder 仍是「逗号分隔」）。
- 删截止下灰字「示例 2026-08-09 18:00」（placeholder 仍是「例如 2026-08-13 18:00」）。
- 提醒区无同款灰字。PromoteDialog 无这两行。达成。

## 15. P15 深色层级 + 琥珀签发闷

- 可见侧栏底是 `SidebarPalette.Dark` `NavBrush`：`#1E2126` → **`#101317`**（比画布 `#15181D` 深）。键名未增删。
- 同步：`ThemePalette.Dark` `SideColor`/`SideBrush`、`app.css` `.dark --side` 同改 `#101317`。
- `.dark --warn-ink` → `#E5A33A`；`--warn-bg` → `rgba(229,163,58,.18)`。
- 契约：双色板键集未动。冒烟期望 Nav 色已对齐。
- 截图 `10-工作台-深色`。达成。

## 16. P16 半角逗号

- `WorkbenchLive.razor`「缺字段,补完才好推进」→「缺字段，补完才好推进」。达成。

## 17. 第七节两问（本单不动交互）

1. **悬停出操作**：Blazor 工作台**有**。`.acts{display:none}`，`.row:hover .acts` 才显示「推迟」。有就留着。
2. 半角逗号：本单 P16 已改全角。

不在范围：记录页月历留白 / 月历与列表互斥——未做。

## 18. 截图（`work\b5f-shots\`，不入库）

方法同 52 §7：真机 Debug exe、探针库副本、`--sync-config` 假配置、整屏 `CopyFromScreen`、1920×1080。生产库未指向。主题写注册表拍完恢复 light。

| 文件 | 状态 |
|---|---|
| `03-待办-浅色.png` | 已交。分条展开 1/3；两行状态为「跟进中」 |
| `04-问题库-浅色.png` | 已交 |
| `06-设置-浅色.png` | 已交 |
| `07-抽屉-浅色.png` | 已交。卷宗「3号机埋管缺乏加强筋」 |
| `08-新建弹窗-浅色.png` | 已交。工作任务 + 底栏可见 |
| `10-工作台-深色.png` | 已交 |

探针：只拷贝 `site-windows\data\备份\0bc83c3b398eb54b\win-console-2026-08-14.db` → `work\b5-probe\probe.db`（974848 字节）。取证播种仅副本 `task-1781919342333-oqc73` 三条 next_steps。截完删除 `work\b5-probe\`。B5 的 `work\b5-shots\` 15 张不是本单交付。

已暂停，等待设计方验收
