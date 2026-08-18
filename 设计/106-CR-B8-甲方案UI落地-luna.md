# 106 · CR-B8 — 甲方案 UI 落地（写给 GPT-5.6 Luna）

> Designer: Grok ｜ 2026-08-17 ｜ 实施方：**GPT-5.6 Luna** ｜ 视觉金标 `设计\105-终稿-审定.html`（浏览器打开）
> 用户已裁定：风格 Microsoft To Do；待办 / 问题拆成两页；背景 **甲 · 上景下纸**；清单静止即成块；六栏均有符号。
> 本单只改 **App 界面层**。Core / schema / 同步契约 / 文本输入协议 **冻结**。

---

## 〇·你是谁、怎么干

你是 GPT-5.6 Luna。按本单落地，不要重新设计。

| 你擅长 | 因此本单怎么写 |
| --- | --- |
| 按文件表改代码 | 每个阶段有「只许碰这些文件」 |
| 数字规格 | 间距、圆角、色值全部写死，不要自行「再美化」 |
| 分阶段提交 | P0→P5 顺序做；每期可独立编译、可目验 |
| 容易扩大范围 | §二禁区置顶；越界立刻停 |

**先做这三件事，再动代码：**

1. 用浏览器打开 `设计\105-终稿-审定.html`，把七屏看完。那是视觉金标，比本单里的形容词优先。
2. 读 `README-工程管理系统.md` 前两节 + `设计\92-报告与证据规范.md`。
3. 不要读 100–104（过程稿）。不要读 `设计\已归档\`。

报告按 `设计\92`。末句「已暂停，等待设计方验收」。

---

## 一·一句话

把桌面 + 远程壳改成：侧栏六项（今日 / 问题 / 待办 / 记录 / 工程进度 / 设置），内容区 **页头气氛图 + 灰纸底 + 每条白卡片**，卷宗改成右侧停靠纸，不要遮罩抽屉。

---

## 二·禁区（任一违反 = 停手回滚该文件）

1. **不碰** `src\SiteWindows.Core\`、`设计\契约\`、schema、同步、写路径语义。
2. **不碰** 文本输入方案（`SeedInput` / `SeedArea` / CR-093H：不回写 DOM）。不要引入为输入服务的 JS。
3. **不要** 新建智能列表导航（逾期 / 计划 / 待补全 / 重要）。待补全只是今日纸里的一行「建议」。
4. **不要** 把壁纸铺到清单底下（那是否决掉的乙方案）。气氛图只在 `.main` 的 **页头区域**露出来；清单必须坐在 `.sheet` 里。
5. **不要** 再把问题、待办合成一页顶部分段。`ItemsLive` 的 tab 拆掉，改成两个侧栏入口。
6. **不要** 让完成圈直接把事项标成 DONE 并消失。圈仍是入口；闭环走现有 `CloseCommand` / 闭环弹窗。
7. **不要** 删除「同步冲突」功能。它不进主六栏；入口收到设置页一角即可。
8. **不要** 重写 ViewModel 业务过滤逻辑（逾期分组、待补全字段、问题四分类）。只改壳和呈现。
9. **不要** 把行改回「无底无边、仅 hover 出阴影」。静止状态必须能看出一条一条的块。
10. 改完每期先 `dotnet build`，不要攒到最后。

---

## 三·信息架构（侧栏只许这六项）

| key | 显示名 | 图标（已有 Path） | 页面组件 |
| --- | --- | --- | --- |
| `workbench` | 今日 | `IconHome` | `WorkbenchLive` |
| `issues` | 问题 | `IconIssue` | `IssuesLive`（不要再包一层 tab） |
| `tasks` | 待办 | `IconTodo` | `TodoLive` |
| `stream` | 记录 | 新增 `IconNote`（本子：圆角矩形 + 三横线） | `RecordLive` |
| `progress` | 工程进度 | `IconProgress` | `ProgressLive` |
| `settings` | 设置 | `IconSettings` | `SettingsLive` |

现码 `MainViewModel` 是 `workbench / items / stream / progress / conflicts / settings`。本单把 `items` 拆成 `issues` + `tasks`，`conflicts` 移出主栏。

远程 `WebShell.razor` 的按钮必须与桌面六项 **同一组名字、同一顺序**。

角标：问题 = 未闭环问题数；待办 = 未闭环待办数。今日不要数字角标。逾期红点只挂在「待办」上（有逾期待办时）。

---

## 四·视觉规格（对着 105 抄，不要发明）

### 4.1 壳

| 件 | 值 |
| --- | --- |
| 侧栏宽 | **260px**（现 `SideWidth` 248，改资源） |
| 侧栏底 | `#F3F2F1` |
| 选中项 | 白底、圆角 7、轻阴影 `0 1px 2px rgba(0,0,0,.06)`，图标描边改强调色 |
| 项高 | 40px，图标 16，字 14 |
| WPF 顶栏 | 只留窗口按钮。`CaptionHeight` 收到 **36**。删「立即同步」「新建事项」和页标题双行 |
| 同步 | 侧栏底已有状态点，保留；「立即同步」进设置页（设置页已有） |
| 新建 | 每页纸底虚线「添加…」；快捷键 `Ctrl+M` 保留，仍走 `NewItemCommand` |

### 4.2 甲 · 上景下纸

内容列结构（Blazor，桌面和远程同一套）：

```
.main                    /* 铺页头图 cover；图从顶部往下，列表区被 sheet 盖住 */
  .hero                  /* 今日 min-height 168；其它页 140。左右 padding 40 */
  .body                  /* flex，padding 0 18px 16px，gap 12 */
    .sheet               /* flex 1，底 #F2F3F5，圆角 16，阴影 0 10px 32px rgba(20,35,60,.13) */
      .rows              /* 滚动；每条 .row */
      .add               /* 底栏虚线添加 */
    .detail              /* 仅选中事项时出现，宽 368，白纸，同圆角阴影 */
```

壁纸文件（先复制到 `src\SiteWindows.App\wwwroot\images\washes\`）：

| 页 | 文件 | CSS |
| --- | --- | --- |
| 今日 | `scene-dawn.jpg` | `center 40% / cover` |
| 问题 | `wash-issues.jpg` | `center 30% / cover` |
| 待办 | `wash-tasks.jpg` | `center 20% / cover` |
| 记录 | `wash-records.jpg` | `center 28% / cover` |
| 工程进度 | `wash-progress.jpg` | `center 35% / cover` |
| 设置 | `wash-settings.jpg` | `center 30% / cover` |

源文件在 `设计\assets\`。发布时 `wwwroot` 必须跟 exe 一起走（现发布纪律不变）。

深色主题：壁纸上加一层 `rgba(0,0,0,.35)` 的遮罩，纸改用现有 `--panel`，不要另做六张夜景图。

### 4.3 行（静止必须成块）

```css
.row{
  background:#fff;
  border:1px solid rgba(20,35,60,.07);
  border-radius:12px;
  box-shadow:0 1px 2px rgba(20,35,60,.05);
  padding:13px 14px;
  margin-bottom:8px;
}
.row:hover{border-color:rgba(20,35,60,.12);box-shadow:0 4px 14px rgba(20,35,60,.08)}
.row.on{border-color:rgba(37,100,207,.28);background:#FBFCFE}
```

禁止：无边框 + 仅 hover 阴影。记录卡 `.rcard`、设置行 `.setrow`、进度指标块用同一套边+底。

完成圈：22px 圆，描边 `1.7px`；逾期砖红 `#C4311A`。圈仍是按钮，点了走现有完成/闭环命令，不要改成「勾掉即 DONE」。

### 4.4 卷宗（停靠，不是抽屉）

- 删掉全屏 `.scrim` 挡列表（桌面宽度 ≥ 1200）。
- `.detail` 与 `.sheet` 并排，同高，圆角 16。
- 窗口宽度 &lt; 1200 或远程窄屏：才允许改回右侧抽屉，但仍不要用厚遮罩把列表涂黑；遮罩最多 `rgba(0,0,0,.12)`。
- 按钮组（必须带图标，见 105 屏「今日+卷宗」）：

| 按钮 | 样式 |
| --- | --- |
| 推迟 | 白底 + 1px `#E2E4E8` + 时钟图标 |
| 完成闭环 | 蓝底 `#2564CF` + 白勾 |
| 终止 | 白底 + 1px `#EFD5D1` + 砖红叉 |
| + 下一步 | 浅蓝底 `#F0F5FC` 胶囊，不是纯文字链 |

高度 36，圆角 8，图标与字 gap 7。

### 4.5 今日内容

- **删掉** 四张指标瓷砖（`.tiles`）。
- 页头：早上好 / 大日期 / 「星期X · N 件逾期」。
- 纸里只放：已逾期、今天到期（可空）、建议条（待补全入口）。
- 22 条待补全 **不要** 倒进今日列表；点「查看」再进补全队列（可仍用现 `CompletionQueue`，单独一段或现弹窗，不要铺满今日）。

### 4.6 问题 / 待办

- 问题：按分类分节（空分类不渲染）。现 `IssuesLive` 已是这样。
- 待办：按截止分节（逾期 / 本周 / 以后）。现 `TodoLive` 分组可保留，**去掉行内状态下拉**。状态只在卷宗里改。
- 行上不要同时出现方框多选 + 完成圈两套。批量选择用现有批量条即可，但默认行不要方框。

### 4.7 记录 / 进度 / 设置

- 记录：保留按天 + 照片；月历不要做成滴答式左右分栏控制室。现有月历/列表分段可留，默认列表。
- 进度：横道留下；六格指标收到纸顶 4 个小块（全部 / 已完成 / 推进 / 滞后），不要再做满屏瓷砖墙。
- 设置：每条设置也是白卡片，不要一长条无分割。

---

## 五·文件所有权

**只许改这些（按需，不是每期全改）：**

```
src/SiteWindows.App/MainWindow.xaml
src/SiteWindows.App/MainWindow.xaml.cs
src/SiteWindows.App/Themes/C2Theme.xaml
src/SiteWindows.App/ViewModels/MainViewModel.cs
src/SiteWindows.App/Ui/AppShell.razor
src/SiteWindows.App/Ui/WebShell.razor
src/SiteWindows.App/Ui/ItemsLive.razor          /* 拆掉 tab，或改为按路由转 Todo/Issues */
src/SiteWindows.App/Ui/WorkbenchLive.razor
src/SiteWindows.App/Ui/TodoLive.razor
src/SiteWindows.App/Ui/IssuesLive.razor
src/SiteWindows.App/Ui/RecordLive.razor
src/SiteWindows.App/Ui/ProgressLive.razor
src/SiteWindows.App/Ui/SettingsLive.razor
src/SiteWindows.App/Ui/DossierLive.razor
src/SiteWindows.App/wwwroot/css/app.css
src/SiteWindows.App/wwwroot/images/washes/*     /* 新建，从 设计\assets 复制 */
src/SiteWindows.App/SiteWindows.App.csproj      /* 仅当需要保证 washes 进发布 */
```

测试若因导航 key 变更而红：只改 **App.Tests 里断言导航文案/key 的测试**，不要为了让测试绿去改 Core。

`ItemsHubViewModel` 可留作薄封装，也可让 `MainViewModel` 直接持有 `Todo` / `Issues`。不要重写两个 VM 的过滤。

---

## 六·分期（按这个顺序，不要平行乱改）

### P0 · 壳 + 资产 + 令牌

1. 复制 6 张 wash/scene 到 `wwwroot\images\washes\`。
2. `app.css` 追加 §四的 `.main/.hero/.sheet/.row/.detail/.btn` 块。**不要删** 现有 R7 令牌，新块写在文件后部。
3. 侧栏六项 + `IconNote` + `SideWidth=260`。
4. WPF 顶栏收到 36，去掉标题和两个按钮。
5. `AppShell` / `WebShell` 按六 key 切页；卷宗先仍可用抽屉，P3 再改停靠。

验收：六项能点开对应旧页；壁纸文件在磁盘上；编译过。

### P1 · 今日

`WorkbenchLive`：去瓷砖；hero + sheet；逾期/今日到期用 `.row`；待补全收成建议条。

验收：对照 105 第一屏。没有四张大数字卡。

### P2 · 问题 / 待办拆页

侧栏两项；去掉 `ItemsLive` 顶部分段。行去状态下拉、去方框。用 `.row` 成块。

验收：对照 105 问题/待办两屏。从今日点一条「到所在页」仍能进对的那一页（保留 `RequestedMode` 或改成导航 key）。

### P3 · 卷宗停靠

`IsDrawerOpen` 时：宽屏 `.sheet` + `.detail` 并排，无厚 scrim。按钮改成 §4.4 那一组。`DossierLive` 内部字段顺序按 105：标题 → 下一步块 → +下一步 → 属性行 → 脚注 → 底栏按钮。

验收：对照 105 第二屏。Esc / × 仍关闭。

### P4 · 记录 / 进度 / 设置套甲

三页换上对应 wash + sheet。记录卡、进度指标、设置行用同一成块规格。

验收：对照 105 第五～七屏。

### P5 · 对齐与门禁

桌面 + 远程同一壳。`Ctrl+M` 仍开新建。跑 `设计\92` 两闸。截图七屏放 `docs\验收截图\` 或 `work\b8-shots\`。

---

## 七·验证（Luna 自己勾）

- [ ] `dotnet build src\SiteWindows.App\SiteWindows.App.csproj` 0 错
- [ ] 未改 Core 工程文件
- [ ] 六栏文案与 105 一致，每项有图标
- [ ] 今日无瓷砖；待补全不是 22 行铺开
- [ ] 任意页清单不悬停也能看出条与条的缝
- [ ] 宽屏点开事项：列表还在，右边是纸，不是 480 抽屉罩黑
- [ ] 推迟/闭环/终止/下一步四键有图标
- [ ] 远程 `WebShell` 六项能切，壁纸能加载（`wwwroot` 路径对）
- [ ] 文本框仍走 `SeedInput`/`SeedArea`，没有新的 input 回写 JS

---

## 八·停点

1. 为了对齐视觉去改关闭/推迟/补全的写路径或状态机 → 停。
2. 导航拆页导致远程电路或「到所在页」预选坏了，你打算重写 Hub → 停，先问。
3. 壁纸在 WebView2 里 404：先查发布目录是否带上 `wwwroot\images\washes`，不要改成嵌入资源大手术。
4. `verify.ps1` 改动面越界 → 按 92 停。

做完 P5 写报告，**不要**在报告里复述本单。
