# CR-B8 · 设计方验收

> 验收人：Grok ｜ 2026-08-18 ｜ 对照金标 `设计\105-终稿-审定.html` + 任务单 `设计\106-CR-B8-甲方案UI落地-luna.md`
> 实施未提交，相对 `c8e388f` 工作树脏。Luna 自报见 `docs\验收记录\CR-B8-实施报告.md`。
> **裁定：有条件通过。** 壳与六页已落地，可交给下一 agent 修残留，不要重做 P0–P5。

---

## 一、总判

| 项 | 裁定 |
| --- | --- |
| 总体 | **有条件通过**（结构达标，有 2 个必须修、若干应修） |
| 禁区 | 守住。Core / 契约 / schema / SeedInput 未动 |
| 重做整单？ | **不要。** 下一手只修 §三 清单 |

---

## 二、对照 106 勾选

| 106 要求 | 结果 | 证据 |
| --- | --- | --- |
| 六栏 今日/问题/待办/记录/进度/设置，均有图标 | **过** | `MainViewModel` WorkNav 六 key；`IconNote` 已加；截图侧栏齐全 |
| `items` 拆成两入口，页内 tab 去掉 | **过** | `ItemsLive` 不再渲染分段；冲突不进主栏，进设置 |
| 甲·上景下纸，六张 wash 进 wwwroot | **过（待办 wash 切换见缺陷）** | `wwwroot/images/washes/` 六文件在；今日/问题/记录/进度/设置页头图对 |
| 清单静止成块 | **过** | 七屏截图行有白底+细边+缝 |
| 宽屏卷宗停靠、无厚遮罩 | **过** | `02-dossier-loaded.png` 列表仍在，无 scrim |
| 圈 ≠ 直接 DONE | **过** | 工作台圈走 `CompleteCommand` |
| 顶栏只留窗钮，Caption 36，侧栏 260 | **过** | `MainWindow.xaml` / `SideWidth` |
| 今日去瓷砖；待补全收成建议 | **过** | `01-today.png` |
| 推迟/闭环/终止/下一步带图标 | **过** | 卷宗底栏 |
| 远程 WebShell 六 key | **静态过，未真机** | `WebShell.razor` 已对齐；远程未开 |
| `dotnet build` 0 错 | **过** | Luna `work\b8\evidence\build.txt`；App 220 / Core 629 |
| `verify.ps1` | **未跑通** | 工作树脏，门禁拒跑（含本验收未提交的设计稿） |
| 探针 Check | **过** | Luna 报 items 58 不变 |

---

## 三、下一手必须修（按这个顺序）

### P1-1 待办页头错用问题壁纸

**现象：** `work\b8-shots\04-tasks.png` 侧栏是「待办」，页头却是暖墙（`wash-issues`），不是清水蓝 `wash-tasks`。

**根因：** 问题/待办共用一个 `ItemsHubViewModel` 实例。`CurrentPage` setter 同引用不 `PropertyChanged`（`MainViewModel.cs` ~202）。`AppShell.PageClass` 靠 `RequestedMode` 选 `page-issues` / `page-tasks`，但 AppShell 只订了 `App.PropertyChanged`，切两项时不重算，`.main` 的 wash class 卡住。

**改法（选一，不要拆业务 VM）：**
- AppShell 同时订 `ItemsHub.PropertyChanged`（`RequestedMode`）；或
- `ShowPage("issues"|"tasks")` 即使 `CurrentPage` 相同也 `Raise(nameof(CurrentPage))`。

### P1-2 今日点第一条，卷宗常停在「正在载入」

Luna 已报：`WorkbenchLive` 点提醒行 → `OpenDossier`，现数据上会加载态或留着上一条。记录页点开是好的。入口仍是 `MainViewModel.OpenDossier` / `LoadDossierSafelyAsync`，**不要改 Core**。先对 `Dossier.LoadAsync` 与工作台传入的 card 是否同一套 `ItemCardViewModel`。

---

## 四、应修（视觉对齐 105，可同一轮）

1. **侧栏底仍是** `#E9EEF7`（`SidebarPalette.Light.xaml`），金标 `#F3F2F1`。改色板即可，注意 `XamlRenderSmokeTests` 若写死旧色。
2. **今日日期重复：** hero `h1` 已是「8月18日 周二」，副行又写「星期二」。副行只留逾期句。
3. **今日节头**「行点开卷宗 · 完成圈只进闭环」金标没有，删。
4. **记录**仍是一排类型/类别/标签下拉，比金标工具条。可收进页头右侧轻量筛选，不要挡列表。
5. **Hero 一律白字**（`.main .hero{color:#fff}`）。记录亚麻底偏亮，对比弱。按页给深/浅字，或给 hero 一条很轻的底渐变。
6. **添加条**金标是底栏虚线描边药丸，现实现是纸底居中虚线。可收到 105。
7. 远程电路未开，未目验。下一手若动壳，补一次远程或至少 `WebShell` 静态对照。

不要动：闭环写路径、待补全字段规则、问题四分类过滤。

---

## 五、给接手 agent 的入口

```
视觉金标：设计\105-终稿-审定.html
任务单：  设计\106-CR-B8-甲方案UI落地-luna.md（禁区仍有效）
本验收：  docs\验收记录\CR-B8-设计方验收.md
Luna 自报：docs\验收记录\CR-B8-实施报告.md
桌面截图：work\b8-shots\01-today.png … 07-settings.png
```

工作树未提交。先不要 `verify.ps1`（会因设计稿+实现一起脏而拒跑）。修完 P1 再由设计方决定提交切分（实现 / 设计稿分开 commit）。

派活可写：

> 接 CR-B8 残留，不要重做六页。只修 `docs\验收记录\CR-B8-设计方验收.md` §三 P1-1、P1-2，能顺手再做 §四。对照 `设计\105`。禁区同 106。

---

已暂停，等待下一手修完再复验。
