# 53 · CR-B5-F — 目验精修（设计方对着 15 张截图逐屏挑出）

> Designer: Fable ｜ 2026-08-14 ｜ Base: local `master` @ `d77afcc`（B5 已验收通过）｜ 流程：本地两提交（归档→实施）、逐文件 add、不 push、不出包（v3.0 = 设计方验收时出）。生产库零工具接触。

**本单性质**：纯打磨。**不新增功能、不改业务逻辑、不动 Core、不碰同步/迁移/审计**。除 P3 外全部是 CSS / razor 标记 / XAML 布局。
**Binding-parity 规则继续**：现行源码是唯一事实源；本单任何与源码不符之处，以源码为准并写进报告。

每条给了「病象（截图为证）→ 病根 → 钉死修法 → 验收判据」。按 P1…P15 顺序做。

---

## 一、待办页（截图 03 / 11）

### P1 展开分条后整行错位【最刺眼，先修】

**病象**：点开分条后，行左侧的勾选框、完成圈，以及行右侧的状态下拉、优先级下拉、日期，全部掉到行的垂直中间去了，跟标题不在一条线上。
**病根**：`app.css:74` `.row{align-items:center}`。行被展开区撑高后，所有子元素按中线对齐。
**修法**：

1. `TodoLive.razor` 行元素的 class 改成条件式：
   ```razor
   <div class="row @(row.IsChecklistExpanded ? "expanded" : null)" @onclick="() => Exec(row.OpenCommand, row)">
   ```
2. `app.css` 加：
   ```css
   .row.expanded{align-items:flex-start}
   .row.expanded > .cbx,
   .row.expanded > .ringbtn,
   .row.expanded > .selectbox,
   .row.expanded > .duecol{margin-top:13px}
   ```
   （13px = `.row .body` 的 `padding:9px 0` 加半行，落在标题首行的视觉中线上；做完自己截一张比对，不齐就在 11~15px 内调，调完把最终值写进报告。）

**判据**：展开态下，勾选框 / 完成圈 / 两个下拉 / 日期与标题首行齐平；折叠态与现在完全一样。

### P2 「1/3」徽标位置不对

**病象**：进度徽标单独占一行，且左边缘比标题缩进一截，像个输入框。
**修法**：把它移进 meta 行末尾。`TodoLive.razor` 里，把

```razor
<button type="button" class="qbtn" @onclick="() => Exec(row.ToggleChecklistCommand, row)">@row.NextStepProgressText</button>
```

从 `<div class="checks">` 的开头**移到** `<span class="m">` 的末尾（`@row.NextLineText` 之后），并在按钮上补 `@onclick:stopPropagation="true"`（原来靠父级 `.checks` 拦截，移走后必须自己拦）。`.checks` 只留展开区（错误文案 + 步骤列表），其外层 `@if (row.HasChecklist)` 判断保留。

`app.css` 加：`.row .m .qbtn{margin-left:2px;height:22px;padding:0 9px;font-size:12px}`

**判据**：徽标与「工作任务 · 核对现场点位」同一行、同一基线；点它仍只展开/收起，不打开卷宗。

### P3 状态下拉空白【真缺陷】

**病象**：截图 03 里「副厂房装修质量提升和标准制定」「引水发电系统养护视频」两行的状态下拉是**空框**。
**病根**：`TodoViewModel.cs:120` 的 `StatusChoices` 只有四个非终态标签（未处理 / 进行中 / 等待中 / 仍需跟踪，来自 `ItemTypeSemantics.cs:40`），而这两行的实际状态标签不在这四个里面，`<select>` 找不到匹配 option → 显示空。
**红线**：`NonTerminalLifecycleChoices` **不许改**——`ItemTypeSemantics.cs:35-39` 的注释写明了「DONE / CANCELLED 只能走显式闭环路径，不许被 UI 绑定绕过」。
**修法**：在 `TodoLive.razor` 两个 `<select>` 的 option 循环**前面**，补一个"当前值兜底项"：

```razor
@if (!TodoRowViewModel.StatusChoices.Contains(row.SelectedStatus))
{
  <option value="@row.SelectedStatus" selected disabled>@row.SelectedStatus</option>
}
```

优先级下拉同法（用 `PriorityChoices`）。兜底项 `disabled`，只用于显示，选不中、写不进去。

**追加动作**：报告里写清楚**那两行的真实状态标签到底是什么**（用探针库查 `items` 的 canonical_status，或运行时读 `row.SelectedStatus`）——设计方要据此判断是否另需业务侧改动。

**判据**：任何一行的状态框都不再是空的；能改的行照旧一选就写库。

### P4 「缺下一步」样式统一

**病象**：现在是橙色**纯文字**，与 R6 定的「琥珀片」不一致。
**修法**：`TodoLive.razor` 里 `row.NextActionIsWarning` 分支的 `<span class="nxt warn">` 改为 `<span class="chip warn-chip">`，`app.css` 加：
```css
.chip.warn-chip{background:var(--warn-bg);color:var(--warn-ink);font-size:12px;height:22px}
```
（`--warn-bg` 若不存在就在 `:root` 与 `.dark` 各加一条，浅色 `rgba(192,124,16,.12)`、深色 `rgba(229,163,58,.18)`。）

---

## 二、卷宗抽屉（截图 07 / 15）

### P5 遮罩太重、发蓝紫

**病象**：抽屉一开，左边整个内容区被一层蓝紫色蒙住，月历发脏。
**病根**：`app.css:19` `--scrim:rgba(30,60,110,.28)`。
**修法**：浅色改 `rgba(20,32,54,.16)`；`.dark`（`app.css:42`）改 `rgba(0,0,0,.38)`。

### P6 「照片缺失」占位块过大

**病象**：一个 220px 高的空浅蓝块霸占半屏，只为放三个字。
**病根**：`app.css:322` `.dphotos img,.dphotos i{height:220px}` 对缺失占位一视同仁。
**修法**：`DossierLive.razor` 里缺失占位的 `<i>` 补 class `ph-miss`（若已有则跳过并在报告说明），`app.css` 加：
```css
.dphotos i.ph-miss{height:56px;font-size:12.5px;border-radius:8px}
```
真实照片仍 220px 不动。

### P7 正文首行与标题重复（只做判断，不硬删）

**病象**：标题「3号机埋管缺乏加强筋」，正文第一行又是同一句。
**修法**：`DossierLive.razor` 正文渲染前判断——若 `Item.Text` 的第一行去掉首尾空白后**与标题完全相等**，则正文跳过这一行只渲染其余部分；不相等则原样全渲染。**只做字符串相等，不做模糊匹配**。改完在报告里写：探针库里命中这条规则的有几条。

---

## 三、问题库（截图 04 / 12）

### P8 同行卡片高度参差、卡片偏窄

**修法**（`app.css` 现行 `.wallcards`）：
```css
.wallcards{display:grid;grid-template-columns:repeat(auto-fill,minmax(280px,1fr));gap:12px;align-items:stretch}
.wallcards .rcard{display:flex;flex-direction:column}
.wallcards .rcard .rbody{flex:1;display:flex;flex-direction:column}
.wallcards .rcard .meta{margin-top:auto}
.wallband + .wallband{margin-top:30px}
```
**判据**：同一行卡片等高，严重度签与「发现 N 天」贴卡片底部对齐成一条线。

---

## 四、设置页（截图 06 / 14）

### P9 「—」空值仍上屏【违反 R6 空字段纪律】

**病象**：同步区「最后成功 / 尚无成功记录」下面吊着一个孤零零的「—」（`SyncAgeText`）。
**修法**：`SettingsLive.razor` 里**逐个**文本输出套统一判断——值为空、纯空白、或去掉首尾空白后等于 `—` 时，整个承载元素不渲染。至少覆盖：`SyncAgeText`、`SyncFailureText`、`LastBackupText`、`LastSettlementText`、`ReminderDiagnosticsText`、`PeerStatusText`。写成一个 `private static bool Has(string? s)` 私有方法复用，别逐处抄条件。

### P10 AI 区状态文字与按钮互相压住

**病象**：截图 06 底部「AI 未配置，将使用本地规则建议」被「保存配置 / 测试连通」两个按钮压住。
**病根**：`.set-row` 是不换行 flex，长文本没有让位空间。
**修法**：
```css
.set-row{flex-wrap:wrap;row-gap:10px}
.set-row > .tx,.set-row > span:first-child{flex:1 1 280px;min-width:0}
.set-row .acts-inline{flex:none}
```

### P11 Base URL 输入框横贯整屏

**修法**：`SettingsLive.razor` 里 AI 那个 `set-grid` 的行内样式 `grid-template-columns:1fr 230px` 改 `minmax(300px,520px) 230px`，并加 `justify-content:start`。

---

## 五、WPF 弹窗（截图 08 / 09）

### P12 弹窗底部按钮在 1080p 下看不见【可用性】

**病象**：截图 08 里「提醒」之后就到屏幕底了，保存/取消按钮不可见，只能靠内部滚动条摸下去。
**修法**（`NewItemDialog.xaml`，`PromoteDialog.xaml` 同查）：
1. 弹窗根容器 `MaxHeight` 绑到工作区高度减 120（`SystemParameters.WorkArea` 或代码后置赋值，取现行工程里已有的写法；没有就用 `MaxHeight="880"` 固定值）。
2. 表单区放进 `ScrollViewer VerticalScrollBarVisibility="Auto"`，**底部按钮条放在 ScrollViewer 之外**（Grid 两行，按钮行 `Height=Auto` 固定在底）。
3. 按钮条加 1px 顶边 `Hair2Brush` 与 `Padding="0,14,0,0"`。

**判据**：1920×1080 下打开新建弹窗，保存/取消**始终可见**；表单再长也只有表单区滚动。

### P13 弹窗没有遮罩，与抽屉不统一

**病象**：抽屉一开背景压暗，WPF 弹窗一开背景全亮，两种规矩。
**修法**：先 grep 现行是否已有遮罩层（R6 时期动过 `DialogWindow` 遮罩）。
- 已有 → 把不透明度调到与 web `--scrim` 视觉一致（浅色约 16%、深色约 38%）。
- 没有 → 在主窗顶层加一个 `Visibility` 受控的半透明 `Border`（浅色 `#2914203D` 一档、深色 `#00000061`），弹窗打开时显示、关闭时收起；**不要做成可点击关闭**（避免误触丢草稿）。

**判据**：新建弹窗与卷宗抽屉打开时，背景压暗程度肉眼一致。

### P14 弹窗冗余文案

1. 「标签」输入框 placeholder 已是「逗号分隔」，下面那行灰字「逗号分隔」**删掉**。
2. 「截止」placeholder 写「例如 2026-08-13 18:00」，下面灰字又写「示例 2026-08-09 18:00」，两个日期还不一样 → **删下面那行**；「提醒」若有同款也一并删。

---

## 六、深色主题（截图 10~15）

### P15 深色下层级反了 + 琥珀签发闷

1. **侧栏比画布还亮**：浅色时是「侧栏深 / 画布浅」，深色时变成「侧栏亮 / 画布暗」，层级颠倒。修：`ThemePalette.Dark.xaml` 里侧栏底色调到比 `--canvas`（`#15181D`）更深一档（约 `#101317`），或保持底色不变、在侧栏右缘加 1px `#00000059` 分隔线。**只改值/加边，不许增删键名**（契约测试断言双色板键集相等）。
2. **琥珀签发闷**：深色下「缺：部位、下一步」是暗黄底暗黄字。修：`.dark` 里 `--warn-ink` 提亮到 `#E5A33A`，警告底提到 18% alpha。

**判据**：契约测试（键集相等 + 双色板解析）全绿；深色截图里侧栏与内容区有明确前后关系。

---

## 七、不在本单范围（设计方已裁定，别做）

- 记录页月历下方大片留白 / 月历与列表互斥的交互 —— 属结构性改动，等用户拍板后另开单。
- 工作台「悬停出操作」这句话 —— 先在报告里回答：**Blazor 版工作台还有没有悬停才出现的操作？** 有就留着，没有就下一单删。本单不动。
- 半角逗号：工作台右上「缺字段,补完才好推进」用的是半角逗号 —— **这条要改**，改成全角「，」。（顺手，算 P16。）

## 八、Gates 与 DoD

| 项 | 要求 |
|---|---|
| 构建 | 树外 `-p:ArtifactsPath` 全新 Debug + Release，`-warnaserror`，双 0 |
| 测试 | Core / App 全量绿（含金标互锁与契约）；数目变化逐条解释 |
| 提交 | 归档 1（设计\53）+ 实施 1，共 2 个；逐文件 add；**不 push、不出包、不 amend** |
| 生产库 | 全程不打开 `site-windows\data\console.db` |
| 复截 | 改完**重截 6 张**：`03-待办-浅色`、`04-问题库-浅色`、`06-设置-浅色`、`07-抽屉-浅色`、`08-新建弹窗-浅色`、`10-工作台-深色`，存 `work\b5f-shots\`（同 52 §7 的方法与红线：真机运行、探针库、不入库、不许拿设计稿充数） |
| 报告 | `docs\验收记录\B5F-实施报告.md`（`Set-Content -Encoding UTF8`）：P1~P16 逐条「改了什么 / 最终数值 / 判据是否达成」，P3 必须写出那两行的真实状态标签，P7 写命中条数，第七节两个问题各给一句回答 |
| 收尾句 | 报告最后一句写「已暂停，等待设计方验收」 |
