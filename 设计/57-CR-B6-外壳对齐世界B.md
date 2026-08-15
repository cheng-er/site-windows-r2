# 57 · CR-B6 — 窗体外壳对齐世界 B（侧栏 / 顶栏 / 全局字级）

> Designer: Fable ｜ 2026-08-14 ｜ Base: local `master`（CR-CLEAN 之后）
> 事实源：`site-windows\设计\R7-定稿-世界B.html`（与 r2 内那份同源）。**本单只做"把外壳搬到定稿上"，不动内容区、不动业务逻辑。**

## 〇、为什么要有这一单（设计方自陈）

用户反馈「很多界面和当初定的世界 B 对不上」。逐项比对后结论是：

- **内容区（Blazor）对得上**：`app.css` 的 `:root` 与 R7 的令牌块**逐条一致**（面/墨阶/强调/语义/圆角/阴影全中），行卡、指标卡、分节头、chip、完成圈、看板、横道、设置卡都按 R7 落地。
- **窗体外壳（WPF）对不上**：侧栏、顶栏、全局字级从来没进过任何一张任务单。B 系列的迁移范围一直是"内容区六页 + 卷宗抽屉"，B5 块 3 只对齐了 `ThemePalette`（内容区色板），实施报告白纸黑字写着「`SidebarPalette` 的 `Nav*` 未动」。

**所以这不是回归，是范围漏了**——R7 定稿画的是**整窗**，我把迁移范围切成了内容区，外壳的对齐一次都没安排。这一单补上。

## 一、实测差异表（左=R7 定稿，右=现行代码实测）

| # | 项 | R7 定稿 | 现行 | 位置 |
|---|---|---|---|---|
| S1 | 侧栏底色 | `--side:#E9EEF7`（冷蓝灰） | `#F5F5F4`（R6 暖灰） | `Themes\SidebarPalette.Light.xaml:3` |
| S2 | 侧栏选中态 | **白底** + `#2564CF` 字 + `--sh-row` 阴影 + 圆角 10 | `#1F4772FA` 半透明蓝底 + `#4772FA` 旧蓝字 | 同上 `:7-8` |
| S3 | 分组标签「工程/系统」 | 12px `--ink4:#93A0B4` | `#A0A4AB`（R6 暖灰） | 同上 `:6` |
| S4 | 侧栏宽 | **248** | **240** | `Themes\C2Theme.xaml:29` `SideWidth` |
| S5 | 导航项 | 高 46、圆角 10、图标 20 | 现值待实施方实测填表 | `MainWindow.xaml` 导航模板 |
| S6 | 顶栏高 | **76** | **64** | `MainWindow.xaml:13` `CaptionHeight` |
| S7 | 页标题字号 | **22 / 700** | **20** | `C2Theme.xaml:24` `FontPageTitle` |
| S8 | 全局正文字号 | **15.5 / 500**（行文） | **14** | `C2Theme.xaml:17` `FontBody` |
| S9 | 品牌块 | 32×32 圆角 10 强调色底 + 图形；标题 16/700 | 蓝色方块内是**汉堡菜单图标**（语义像"展开菜单"，但它不可点） | `MainWindow.xaml:63` 附近 |
| S10 | 默认侧栏 | 世界 B 定稿是**浅侧栏** | 注册表默认 **深** | `ThemeService` / 注册表 `SidebarDark` |

## 二、要做的改动（逐条钉死）

### 1. `SidebarPalette.Light.xaml` 全板改值（只改值，键名一个不增不减）

```xml
<SolidColorBrush x:Key="NavBrush"        Color="#E9EEF7"/>  <!-- --side -->
<SolidColorBrush x:Key="NavInkBrush"     Color="#434852"/>  <!-- --ink2 -->
<SolidColorBrush x:Key="NavInkDimBrush"  Color="#7C8798"/>  <!-- --ink3 -->
<SolidColorBrush x:Key="NavGroupBrush"   Color="#93A0B4"/>  <!-- --ink4 -->
<SolidColorBrush x:Key="NavHoverBrush"   Color="#1A2564CF"/><!-- accent-soft ≈10% -->
<SolidColorBrush x:Key="NavSelBrush"     Color="#FFFFFFFF"/><!-- 选中=白底 -->
<SolidColorBrush x:Key="NavSelInkBrush"  Color="#2564CF"/>  <!-- --accent -->
<SolidColorBrush x:Key="NavHairBrush"    Color="#121E3C6E"/><!-- --hair -->
<SolidColorBrush x:Key="NavCountBgBrush" Color="#141E3C6E"/><!-- --cnt-bg -->
<SolidColorBrush x:Key="NavCountInkBrush" Color="#5B6472"/> <!-- --cnt-ink -->
```

选中项还要有**阴影**（`--sh-row` = `0 1px 3px rgba(30,60,110,.08)`）与**圆角 10**——WPF 侧用 `DropShadowEffect` 会毁 ClearType（A6 已裁定），**改用 1px `#141E3C6E` 描边 + 圆角 10 模拟浮起**，不许加 Effect。

### 2. `SidebarPalette.Dark.xaml` 按同一令牌派生

底 `#101317`（B5-F 已改，保持）；选中态改为 `--accent` 深色档 `#4E8AF0` 的 18% 底 + `#4E8AF0` 字；分组标签 `--ink4` 深色档 `#6E7887`；计数底 `rgba(255,255,255,.08)`、字 `#8A94A3`。**键集与浅板逐键相等**（契约测试会验）。

### 3. 尺寸与字级

- `C2Theme.xaml:29` `SideWidth` **240 → 248**；
- `MainWindow.xaml:13` `CaptionHeight` **64 → 76**，顶栏内容区随之居中；
- `C2Theme.xaml:24` `FontPageTitle` **20 → 22**（配 700 字重）；
- `C2Theme.xaml:17` `FontBody` **14 → 15.5**。
  **这一条会牵动整个 WPF 侧**（弹窗、侧栏、托盘菜单）。做完必须逐个走查："文字有没有被裁""按钮有没有撑破""侧栏项有没有换行"，每处截图为证。B5-F 当时特意绕开了它（见 B5-F 报告 §6.7），现在正面做。
- 导航项：高 **46**、圆角 **10**、左右内边距 14、图标与文字间距 12（先实测现值填进报告，再改）。

### 4. 品牌块（S9）

按 R7：32×32、圆角 10、`--accent` 实底、内是**一个静态图形标记**（不是汉堡菜单——那个图形会让人以为能点开收起侧栏，但它不可点）。右侧「工程管理」16/700。
图标沿用既有 `StreamGeometry` 纪律（16px 网格、圆头线帽、禁用文字符号充当图形）。**具体画什么图形由实施方从现有图标集里选一个中性标记（如方角勾或层叠块），并在报告里说明选了哪个、为什么。**

### 5. 默认侧栏改浅（S10）

世界 B 定稿形态是浅侧栏。把注册表 `SidebarDark` 的**默认值**改为 false（深色侧栏仍保留为可选开关，深色主题下仍恒用深侧栏）。**已有用户设置不覆盖**——只改"没有设过时的默认值"。

## 三、不做的事

- 不动 `app.css` 的 `:root`（已与 R7 逐条一致）；
- 不动内容区任何 razor（内容区已对齐）；
- 不动业务逻辑、不动 Core、不碰冻结代码；
- 弹窗只做被 `FontBody` 牵动的**回归修补**，不做重新设计（弹窗重做另议）。

## 四、Gates 与 DoD

| 项 | 要求 |
|---|---|
| 构建 | 树外 ArtifactsPath 全新 Debug + Release，`-warnaserror`，双 0 |
| 测试 | Core 623 / App 全绿；`SidebarCombos` 等契约断言随改值同步更新（**只改期望值，不许删断言**） |
| 走查 | `FontBody` 14→15.5 的连带影响逐处走查，截图为证 |
| 截图 | 改完重截 4 张：`浅侧栏-工作台`、`深侧栏-工作台`、`深色主题-工作台`、`新建弹窗`，存 `work\b6-shots\`（方法与红线同 `设计\52` §7：真机运行、探针库、不入库、严禁设计稿冒充） |
| 对照 | 报告里给一张「R7 定稿值 / 改前 / 改后」三列对照表，S1~S10 逐行 |
| 提交 | 归档 1 + 实施 1；逐文件 add；不 push、不出包 |
| 报告 | `docs\验收记录\B6-实施报告.md`（`Set-Content -Encoding UTF8`），最后一句「已暂停，等待设计方验收」 |
