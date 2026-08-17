# 工程管理系统 · 总说明

> 最后更新：2026-08-17（**v3.8：任务/问题改分段控件（左侧不再留白）；记录页筛选去「部位」、类型按实际数据生成、修掉选项重复；「新建事项」蓝底白字。v3.7：待办管理与问题库合并为「待办事项」一页（左栏切 任务/问题），问题排版与任务对标；隐藏三个从未使用的字段（部位/关联节点/手填提醒）。v3.6：修复设置页「远程访问」区排版重叠（目验反馈）。v3.5：桌面照片解除 24 张上限（每个照片根各注册一个虚拟主机）。v3.4：修复 v3.3 的致命卡死（页面内按钮开弹窗必死，AppThread.Post 一律投递）。v3.3：远程访问能力就位——可在设置页开启后用手机/别的电脑的浏览器访问本机（默认关闭，需设口令；CR-092 系列）；旧 WPF 弹窗全部拆除，六页+抽屉+13 个弹窗统一走 Blazor 单壳（CR-097/093/094）；照片在浏览器端可显示（CR-095）；文本输入丢字修复（CR-093H 定案：不回写 DOM）**。v3.2：全部弹窗改走浏览器（B7 系列 11 个弹窗 Blazor 化，世界 B 样式统一）+ 同步"已延后"失败日志去重（CR-091，不再每 2 分钟刷一行）。v3.1：窗体外壳对齐世界 B——侧栏改冷蓝灰 #E9EEF7、选中白底、宽 248；顶栏 76、页标题 22；全局正文 15.5；品牌块去汉堡图标；默认侧栏改浅。v3.0：界面全面改版完成——六页与卷宗抽屉全部走 Blazor 单壳，旧 WPF 页面拆除，深色主题由令牌派生，目验精修 16 项；状态词表统一为「跟进中」。v2.16：工程进度与设置改走 Blazor 活页；问题库看板改横排纵分区；分条清单展开与卷宗抽屉空字段修正。v2.15：待办与问题库 Blazor 活页目验微调（下拉角标/看板降噪）。v2.14：待办与问题库改走 Blazor 活页（看板/统计/批量）。v2.13：记录页改走 Blazor 活页（照片直显/月历）。v2.12：今日工作台改走 Blazor 活页。v2.11：渲染锐化 + 主按钮扁平重绘。v2.10：默认库迁到 site-windows\data，首启 1.9→2.3 自动迁移）
> 写给三个月后的自己：这份文件是整套系统的入口，先看它再看别的。
> 本文件在主仓 `site-windows\` 与副本仓 `site-windows-r2\` 各有一份；日常改代码在副本仓。

---

## 一、这是什么

一套自用的工程记录与任务管理系统，两端组成：

- **手机端「闪记」**（Android）：现场快速记录，语音转文字、拍照、随手记
- **电脑端「工程管理」**（Windows）：台账管理、统计复盘、提醒、AI 辅助

两端通过 123 云盘 WebDAV 交换 JSON 文件同步，**没有服务器**，数据全在自己手里。

> 2026-08-13 裁决：电脑间复制（C2C v1 / Replication V2）冻结不启用，系统按「一手机 + 一电脑」运行；依据与重启条件见 设计\44。

### 当前技术路线一句话

UI = Blazor Hybrid（WPF 壳 + 单 BlazorWebView + 世界 B 令牌）；数据 = SQLite schema 2.3，单写者；互通 = **权威端常驻 + 远程访问**，手机走 123 云盘 WebDAV，C2C/V2 冻结。

---

## 二、安装包在哪

安装包放在各自项目的 `发布\` 子目录里（大二进制，不入 git）：

```
site-windows-r2\发布\工程管理-v3.8-2026-08-17.exe      231,165,867 B   电脑端，与同目录 wwwroot 一起放置（当前版本）
site-record-app\发布\闪记-v0.21.1-arm64.apk         361 MB   手机端，传到手机安装
```

**电脑端**：自包含单文件，不需要装 .NET。放到固定位置后不要再移动（开机自启记录的是绝对路径）。v2.12 起 HostPage 与思源黑体在同目录 wwwroot，须与 exe 一起放置。
文件大小：`231,165,867` 字节
校验值 SHA256：`2B2BC64A587837DF19B25B78CD75CF8B27CE992797382BA8A75FCEDCDE94758B`
v2 复制以 shadow 出厂，惰性不联网

**比 v3.2 大了约 26 MB 是正常的**：v3.3 内嵌了远程访问用的 Web 宿主（ASP.NET Core），自包含单文件会把这套运行时一起打进去。功能本身**默认关闭**（见下）。

首启对 1.9 库自动迁移到 2.3，迁移前自动在线备份（旧 1.4 库仍会先连续迁到 1.9 再升到 2.3）。
**v3.2 起不动数据库**：迁移与数据层代码相对 v3.2 零改动，当前 2.3 的库首启即 no-op。

⚠ **v3.3 有致命缺陷，已移入历史版本，不要再装**：页面内按钮（抽屉「编辑」、行内「推迟/确认入账」等）打开弹窗会锁死整个程序且关不掉。根因与修复见 `docs\验收记录\` 下的 v3.4 卡死修复记录。
**v3.4 就是这条的修复版。** 万一 v3.4 仍有问题，回滚用 **v3.1**（`发布\历史版本\工程管理-v3.1-2026-08-15.exe`，B7 之前弹窗仍是 WPF，不含该缺陷）——**v3.2/v3.3 都带这个缺陷，别回退到它们。**

**远程访问默认关闭**（v3.3 新增，两道闸都要过才会启动）：注册表 `RemoteEnabled` 默认 0，且必须在设置页设过远程口令。两者缺一，程序连端口都不监听——不设置就跟以前完全一样。要用见设置页「远程访问」区。

**手机端**：arm64 版本。安装后打开设置页确认「与电脑端同步」是开的。
校验值 SHA256：`685e68e80c907603c86f0706dec70a48b0aac24974a6a6bfa86100845b038663`

以后重新构建出的新版本，也复制到对应的 `发布\` 目录并带上版本号与日期，不要只留在构建输出目录里——那些目录会被清理。

---

## 三、目录结构（目标：两个主力文件夹）

| 目录 | 是什么 | 状态 |
| --- | --- | --- |
| `site-windows\` | 电脑端源码（C#/.NET 10 + WPF）+ 共用设计文档 | **主力**，日常在这里改 |
| `site-record-app\` | 手机端源码（Kotlin/Android） | **主力**，日常在这里改 |
| `site-console\` | 旧版电脑端（Python）+ **实时数据库** | **W5 期间保留**，退役时并入 site-windows |

> **为什么 site-console 还在**：它装着实时数据库、每日备份、历史照片、以及两端共用的契约文档。W5 双轨对拍期它同时是数据家园和回滚备胎，不能提前删。W5 跑通、旧版退役时，把 `data\` 与共用契约（02/03/09）并入 site-windows，届时就是干净的两文件夹。合并动作会改电脑端默认库路径并重新构建，所以放在退役时一次做完，不在 go-live 前动刚验过的 exe。

### site-windows 内部

```
README-工程管理系统.md   ← 本文件
发布\                    安装包（gitignore）
设计\                    契约与需求（先读 设计\README.md）
src\
  SiteWindows.Core\      数据层、写路径、同步、提醒、备份、AI —— 所有业务逻辑
  SiteWindows.App\       界面层（WPF），只消费 Core 接口，不直连数据库
tests\                   单测（Core 623 / App 115）
docs\                    发布说明、验收记录、测试输出（见 docs\README.md）
work\                    CR 中间产物（gitignore，不入库）
双轨注意.md
```

### site-record-app 内部

```
发布\                    APK（gitignore）
app\src\main\java\com\site\record\sync\   同步相关代码
docs\superpowers\plans\2026-08-08-item-pool-sync-v3.md   同步规格
```

---

## 四、数据在哪（最重要）

```
site-console\data\
├── console.db              ★ 唯一的数据库，全部记录都在这里
├── 备份\                     软件每日自动备份，保留 14 份
├── 迁移备份\                 早期迁移备份，保底不动
├── 附件\                     历史照片
└── M5开跑前底档-2026-08-10.db 手工存的整轮底档（按 W5 方案存）
```

**数据库只有一个**：新旧两版电脑端读写同一个 `console.db`。这也是"同一时刻只能开一个电脑端"的原因。W5 退役合并后，数据库将迁到 `site-windows\data\`。

云端（123 云盘）：
```
/工地记录/
├── {日期}\{日期}.md          闪记每日日报
├── 原图\                     照片
├── 待办\上行.json            手机写、电脑读
├── 待办\下行.json            电脑写、手机读
└── 驾驶舱\手机快照.html      浏览器兜底查看
```

---

## 五、需要重新构建时

**电脑端**（需 .NET 10 SDK）：
```powershell
cd D:\CCSwitch\claude\site-windows
dotnet build SiteWindows.sln
dotnet test SiteWindows.sln
dotnet publish src\SiteWindows.App\SiteWindows.App.csproj -c Release -r win-x64 --self-contained -p:PublishSingleFile=true
```
产物在 `src\SiteWindows.App\bin\Release\net10.0-windows10.0.18362.0\win-x64\publish\`，**复制一份到 `site-windows\发布\`**。

**手机端**（需 Android Studio / JDK）：
```powershell
cd D:\CCSwitch\claude\site-record-app
.\gradlew clean
.\gradlew testDebugUnitTest assembleRelease packagePurposeReleaseApk
```
产物在 `app\build\outputs\apk\purpose\`，**复制一份到 `site-record-app\发布\`**。

清理构建产物（磁盘紧张时随时可做，不影响源码）：
```powershell
cd D:\CCSwitch\claude\site-windows      ; dotnet clean
cd D:\CCSwitch\claude\site-record-app   ; .\gradlew clean
```

---

## 六、设计文档索引（改动前必读）

| 文档 | 内容 |
| --- | --- |
| `site-windows-r2\设计\README.md` | 现行文档索引与已归档说明 |
| `site-windows-r2\设计\契约\02-数据字典（现行）.md` | 数据结构权威（schema 2.3） |
| `site-windows-r2\设计\契约\03-同步协议（现行）.md` | 两端同步契约；C2C/V2 冻结 |
| `site-windows-r2\设计\44-架构收敛实施任务单.md` | 架构收敛与冻结裁决 |
| `site-windows-r2\设计\45-CR-A5-权威端迁移常驻笔记本.md` | 权威端常驻 |
| `site-windows-r2\设计\R7-定稿-世界B.html` | 现行视觉令牌（世界 B） |
| `site-windows-r2\设计\47-CR-B0-blazor-ui-migration-master-plan.md` | Blazor 迁移总控 |

冲突优先级：**数据/同步契约（`设计\契约\02`、`03`）> 架构冻结（44）> 权威端（45）> 其它现行任务单。**

---

## 七、可以删除的东西

`D:\CCSwitch\claude\_to_delete\` 整个目录可删（约 2 GB），内容全部是可再生的构建产物、一次性临时克隆、走查副本、早期快照和空目录。

`w4b-gate\` 与 38 个 `gate-*` / `*-artifacts` 构建产物目录已于 2026-08-17 清理（共 20.1 GB），其中 101 个非构建文本文件已备份到 `_归档-门禁文本证据\`。

**没有动的**（都是保险，别删）：三个仓库源码与 `.git`、site-console 本体与全部数据/备份/附件、所有设计文档与验收记录、两个 `发布\` 里的安装包。
