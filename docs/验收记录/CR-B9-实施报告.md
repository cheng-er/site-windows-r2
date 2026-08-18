# CR-B9 · 实施报告

> 实施：Fable ｜ 2026-08-18 ｜ 任务单 `设计\107-CR-B9-B8残留修复.md`
> 上游 `docs\验收记录\CR-B8-设计方验收.md` §三 P1-1 / P1-2 + §四；金标 `设计\105-终稿-审定.html`；禁区同 `设计\106`。

## 一、判据表

| 判据 | 结果 | 说明 |
| --- | --- | --- |
| `dotnet build SiteWindows.sln -c Release -warnaserror` | PASS | 0 警告 0 错误 |
| `SiteWindows.App.Tests` | PASS | **226 / 0**（220 + 本单新增 6） |
| `SiteWindows.Core.Tests` | PASS | 629 / 0（Core 工程未改） |
| `desktop-smoke.ps1 -Tag b9ev` | PASS | 9 条判据全 PASS；点「推迟」→ 弹窗渲染 → 可关闭 → 渲染器存活 |
| 生产零污染（probe-guard） | PASS | items 58→58、闭环 38→38、edit_log 新增 0 行、注册表未改 |
| `probe-b9.ps1 -Tag ev`（本单专用） | PASS | **12 / 12**，见下 |
| `verify.ps1 -Baseline c8e388f` | **PASS** | 8 项判据全绿，原样贴在下方 |

`verify.ps1 -Baseline c8e388f -Allow .\work\gates\allow-crb9.txt`（提交后跑，原样贴）：

```
判据                   结果   说明
--                   --   --
工作树干净                PASS 0 个未提交条目
推送状态                 INFO ahead 4 / behind 0 / upstream github/master
提交范围                 INFO c8e388f -> HEAD，共 2 个提交
本轮无 amend            PASS 范围内 amend 条目 0 个
改动面在白名单内             PASS 共 44 文件，越界 0
Release -warnaserror PASS exit=0 警告=0
Core 测试              PASS 629 通过 / 0 失败
App 测试               PASS 226 通过 / 0 失败

[verify] 总判定：PASS
```

`probe-b9.ps1` 12 条（UIA 驱动 WPF 侧栏 + CDP 读 DOM）：

```
窗口已显示 / CDP 可连 / 界面渲染 / 问题页 wash / 待办页 wash / 切回问题 wash
今日有行 / 今日卷宗已载入 / 卷宗标题即首行 / 记录卷宗已载入 / 其余页 wash / 进程仍响应
```

**修复前后对照**（同一脚本、同一 exe 路径，只差本单代码）：

| 判据 | 修复前 | 修复后 |
| --- | --- | --- |
| 今日卷宗已载入 | FAIL（`[正在载入卷宗…]`） | PASS（`[蜗壳混凝土施工协同管理 待办 未处理 …]`） |
| 卷宗标题即首行 | FAIL | PASS |
| 三处 wash | PASS（见 §三 偏差 1） | PASS |

## 二、证据索引

```
work\b9\evidence\release-build.txt    Release -warnaserror 原始输出
work\b9\evidence\release-tests.txt    Release 全量测试原始输出
work\b9\evidence\probe-b9.txt         本单专用探针 12 判据原始输出
work\b9\evidence\desktop-smoke.txt    桌面点击烟测 + probe-guard 生产快照对照
work\b9\probe-b9.ps1                  探针脚本本体（UIA 选侧栏 + CDP 读 DOM）
work\b9\shots\p1-1-a-issues.png       问题页（暖墙）
work\b9\shots\p1-1-b-tasks.png        待办页（清水蓝）—— P1-1 判据
work\b9\shots\p1-1-c-issues-back.png  切回问题页
work\b9\shots\p1-2-today-dossier.png  今日点第一条，卷宗有内容 —— P1-2 判据
work\b9\shots\p1-2-record-dossier.png 记录页点开卷宗（对照）
work\b9\shots\tour-1-today.png        今日页全貌
work\b9\shots\tour-4-records.png      记录页（筛选已进页头）
work\b9\shots\tour-5-progress.png     工程进度页
work\b9\shots\tour-6-settings.png     设置页
```

## 三、偏差与停点

1. **P1-1 的根因与验收稿所推不同，且现码已不复现。**
   验收判据 `work\b8-shots\04-tasks.png` 是 20:26 拍的，而 `MainViewModel.cs` 20:24 才改成
   `PageTitle = key switch`；那个包里 `PageTitle` 还是 `page switch`，问题与待办同为
   `ItemsHubViewModel` → 同一句「待办事项」→ 不发通知 → 外壳不重算。改成按 key 之后顺带修好了。
   我按验收稿方案二把它落成显式的：`MainViewModel.cs:504` 同实例时 `Raise(nameof(CurrentPage))`，
   并给 `PageTitle` 加注释说明它自 B8 起无人消费、不得再被当通知源。
   没有加 `AppShell` 订阅 `ItemsHub`（方案一）：那是给同一件事加第二条通路。

2. **P1-2 是订阅时序，不是加载逻辑。** `DossierLive.razor:196` 原为 `AppThread.Post(HookAll)`，
   而 `MainViewModel.cs:526` 的 `OpenDossier` 先 `IsDrawerOpen = true`（同步渲染出本组件）再
   `LoadAsync`；库查询同步完成时整段灌数据都早于订阅，通知全丢。改 `RunOrPost` 就地订阅。
   未动 Core、未动 `LoadDossierSafelyAsync` 的任何逻辑。

3. **顺手修了一条同族的远程缺陷（§四-7 静态对照的产物）。**
   `WebShell.Go` 把 `hub.RequestedMode` 投递到应用线程，而 `ItemsLive` 按新 `_pageKey` 立即重建，
   重建常早于赋值到达 → 远程点「问题」渲染出待办。改成参数直传（`ItemsLive.razor` 新增
   `[Parameter] string? Mode`，`WebShell.razor:41` 传 `_pageKey`）。桌面路径不变。
   **远程仍未真机目验**：远程访问未设口令，本单不碰安全配置。

4. **改了一条门禁判据。** `tools\gates\desktop-smoke.ps1` 的「界面渲染」判 `.tile` 数 ≥ 1，
   而 CR-B8 按金标删掉了今日页四张瓷砖 —— 该判据此后每次必假失败。改判 `.main .row, .main .rcard`。
   这是门禁文件，不在 106 的文件所有权表内，特此点名。

5. **§四-1 顺带动了侧栏墨色。** 验收稿只点名底色 `#E9EEF7 → #F3F2F1`，但原墨是冷蓝调
   （`#434852 / #7C8798 / #5B6472`），压在暖灰底上发脏。一并换成金标的 `#2A2A2A / #8A8A8A`。
   `XamlRenderSmokeTests.SidebarCombos` 写死了旧色，同步改。

6. **`设计\101` 号段撞车。** `101-CR-100-批量处理与两处松绑.md`（我，v4.0）与
   `101-对标稿-ToDo方向.html`（设计方）同号。未擅自重命名他人文件，本单取 107。

7. **提交与门禁：已按设计方指示代为入库。** CR-B8 的实现从未提交，且与 B9 改在同一批文件上
   （`MainViewModel.cs`、`app.css`、五个 `*Live.razor` …），拆两个 commit 需对他人未提交的工作做
   hunk 手术，故合并为一刀。实际两刀：

   | commit | 内容 |
   | --- | --- |
   | `24c1a15` | 设计稿与文档：`设计\100`–`107`、`设计\assets\`、`设计\README.md`、三份验收/实施报告（20 文件） |
   | `eb51f2e` | 实现（B8 + B9）：`src\` / `tests\` / `tools\gates\` 共 24 文件，含六张 wash 与新增契约测试 |

   作者归属写在两条 commit message 与各文件抬头里，未冒名。**两条提交均未推送**（`ahead 4`）。
   白名单 `work\gates\allow-crb9.txt`（`work\` 在 .gitignore 内，与既往各单一致）。

8. **卷宗断点。** 停靠/抽屉的 1200px 断点吃的是 **WebView 宽度**：1440 窗口减 260 侧栏 = 1180，
   仍落窄屏分支，卷宗压在列表上（见 `p1-2-today-dossier.png`）。最大化时不触发。
   验收稿已判「宽屏停靠 过」，本单不改断点，只记在此备查。

9. **生产进程当前没在跑。** probe-guard 基线与 Check 都提示「基线时没有任何生产进程在跑」，
   因此本轮无法断言"生产进程未被弄死"（其余污染判据照常全绿）。若非有意关停，请确认。

## 四、新增互锁

`tests\SiteWindows.App.Tests\ShellNavigationAndDossierContractTests.cs`（6 条）：

- 同一页面实例连切两次，必须收到两次 `CurrentPage` 通知（**行为测试**；撤掉修复即红，已实测）。
- `ShowPage` 必须自己判 `ReferenceEquals` 并显式 `Raise`，不得回退到靠 `PageTitle` 顺带通知。
- `DossierLive.OnInitialized` 必须 `RunOrPost` 就地订阅，不得改回 `Post`。
- 六个 `page-*` 分支齐全、六张 wash 文件在场且一页一张。
- 页头浅色用 `#1B1B1B`，深色主题另有一套浅字（`§四-5` 的回归闸）。
- 远程壳必须把 `_pageKey` 直接传进 `ItemsLive`。

已暂停，等待设计方验收
