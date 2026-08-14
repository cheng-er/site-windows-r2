# 52 · CR-B5 — 内容区单壳 + 卷宗抽屉 Blazor 化 + 主题统一 + 拆旧 → v3.0（本地流程 · 五块一验）

> Designer: Fable ｜ 2026-08-14 ｜ Base: local `master` @ `7d271f9`（v2.16）｜ 收尾单，B 系列最后一张
> 流程：本地 master，**归档提交 1 个 + 实施提交 5 个（每块一提交）**，逐文件 add，不 push，不出包（v3.0=设计方验收时出）。生产库 `D:\CCSwitch\claude\site-windows\data\console.db` 零工具接触。
> **用户裁定：中途不停点，五块连做完，末尾统一验收一次。** 遇到与本单冲突的现行代码事实，按 binding-parity 规则以现行源码为准，纠正并写进报告；只有遇到「按单做会破坏已上线功能」这一类硬冲突才停机报告。

---

## 0. 设计裁定（先读，决定了本单边界）

三条边界是设计方定的，不是省事：

1. **单壳只统一「内容区」，侧栏与顶栏留在 WPF。**
   顶栏落在 `WindowChrome CaptionHeight=64` 区（`MainWindow.xaml:12-16`），窗口拖拽、Snap、自绘最小化/最大化/关闭三钮全靠 WPF 命中测试（`:199/:204/:235`，均带 `WindowChrome.IsHitTestVisibleInChrome="True"`）。WebView2 没有 `-webkit-app-region: drag` 这类能力，顶栏搬进网页 = 窗口拖不动、Snap 失效。侧栏用户早已定稿「布置没有意见了」，且深色侧栏是注册表 + `SidebarPalette` 一整套已验收资产。**故：不动。**

2. **卷宗抽屉进 Blazor，新建/升格弹窗留 WPF。**
   抽屉现在就只覆盖内容区（`MainWindow.xaml:283-300`，遮罩与面板都在 `Grid.Row="4"` 内），搬进内容区 WebView 是**行为等价**，零损失。
   而 `NewItemDialog`/`PromoteDialog` 继承 `DialogWindow`（`Views\DialogWindow.cs:16-27`：`WindowStyle=None`+`AllowsTransparency=true`+`WindowState=Maximized`+ESC/遮罩关闭+`ShowDialog()` 真模态），遮罩盖满整窗。搬进内容区 WebView 会退化成「只盖内容区的半吊子模态」，是**功能倒退**。故弹窗保留 WPF 窗体，改为**第 3 块按世界 B 令牌重绘**，视觉照样统一。

3. **同步冲突页与占位页保持 WPF**，用可见性切换与单壳并存（见 §1.4）。它们不是日常页面，不值得为其再造一页。

---

## 1. 块 1 — 内容区单壳 `AppShell`（提交 2/6）

### 1.1 目标

内容区从「六个各自带 WebView 的 Blazor 页 + 六个包壳 VM + 六个 Context」收敛成 **一个 BlazorWebView + 一个 AppShell 组件 + 一个 Context**。这同时消灭 B4 暴露的那类缺陷（包壳后 `ShowPage` 里的 `RefreshRegistryState()` 漏调）。

### 1.2 新增

- `Ui\BlazorAppContext.cs`：
  ```csharp
  namespace SiteWindows.App.Ui;

  /// <summary>B5：整窗内容区共用一个上下文，直接携带活 MainViewModel。</summary>
  public sealed class BlazorAppContext
  {
      public required ViewModels.MainViewModel App { get; init; }
  }
  ```
- `Ui\AppShell.razor`：按 `Context.App.CurrentPage` 的**运行时类型**路由：
  ```razor
  @switch (Context.App.CurrentPage)
  {
      case WorkbenchViewModel: <WorkbenchLive /> break;   // 实际写法用 @if/@switch 的 Razor 合法形式，见下
      ...
  }
  ```
  Razor 里 `switch` 的合法写法是 `@switch (x) { case T: <Comp /> break; }`；若编译器为难，改用一串 `@if (Context.App.CurrentPage is WorkbenchViewModel)`——**两种都可以，选能编过的那种**，不要为此停点。
  路由表（左=CurrentPage 的类型，右=组件）：`WorkbenchViewModel→WorkbenchLive`、`TimeStreamViewModel→RecordLive`、`TodoViewModel→TodoLive`、`IssuesViewModel→IssuesLive`、`ProgressViewModel→ProgressLive`、`SettingsViewModel→SettingsLive`；其余类型渲染空（由 WPF 侧接管，见 1.4）。
  AppShell 还负责：**抽屉浮层**（块 2）与 **toast**（见 1.5）。
- `Views\BlazorShellHost.xaml` / `.xaml.cs`：唯一的 `BlazorWebView` 宿主。`Wire()` 时机与 B1~B4 一致（`DataContextChanged` + 幂等 `_wired`），`DataContext` 是 `MainViewModel`。ServiceCollection 里注册：`AddWpfBlazorWebView()`、`BlazorAppContext`、**以及 B2 起就有的照片通道服务**（现行名以源码为准，先 grep `RecordLive.razor` 的 `[Inject]` 与 `BlazorRecordPage.xaml.cs` 的注册行，原样搬来；照片能力不许丢）。`RootComponents.Add(new RootComponent { Selector = "#app", ComponentType = typeof(AppShell) })`。

### 1.3 改造六个 Live 组件

每个组件的 `[Inject]` 从各自 Context 改成 `BlazorAppContext`，`Vm` 取值改成 `Context.App.Todo` / `.Workbench` / `.Stream` / `.Issues` / `.Progress` / `.Settings`（**属性名以 `MainViewModel` 现行为准，先枚举**）。其余渲染与挂钩逻辑**一行不改**。

新增一条硬约束：**组件必须能应对「Vm 中途变化」**——单壳下组件实例会被路由复用/重建。做法：各组件把现有 `OnInitialized` 里的 `HookAll()` 改到 `OnParametersSet`，并在 `HookAll()` 开头就 `ClearHooks()`（现行已是这样，确认即可）。若改动会引起重复订阅，宁可保留 `OnInitialized` 并靠路由 `@key` 强制重建——**用 `@key="Context.App.CurrentPage"` 给路由出口的组件加键是首选做法**。

### 1.4 MainWindow 与 MainViewModel

- `MainWindow.xaml:283-284`：`ContentControl x:Name="PageHost"` **保留**，但加可见性；同 Grid 内新增 `<views:BlazorShellHost/>`，两者互斥：
  - `BlazorShellHost` 可见 ⟺ `CurrentPage` 是六个 Blazor 页 VM 之一；
  - `PageHost` 可见 ⟺ 否（同步冲突页、占位页）。
  实现方式：在 `MainViewModel` 上新增只读属性 `public bool IsBlazorPage => CurrentPage is WorkbenchViewModel or TimeStreamViewModel or TodoViewModel or IssuesViewModel or ProgressViewModel or SettingsViewModel;`，在 `CurrentPage` 变更处 `Raise(nameof(IsBlazorPage))`，XAML 用 `BoolToVisibility` / `BoolToVisibilityInvert`（两个转换器已注册：`Themes\C2Theme.xaml:36/37`）。
  - **注意**：WebView 不要用 `Visibility=Collapsed` 反复销毁重建，用 `Visibility` 即可（WPF 会保留实例）；若发现折叠后再显示白屏，改用 `Opacity`+`IsHitTestVisible` 的藏法，并记录。
- `MainViewModel`：
  - 删除 `BlazorWorkbenchViewModel` / `BlazorRecordViewModel` / `BlazorTodoViewModel` / `BlazorIssuesViewModel` / `BlazorProgressViewModel` / `BlazorSettingsViewModel` **六个包壳类**（在 `MainViewModel.cs` 顶部）。
  - `_pages[...]` 六个键改回直接放真 VM（`workbench`/`stream`/`todo`/`issues`/`progress`/`settings`）。
  - `ShowPage` 的标题 switch 删掉六个 `Blazor*ViewModel =>` 分支，保留原类型分支；`RefreshRegistryState()` 的 `BlazorSettingsViewModel` 分支删掉，原 `SettingsViewModel` 分支自然恢复生效。
- `MainWindow.xaml:43-60` 六个 `DataTemplate DataType="{x:Type vm:Blazor*ViewModel}"` 删除。
- 删除文件：`Views\BlazorWorkbenchPage.xaml(.cs)`、`BlazorRecordPage`、`BlazorTodoPage`、`BlazorIssuesPage`、`BlazorProgressPage`、`BlazorSettingsPage`，以及 `Ui\BlazorWorkbenchContext.cs`、`BlazorRecordContext.cs`、`BlazorTodoContext.cs`、`BlazorIssuesContext.cs`、`BlazorProgressContext.cs`、`BlazorSettingsContext.cs`（文件名以现行为准）。
- `BlazorSettingsPage.xaml.cs` 里那段 **周期表单弹窗接线**（监听 `Recurrence.IsFormVisible` → `Dispatcher.BeginInvoke(RecurrenceDialog.Show)`）不能丢，**整段搬进 `BlazorShellHost.xaml.cs`**，改成在 `Wire()` 时对 `vm.Settings.Recurrence` 挂钩，并保留原有的 `LoadAsync(..., includeSuggestion: false)` 调用。

### 1.5 toast

`MainWindow.xaml:302-320` 的 toast 现在是 WPF、位于内容区右下。**本块不动它**（它浮在 WebView 之上，已实证可行）。AppShell 不要重复实现 toast。

### 1.6 冒烟测试

`tests\SiteWindows.App.Tests\XamlRenderSmokeTests.cs` 里 B1~B4 加的六个 `Blazor*Page_ConstructsAndAppliesTemplate_*` 测试全部删除，改为**一个** `BlazorShellHost_ConstructsAndAppliesTemplate_WithoutBindingErrors`，写法照抄现有那两个（含 `SITE_WINDOWS_DB` 指向不存在的临时路径 + `Assert.AreNotEqual(DatabasePathPolicy.DefaultDatabasePath, ...)` 生产库防护）。

---

## 2. 块 2 — 卷宗抽屉 Blazor 化（提交 3/6）

### 2.1 先枚举（硬性）

`Views\DossierDrawer.xaml` 是**唯一事实源**。先把它的全部区块与绑定逐条枚举进报告，再动手。已核事实只有以下几条，其余一律现场查：

- 抽屉宿主：`MainWindow.xaml:287-300`，`Visibility` 绑 `IsDrawerOpen`（`BoolToVisibility`），遮罩 `DrawerScrimBrush` + `MouseLeftButtonDown="OnDrawerMaskClick"`，面板宽 **480**、`CornerRadius="16,0,0,16"`、`DataContext={Binding Dossier}`。
- ESC 关闭：`MainWindow.xaml:65` `KeyBinding Key="Escape" Command="{Binding CloseDrawerCommand}"`。
- `DossierViewModel`：`InfoRows`（元素是 Key/Value 两字段的行 VM）、`BuildInfoRows` 固定 6 行「分类 / 部位 / 严重度 / 截止 / 提醒 / 关联节点」，空值写成 `"—"`（`DossierViewModel.cs:158-175`）；`ChecklistSteps` 是 `ObservableCollection<ChecklistStepViewModel>`（`:69`）、`HasChecklist => ChecklistSteps.Count > 0`（`:70`）、`IncompleteStepText`（`:74`）、`ToggleChecklistStepAsync`（`:198`）、`ShowUnfinishedStepsError`（`:129`）。

### 2.2 落地

- 新增 `Ui\DossierLive.razor`，在 `AppShell` 内作为浮层渲染：
  ```razor
  @if (Context.App.IsDrawerOpen)
  {
    <div class="scrim" @onclick="() => Exec(Context.App.CloseDrawerCommand)"></div>
    <aside class="drawer">
      <DossierLive />
    </aside>
  }
  ```
  样式钉死（加进 `app.css`）：`.scrim{position:fixed;inset:0;background:rgba(30,60,110,.28);z-index:40}`、`.drawer{position:fixed;top:0;right:0;bottom:0;width:480px;background:var(--panel);box-shadow:var(--sh-pop);border-radius:14px 0 0 14px;overflow-y:auto;z-index:41}`。**宽度 480 与 WPF 逐位一致**，不许改。
- **R6 空字段纪律**：`InfoRows` 里 `Value` 为 `"—"` 的行**不上屏**（等价于 B4 那个 DataTrigger，现在改在 Razor 里 `@if`）。
- 分条清单：`HasChecklist` 时逐条渲染，每条一个完成圈按钮调 `step.ToggleCommand`（成员名以 `ChecklistStepViewModel` 现行为准），完成态划线降灰；`IncompleteStepText` 与错误文案照绑。
- 照片：复用 B2 已建的照片通道，与 `RecordLive`/`IssuesLive` 同一路径。
- 时间线、操作按钮区（完成/推迟/升格/编辑等）**按现行 XAML 一一镜像**，命令只 `Execute`，零新业务逻辑。
- 删除 `Views\DossierDrawer.xaml(.cs)` 与 `MainWindow.xaml:286-300` 那段抽屉宿主；`OnDrawerMaskClick` 若因此无引用则一并删。ESC 键绑定 **保留**（它绑在 Window 上，仍然有效）。

### 2.3 B3-F1 现场取证（本块必须做，结论写进报告）

分条清单「点开不显示」这条至今没有代码级定论。本块要求做一次**真机取证**，方法钉死：

1. 从**备份链副本**造一个可读库：把 `site-windows\data\备份\` 下最新一个备份文件**拷贝**到 `work\b5-probe\probe.db`（只拷贝，绝不打开原文件；生产 `console.db` 全程不碰）。
2. `SITE_WINDOWS_DB` 指向该副本，起 Debug 版应用。
3. 进「待办」，找一条有分条的行，点它的进度徽标（形如 `1/3`）。
4. 用 WebView2 开发者工具（`F12` 或在 `BlazorWebView` 初始化处临时打开）看：`.checks` 节点在不在 DOM 里、`.step` 有几个、它们的 `display`/`height`/`overflow` 计算值是什么、父链上谁把它裁掉了。
5. 报告里写**观察到的事实**（截图不必，文字描述 + 关键计算值即可）与结论：v2.16 是否已经修好；若没好，病根是什么，本块顺手修掉。

> 这条不许用"应该是…"作答。看到什么写什么。

---

## 3. 块 3 — WPF 侧主题对齐世界 B（提交 4/6）

内容区已是世界 B，侧栏/顶栏/弹窗还是 R6 色板，同屏两套色 = 最刺眼的不统一。本块把 **WPF 浅色板的关键令牌对齐 `app.css` 的 `:root`**：

| WPF 资源键（以 `Themes\C2Theme.xaml` 现行键名为准） | 对齐到 app.css 令牌 | 值 |
|---|---|---|
| 强调色 / 主按钮底 | `--accent` | `#2564CF` |
| 主按钮悬停 | `--accent-hover` | `#1D55B4` |
| 页面底色 | `--canvas` | `#F3F6FB` |
| 面板/卡片底 | `--panel` | `#FFFFFF` |
| 正文墨 / 次墨 / 三级 / 四级 | `--ink`/`--ink2`/`--ink3`/`--ink4` | `#1B1E24` / `#434852` / `#7C8798` / `#93A0B4` |
| 危险 / 警示 / 良好 | `--crit`/`--warn`/`--good` | `#D64550` / `#C07C10`（文字用 `#B0730F`）/ `#1E9E54` |

规则：
- **只改值，不改键名、不增删键**——`Themes` 契约测试断言双色板键集相等（63 键），键动了必红。
- 深色板对应键**同步调整**，保持两板键集一致；深色具体值见块 4。
- 侧栏 `SidebarPalette.Light/Dark` 的 `Nav*` 令牌**不动**（用户已定稿）。
- 弹窗视觉：`NewItemDialog` / `PromoteDialog` 及其共用样式（`InputBox`/`InputArea`/`FilterCombo`/`Btn`/`BtnPrimary`/`BtnSmall`/`CardPanel`）按世界 B 规格调：输入框高 **40**、圆角 **10**、聚焦 **2px 蓝环**（`#2564CF` 25% alpha 外发光或边框加粗，用 WPF 能干净实现的那种，记录选择）；主按钮扁平纯色 `#2564CF`、圆角 **10**、高 **40**；正文字号 **15.5**、标签 **13.5**。**渐变一律不许回来**（宪法第 3 条）。
- `NewItemDialog` 的五选一类型条、`NextStepsEditor`、`PromoteDialog` 的两段式确认（`IsConfirming`）**结构一律不动**，只换视觉。
- 字体：弹窗与顶栏的 `FontFamily="Segoe UI, Microsoft YaHei UI"`（`MainWindow.xaml:8`、`NewItemDialog.xaml`）保持不变——思源黑体只在 WebView 内嵌，WPF 侧不引入新字体依赖。

---

## 4. 块 4 — 深色主题（提交 5/6）

- `app.css`：在 `:root` 之后加 **`.dark` 作用域**的令牌覆盖块（不是 `@media (prefers-color-scheme)`——主题由应用决定，不由系统决定）。派生规则（按 R7 定稿的语义，值由实施方按下表取）：
  | 令牌 | 深色值 |
  |---|---|
  | `--canvas` | `#15181D` |
  | `--panel` | `#1D2127` |
  | `--panel-hover` | `#232830` |
  | `--side` | `#20252C` |
  | `--ink` / `--ink2` / `--ink3` / `--ink4` | `#E9EDF3` / `#BCC5D2` / `#8A94A3` / `#6E7887` |
  | `--hair` / `--hair2` / `--hair3` | `rgba(255,255,255,.10)` / `rgba(255,255,255,.07)` / `rgba(255,255,255,.14)` |
  | `--accent` / `--accent-hover` / `--accent-soft` | `#4E8AF0` / `#3D77DC` / `rgba(78,138,240,.18)` |
  | `--crit` / `--crit-bg` | `#F0737C` / `rgba(240,115,124,.16)` |
  | `--warn` / `--warn-ink` | `#E0A445` / `#E0A445` |
  | `--good` / `--good-bg` | `#43BE7C` / `rgba(67,190,124,.16)` |
  | `--track` / `--neutral` | `#333A44` / `#4A525E` |
  | 三档阴影 | 同结构、alpha 提高一档，底色改 `rgba(0,0,0,α)` |
  `--on-accent` 保持白。**其余规则（圆角、字号、行高、间距）一个不改**——深色只换颜色。
- 联动：`AppShell` 的根 `<div>` 挂 `class="@(IsDark ? "dark" : "")"`，`IsDark` 从**现行主题服务**取（`Services\ThemeService`，键名/当前值属性以源码为准），并订阅其变更事件；`SettingsLive` 里切换「主题外观」开关后，内容区必须**立即**跟着变，不需要重启。
- 自查：切到深色后逐页看一遍，重点是硬编码颜色（`style="…#XXXXXX"`、`rgba(30,60,110,…)` 之类）——凡在 razor/css 里写死而没走令牌的，本块顺手改成令牌，列进报告。

---

## 5. 块 5 — 拆除 WPF 旧页 + 收尾（提交 6/6）

- 删除文件：`Views\WorkbenchPage.xaml(.cs)`、`TimeStreamPage`、`TodoPage`、`IssuesPage`、`ProgressPage`、`SettingsPage`（六页）。
- 删除 `MainWindow.xaml:22-42` 中这六页的 `DataTemplate`；`PlaceholderPageViewModel`→`PlaceholderPage` 与 `SyncConflictViewModel`→`SyncConflictPage` **保留**。
- 这六页专用的 code-behind 辅助（如 `ProgressPage.xaml.cs` 的 SizeChanged 轨宽补偿、`TodoPage.xaml.cs` 的 `OnRowClick`）随文件删除；若某段逻辑仍被引用，说明还没搬干净，**先搬再删**。
- `Themes\C2Theme.xaml` 瘦身：只删**经 grep 证明零引用**的样式/资源，删一个记一个（报告列表）。拿不准的一律保留。契约测试（字形禁令、双色板键集、圆角禁令）必须保持绿。
- `XamlRenderSmokeTests` 中针对这六页的测试删除；主窗 2×2 主题冒烟等其余测试保留并保持绿。
- README 不改（出包由设计方做）。

---

## 6. 门禁与 DoD

| 项 | 要求 |
|---|---|
| 构建 | 树外 `-p:ArtifactsPath` 全新 Debug + Release，各 **0 warning / 0 error** |
| 测试 | Core / App 全量绿（含金标互锁）；测试数变化必须在报告里逐条解释（删了哪些、加了哪些） |
| 提交 | 归档 1 + 实施 5，共 6 个；逐文件 add；**不 push、不出包、不 amend** |
| 生产库 | 全程不打开 `site-windows\data\console.db`；块 2 取证只用拷出来的备份副本，用完删 `work\b5-probe\` |
| 报告 | `docs\验收记录\B5-实施报告.md`（`Set-Content -Encoding UTF8`），含：五块各自的改动清单、抽屉绑定枚举表、**B3-F1 取证观察与结论**、删除文件清单、C2Theme 删除项清单、硬编码颜色改令牌清单、偏差与决策 |
| 截图 | 按 §7 交 15 张真实运行截图到 `work\b5-shots\`（不入库）；缺图必须在报告里说明原因 |
| 收尾句 | 报告最后一句写「已暂停，等待设计方验收」 |

## 7. 截图交付（本单新增硬性交付物，与报告同等重要）

设计方验收时要**对着截图逐屏挑细节**，然后另出一张精修单。所以本单必须交出真实截图。

### 7.1 环境（钉死）

- 库：**块 2 §2.3 那个备份链副本** `work\b5-probe\probe.db`（`SITE_WINDOWS_DB` 指向它）。**绝不用生产库出图。**
- 显示：系统缩放 **100%**；应用启动后**最大化**；截**整屏** PNG。
- 版本：块 5 做完、门禁全绿之后的那份构建（即最终形态），不要中途截。

### 7.2 采集方法（可直接抄）

```powershell
Add-Type -AssemblyName System.Drawing, System.Windows.Forms
function Shot([string]$name) {
  $b = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
  $bmp = New-Object System.Drawing.Bitmap $b.Width, $b.Height
  $g = [System.Drawing.Graphics]::FromImage($bmp)
  $g.CopyFromScreen($b.Location, [System.Drawing.Point]::Empty, $b.Size)
  $dir = "D:\CCSwitch\claude\site-windows-r2\work\b5-shots"
  if (-not (Test-Path $dir)) { New-Item -ItemType Directory -Force $dir | Out-Null }
  $bmp.Save("$dir\$name.png", [System.Drawing.Imaging.ImageFormat]::Png)
  $g.Dispose(); $bmp.Dispose()
}
```

`work\` 已在 `.gitignore`（`.gitignore:10`）——截图**不入库、不推送**，只留本机给设计方看。里面是真实工程内容，别往别处拷。

### 7.3 清单（15 张，文件名照抄）

浅色主题：

| 文件名 | 画面要求 |
|---|---|
| `01-工作台-浅色` | 默认进入态 |
| `02-记录-浅色` | 时间流 + 月历都在画面里 |
| `03-待办-浅色` | **必须有一行的分条清单是展开的**（这是 B3-F1 的验收凭据） |
| `04-问题库-浅色` | 纵向分区看板 + 下方统计卡 |
| `05-进度-浅色` | 横道图，含今天线；底部横向滚动条要看得见 |
| `06-设置-浅色` | 从顶部外观区截到周期规则表 |
| `07-抽屉-浅色` | 卷宗抽屉打开态（挑一条**字段填得比较全**的事项，不要挑满屏空值的） |
| `08-新建弹窗-浅色` | 类型选「工作任务」，让下一步/截止/提醒区都露出来 |
| `09-升格弹窗-浅色` | 常态（未进确认态）即可 |

深色主题（设置页把「主题外观」打开后）：

| 文件名 | 画面要求 |
|---|---|
| `10-工作台-深色` / `11-待办-深色` / `12-问题库-深色` / `13-进度-深色` / `14-设置-深色` | 同上各页 |
| `15-抽屉-深色` | 抽屉打开态 |

### 7.4 红线

- **截不到就如实说**。若你无法驱动界面（点不动、起不来、开发者工具打不开），在报告里写清楚卡在哪一步、试过什么，**只交能截到的那几张**。
- **绝不许用设计稿、HTML 预览、拼接图、示意图冒充运行截图**。这批图是我判断视觉的唯一依据，假图会直接导致精修单出错。
- 报告里给一份「已交截图清单 + 缺哪几张 + 为什么缺」。

## 8. 设计方在验收时做的事（实施方不做）

出 **v3.0** 包（exe + wwwroot 双件）、算 SHA256、更新 README、推 GitHub、写 `B5-验收.md`。
