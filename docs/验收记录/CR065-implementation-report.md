# CR-065 Implementation Report — R6 Content-Area Polish

> 依据：`设计\42-CR065-r6-content-polish-task-order.md`（唯一依据，只读）｜ 视觉稿：`设计\R6-视觉方向提案.html`（已通读「文字与按钮规格」表，即数值契约）
> 基线：`ac3fdfb`（RELEASE v2.6）｜ 会话：2026-08-12 ｜ 提交 14 个（7 块 + 7 行进度行），未 push、未 amend、全部逐文件 add

## 0. 总览

| 块 | 提交 | Debug | Release | Core | App | 备注 |
|---|---|---|---|---|---|---|
| W1 主题层 | `e574826` | 0/0 | 0/0 | 554/0/0 | 87/0/0 | 契约测试补两条几何豁免 |
| W2 窗框与顶栏 | `7a544ac` | 0/0 | 0/0 | 554/0/0 | 87/0/0 | 渲染冒烟离屏全绿 |
| W3 工作台重做 | `2db4781` | 0/0 | 0/0 | 554/0/0 | 87/0/0 | 行点击契约按旧 XAML 传 VM |
| W4 时间流打磨 | `082fbeb` | 0/0 | 0/0 | 554/0/0 | 87/0/0 | StatusText 三值已确认 |
| W5 待办/问题库 | `075aed9` | 0/0 | 0/0 | 554/0/0 | 87/0/0 | — |
| W6 侧栏+契约 | `e6d0b8d` | 0/0 | 0/0 | 554/0/0 | 90/0/0 | +3 项新契约测试 |
| W7 出包 | `2eb5f71` | —（代码未变） | — | — | — | no-op ALL_PASS |

门禁方式：Fresh Debug + Release 全量构建 + Core/App 全量测试，一律 `-p:ArtifactsPath` 指向树外 `C:\Users\程环宇\AppData\Local\Temp\opencode\cr065\artifacts-*`；每块 `git diff-tree --check` 干净；BATCH-progress.md 每块一行。

## 1. 保护文件（批注 §0 规则）

| 文件 | 会话开始 | 会话结束 | 判定 |
|---|---|---|---|
| `console.db`（在用活库） | `A9248E8AE85CBB65F4F35C3816DCBB7B227E4C4418A39082976FE3889F21D2E0` | 同上 | 本会话零打开、零复制（探针只跑 `work\CR065\**` 副本），会话前后逐字节一致 |
| 封存底档 `M5开跑前底档-2026-08-10.db` | `0901A37F…` | `0901A37F34A4F567DB9DD6CB6E2F0D15C2948C6F2F967EC5A5B995E959A2568F` | 逐字节一致 ✓ |
| `restored.db`（CR-025 演练） | `F0BB1BAB…` | `F0BB1BABFFF87EE470EA1C55D55334703F75FE3AE62467066C9DFC97A65AD931` | 逐字节一致 ✓ |

生产 `site-console\` 目录本次唯一触碰动作：W7 按单 §9 用 `File.Copy` 从 `备份\1173d3fa3542ec2c\win-console-2026-08-13.db` 取档（明文授权路径），全程无 SQLite 句柄，`console.db` 本身未打开未复制。

## 2. 块级记录

### W1 主题层（`e574826`）
- 双调色板追加 7 键（AccentPrimaryBrush/AccentPrimaryHoverBrush/AccentEdgeBrush/AccentTopGlossBrush/AccentSoftHoverBrush/ScrollThumbBrush/ScrollThumbHoverBrush），键集契约保持相等；PageBgBrush 浅色 `#F4F5F7→#F1F2F5`、TopbarBrush 两主题 `→Transparent`、BrandStart/End 两主题改强调渐变站色。
- BtnPrimary 双 Border 渐变+内顶高光；BtnSmall 改 Panel+Hair 描边静音按钮（删除 Background setter，悬停改 ControlFillBrush）；新增 BtnSoft。
- 全局隐式 ScrollBar 样式（7px 圆头、轨道透明、无箭头、纵向 IsDirectionReversed）。
- 新图标仅加前四个（IconMinimize/IconMaximize/IconRestore/IconMonitor）；`IconPromote` 已存在（同几何），按单 §W1-f 核对后**未**加 IconPromote16。
- **决策（记录）**：契约测试 `ViewsAndTheme_BanOversizedCornerRadiiAndKeepTheTierSystem` 允许清单追加两条具体几何豁免——`3.5`（7px 滑块半高）与 `7`（主按钮内层 1px 高光 Border，外层 8 减描边 1 的内缩半径）。两者均为真实几何，非容器四档，与既有豁免（9/3/14 等）同类。

### W2 窗框与顶栏（`7a544ac`）
- WindowChrome：CaptionHeight 64、ResizeBorderThickness 6、GlassFrameThickness -1、CornerRadius 0、UseAeroCaptionButtons False；未设 WindowStyle=None/AllowsTransparency。根 Grid 命名 RootLayout。
- 顶栏右侧三枚真按钮（最小化/最大化还原/关闭，含 WindowState 双 Path 切换、关闭悬停红底）；立即同步/新建事项两枚补 `WindowChrome.IsHitTestVisibleInChrome="True"`。64px 标题带内无其他交互元素（已扫描顶栏）。
- 顶栏下分隔线移除（BorderThickness 0）；`ApplyMaximizedPadding`（最大化 7px 补偿）+ 三枚 SystemCommands 处理器；关闭走 `Close()` 保留托盘逻辑。
- 横道图 GanttHScroll 显式 `Style="{x:Null}"`（CR-012 专用宽条保持原样），其余横竖滚动条全部吃全局细样式。

### W3 工作台重做（`2db4781`）
- 删除今日概览六格条带与 StatCellViewModel/Stats；四瓦片改为 已逾期/今天到期/在办事项/节点完成，`BuildStatTiles` 新签名 `(items, open, openTasks, openIssues, today, doneLeaves, leavesCount, pct)`；删除 `closedThisWeek/closedLastWeek/issuesNewThisWeek/closedDelta/weekStart/lastWeekStart/DayOfCreated/MondayOf`；`noNext` 保留（FocusMain 仍在用）。grep 证实 `StatCell`/`Stats` 全库零引用。
- FocusMain/FocusSub 头部 Grid 删除（VM 成员与构建块按单保留）。
- 提醒行模板重写：完成圈 20px（逾期 Crit/今天 Warn/其余 Ink4）、标题+色点类型行、推迟按钮悬停/聚焦浮现、右缘等宽时间列（DueMainText/DueSubText）。VM 增 `IsDueToday/DueMainText/DueSubText`，`MakeReminder` 增 `isDueToday` 参数；逾期行 `DueSubText = dueSuffixText.TrimStart(' ', '·').Trim()`（已核对 `OverdueTimeText` 后缀为 `" · 截止 M-d"`，产出 `截止 6-30` 形态）。
- 待补全行重写：琥珀缺项签 + 软强调「确认入账」+ 类型色点；义务横幅「采纳并新建」Btn→BtnSoft。
- **决策（记录）**：行点击处理器按单 ⚠ 指示核对 `OpenCommand` 契约——旧 XAML 传 `{Binding}`（条目 VM），OpenCommand 两分支均以 VM 命中（`r.Card`/`c.Card` 在其内展开），故两处理器均执行 `item.OpenCommand?.Execute(item)`，**不**传 `item.Card`（与单内示例行的差异按单说明即「传旧 XAML 所传之物」落定）。

### W4 时间流打磨（`082fbeb`）
- `📄 当天日报`→`当天日报`；完成圈 26→30 列/钮、16→20、圆角 8→10、描边 1.5→2、勾 10→12/1.6→2。
- 原文行去掉 42px 标签列成通栏 FontBody/Medium，闭环划线降灰；下一步行空时整行隐藏（BoolToVisibilityInvert），原 CritBrush 触发器删除。
- 元数据行：KindChip→色点+文字；缺下一步琥珀签；状态点→着色药丸签（`StatusText` 实际值集 未处理/跟进中/已闭环 已从 VM 与数据字典核实，触发器按 `跟进中`/`已闭环` 挂，未处理落默认 ControlFill/Ink3）；待补全标改琥珀（11 圆角/10,2 内距）；`升格 →`→`升格`。
- 日节距 22→26。

### W5 待办/问题库（`075aed9`）
- 待办：完成圈同 W4 升级（列 26→30 ×2）+ `IsLate→Crit` 圈色；标题 FontTitle/SemiBold→FontBody/Medium；两处 KindChip→色点+文字（问题=Crit）；删除「操作」列（表头格、两处 64 列定义、行按钮、已完成区按钮+76 列）；已完成标题无条件划线+Ink3；组距 22→26。行点击/勾选/完成圈三者目标区分离不变（勾选 32px 列、圈 30px 列、行余宽可点）。
- 问题库：`打开 →`×2→`打开`。

### W6 侧栏设置与契约（`e6d0b8d`）
- 新 `SidebarPalette.Dark/Light.xaml`（各 10 个 Nav* 键，键集相等），App.xaml 在 ThemePalette 与 C2Theme 之间并入深色侧栏（SDK 项目自动 glob，无需列 csproj）。
- `ThemeService.ApplySidebar(themeMode, sidebarDark)`：深主题恒深侧栏，仅浅主题下设置生效；按 `SidebarPalette.` 子串定位字典原位替换，找不到插 index 1。已核实 `IsPalette` 的 `ThemePalette.` 子串不误中 `SidebarPalette.`（后者不含前者子串）。
- `AppSettingsService.SidebarDark`（注册表 `SidebarDark` on/off，缺省 true）；App 启动在 ThemeService.Apply 后接 ApplySidebar；SettingsViewModel `IsDarkSidebar`（try/set/persist/rollback）+ `IsDarkTheme` 成功路径补 ApplySidebar；设置页「主题外观」卡下加「深色侧栏」行（两行同卡、发丝分隔）。
- 侧栏视觉改挂 Nav*：MainWindow 侧栏底/品牌字/栏底状态；NavItem 图标/名称/悬停/选中/角标（角标默认 NavCountBg/NavCountInk，`待办管理` 字符串触发器转红底）。
- **决策（记录）**：角标红底上的文字按单内裁定复用 `{DynamicResource SwitchThumbBrush}`（两主题恒亮令牌；`OnAccentBrush` 深主题下是深色，红底上不可读；NavCountInk 不是恒亮）。此复用已写入报告（单 §W6-d 要求记录）。
- 未动其他 SideBrush 消费者（待办列头、时间流段选容器、MarkChip、清单底、义务横幅、组头计数签）——均为内容区用法。
- 契约测试：必需键清单 +7；`SidebarPalettes_ExposeTheSameTokenContract`（键集相等 + 全 Nav 前缀）；色值扫描放行 `SidebarPalette.*`；字形禁令扫描（Views\**+MainWindow 原始文件正则 `→`/`📄`，失败信息点名 R6 规则）；主窗 2×2 冒烟（浅/深主题 × 深/浅侧栏，各组合断言 NavBrush 实际解析色 + 绑定错误零）。
- **决策（记录，字形禁令连带清理）**：原始文件扫描会命中三处既有 `→`（非按钮图标，但属 UI 字符串/注释范畴）：MainWindow 注释 `VM → 页 映射`→`VM 到 页 映射`；ProgressPage 面包屑 `设置→系统→审计`→`设置 / 系统 / 审计`；AuditLogDialog 表头 `旧值 → 新值`→`旧值 / 新值`。按 §2.3 禁令（UI 字符串不得含 →）在 W6 一并改写并纳入扫描，首跑即绿。
- **决策（记录，主窗冒烟安全）**：冒烟先把 `SITE_WINDOWS_DB` 环境变量指到不存在的临时路径，`InitializeAsync` 走「库未找到」分支——全程零 SQLite 句柄、不启动提醒/同步定时器；测试内断言 DatabasePath 绝非生产路径。另：主窗 `OnClosing` 经 `App.Current` 强转真实 App 类（托盘隐藏/退出），测试宿主只有裸 Application，`Close()` 会 InvalidCast 击穿进程，故冒烟收尾用 `Hide()`，生产代码零改动。

### W7 出包（`2eb5f71`）
- 1.9 no-op 真字节证明：源=备份链最新档 `备份\1173d3fa3542ec2c\win-console-2026-08-13.db`（明文授权路径，File.Copy 进 `work\CR065\RELEASE27\`，源哈希 `41C4AABC…` 前后不变）；隔离迁移宿主（`work\CR065\probe`，项目引用真实 Core）对目标副本跑真实 `CreateMigrator.MigrateAsync()` 两次：`AppliedChangeCount=0/0`、integrity ok、schema 仍 1.9、`replication_v2_mode` 仍 shadow、14 表计数全部不变 → `RESULT=ALL_PASS`。证据 `docs\测试输出\RELEASE27-migration-1.9-noop.txt`。
- `dotnet publish` 单文件 win-x64 Release（参数同 v2.6）→ `发布\工程管理-v2.7-2026-08-12.exe`，201,867,950 B，SHA256 `9C5EA8DD0DA548A0E999BAFD400005F2AF64692B2C448EB7CFEF273896DB9F9A`；v2.6（`CB4B23F7…`）移入 `发布\历史版本\` 并更新说明.txt；README 发布块更新。
- 源备份与活库（`A9248E8A…`）的哈希差系备份时序（每日门禁生成后活库由生产推进），已写入证据头，不影响对源副本字节的 no-op 判定。

## 3. 有意识地未做（均已记录）

1. Mockup 34/28px 按钮高度未缩——点击目标按 01 定稿基线保留 40/36（单 §2.5 明示的 recorded deviation，非缺陷）。
2. `TimeText/OverdueText/DueSuffixText` VM 成员未删（新模板不再引用；删 VM 面不是本单业务）。
3. `FocusMain/FocusSub/FocusMainIsCrit` 保留（单 §W3-a.4 明示）。
4. 时间流/待办筛选件紧凑化、卡片紧迫度圈、VM 驱动角标、两行截止列（单 §10 递延项）未做。
5. W6-d 未触碰任何内容区 SideBrush 消费点。

## 4. 装机后需人眼走查清单（本环境无交互桌面）

- **分辨率**：1440×900、1920×1080、最小窗口（1200×720）各跑一遍六页+设置；重点看顶栏与内容合一后的左对齐、四瓦片行窄窗换行、提醒行等宽时间列 96px 是否够放「逾期 99 天/截止 12-31」。
- **窗框**：顶部 64px 标题带可拖拽移动；双击标题带最大化/还原；三枚窗控钮（最小化/最大化还原图标随状态切换/关闭悬停红底）在浅深主题下清晰；拖到屏幕边缘触发 Snap 布局；Win11 圆角与 DWM 阴影保留。
- **最大化态**：四周无 7px 裁切（ApplyMaximizedPadding 补偿生效）；最大化后还原、再最大化图标正确。
- **主题 × 侧栏（4 组合）**：设置页「深色侧栏」开关在浅色主题下切换立效；切到深色主题后侧栏恒深、切回浅色恢复用户选择；切换时保持抽屉打开 + 一个弹窗打开，看侧栏底、品牌字、角标、选中态是否各组合协调。
- **滚动条**：六页 + 弹窗的纵向条均为 7px 圆头细条、轨道透明；悬停变亮；横道图底部横条仍是 CR-012 的宽条原样（豁免生效）。
- **主按钮**：顶栏「新建事项」渐变+顶部 1px 内高光+深色描边，悬停微亮、禁用 45% 透明；「确认入账」为软强调按钮非实色；「采纳并新建」同为软强调；一屏仅顶栏一枚实色主按钮。
- **工作台**：四瓦片标签/脚注正确（已逾期脚注三态：全部按期/还没写下一步/最久 N 天）；提醒行圈色（逾期红/今天琥珀/其余灰）、行点击开卷宗、圈点击弹闭环、推迟悬停浮现（键盘 Tab 聚焦行内也可浮现）；待补全行点行开卷宗、琥珀缺项签、确认入账软强调。
- **时间流**：卡片标题通栏、闭环划线降灰；缺下一步行隐藏、元数据行出现琥珀「缺下一步」；状态签着色（跟进中=浅紫/已闭环=浅绿/未处理=中性）；待补全琥珀标；「升格」无箭头。
- **待办/问题库**：无「操作」列、行点击/勾选/完成圈互不打架（复选框 32px、圈 30px 各自独立命中区）；逾期圈红；已完成行划线灰字；问题库「打开」无箭头。
- **DP I**：100/125/150% 各截一屏，固定像素（窗控钮 36、圈 20、细滚动条 11 车道、按钮 40/36）与字号缩放协调。
- **删除线渲染**：CJK 中文字体下划线穿过位置正常（时间流已闭环卡片、待办已完成行）。

## 5. 最终行

保护文件会话末哈希：`console.db` `A9248E8AE85CBB65F4F35C3816DCBB7B227E4C4418A39082976FE3889F21D2E0`（活库，会话前后一致，本会话零打开）｜封存底档 `0901A37F34A4F567DB9DD6CB6E2F0D15C2948C6F2F967EC5A5B995E959A2568F` 逐字节一致｜`restored.db` `F0BB1BABFFF87EE470EA1C55D55334703F75FE3AE62467066C9DFC97A65AD931` 逐字节一致。

已暂停，等待设计方验收。
