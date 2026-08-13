# 工程管理系统 · 总说明

> 最后更新：2026-08-12（v2.7：CR-065 R6 内容区打磨——主按钮渐变、行内软强调按钮、细滚动条、窗框自绘、侧栏深浅设置项 / 1.9→1.9 首启零迁移证明；v2.6：CR-064 WPF 药丸圆角修复；v2.5：CR-063 视觉刷新与技术欠账收口；v2.4：1.4→1.9 单次迁移证明）
> 写给三个月后的自己：这份文件是整套系统的入口，先看它再看别的。
> 本文件放在 `site-windows\` 根目录。

---

## 一、这是什么

一套自用的工程记录与任务管理系统，两端组成：

- **手机端「闪记」**（Android）：现场快速记录，语音转文字、拍照、随手记
- **电脑端「工程管理」**（Windows）：台账管理、统计复盘、提醒、AI 辅助

两端通过 123 云盘 WebDAV 交换 JSON 文件同步，**没有服务器**，数据全在自己手里。

---

## 二、安装包在哪

安装包放在各自项目的 `发布\` 子目录里（大二进制，不入 git）：

```
site-windows\发布\工程管理-v2.7-2026-08-12.exe      201,867,950 B   电脑端，双击即用，免安装（当前版本）
site-record-app\发布\闪记-v0.21.1-arm64.apk         361 MB   手机端，传到手机安装
```

**电脑端**：自包含单文件，不需要装 .NET。放到固定位置后不要再移动（开机自启记录的是绝对路径）。
文件大小：`201,867,950` 字节
校验值 SHA256：`9C5EA8DD0DA548A0E999BAFD400005F2AF64692B2C448EB7CFEF273896DB9F9A`
v2 复制以 shadow 出厂，惰性不联网

现用 1.9 数据库升级到 v2.7 不改 schema（当前生产字节副本上已证明：首次及二次运行真实迁移器均 `AppliedChangeCount=0`、完整性 ok、全部应用表计数不变、仍为 shadow）；旧 1.4 数据库仍会自动连续迁移 8 步到 1.9。
上一版 v2.6（`CB4B23F7…`，schema 1.9）已移入 `发布\历史版本\`，不必再装。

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
设计\                    契约与需求文档（见第六节），改代码前先读
src\
  SiteWindows.Core\      数据层、写路径、同步、提醒、备份、AI —— 所有业务逻辑
  SiteWindows.App\       界面层（WPF），只消费 Core 接口，不直连数据库
tests\                   单测（当前 641 项：Core 554 + App 87）
docs\
  发布说明.md            打包与回滚
  验收记录\ 验收截图\ 测试输出\   各里程碑实测留档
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
| `site-console\设计\02-数据字典.md` | 数据结构权威（当前 schema 1.9） |
| `site-console\设计\03-同步协议.md` | 两端同步契约 |
| `site-console\设计\09-设计变更记录.md` | CR-001~009 全部裁决与理由 |
| `site-windows\设计\01-功能界面定稿.md` | 需求权威（功能 10 项 + 界面 10 项） |
| `site-windows\设计\00-立项与路线.md` | 里程碑 W0~W5 |
| `site-windows\设计\02-W5双轨对拍与退役方案.md` | 当前阶段操作手册 |

冲突优先级：**数据/同步契约（02、03）> 需求定稿（01）> 其他**。
（这三份共用契约现在物理上在 site-console\设计，W5 退役合并后迁到 site-windows\设计。）

---

## 七、可以删除的东西

`D:\CCSwitch\claude\_to_delete\` 整个目录可删（约 2 GB），内容全部是可再生的构建产物、一次性临时克隆、走查副本、早期快照和空目录。

另有 `D:\CCSwitch\claude\w4b-gate\` 因文件被占用没能移走，请一并手动删除。

**没有动的**（都是保险，别删）：三个仓库源码与 `.git`、site-console 本体与全部数据/备份/附件、所有设计文档与验收记录、两个 `发布\` 里的安装包。
