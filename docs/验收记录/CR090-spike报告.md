# CR-090 spike 收尾报告（CR-090B）

日期：2026-08-15  
执行依据：`设计\67-CR-090B-spike收尾验证.md`  
基线：`41d5d31` 已确认在当前 `HEAD 3b6fb71` 祖先链上。

## 一、预验记录引用

已先读 `docs\验收记录\CR090-设计方预验记录.md`。V1~V4 与 V8 半程均由设计方亲验留证，本轮未重做；本报告引用其结论，确认本轮未发现足以翻案的相反证据。

预验记录给出的 F1~F5 发现继续作为 v4.0 设计输入：F1 web 侧导航栏、F2 正式宿主走标准 Web 静态资产管线、F3 交互投递化、F4 `DispatcherFrame.Continue=false` 可唤醒、F5 照片通道转 base64/占位通道。本轮补验主要补齐 V5、V6、V8 刷新一致性、V9 收尾证据。

## 二、本单实际观察

| 项 | 实际观察 | 结论 |
|---|---|---|
| V5 抽屉开关 | `/__cr090/nav/todo` 后待办页显示 `共 23 条未闭环`。点击首行正文「副厂房装修质量提升和标准制定」后，右侧 `aside.drawer` 打开，遮罩可见，抽屉标题一致；ESC/遮罩关闭后 `drawerCount=0`、`scrimCount=0`。`/__cr090/status` 在点击后仍为 `initialized=true`、`currentPage=TodoViewModel`、`dialogActive=null`。 | 通过。行点击未卡死，抽屉开关正常。 |
| V6 记录页照片 | `/__cr090/nav/stream` 切记录页并切列表。记录页显示 `共 58 条`，`cardsWithPhotoArea=40`，`inlinePhotos=0`，`missingPhotos=53`，`cappedPhotos=0`；页面上照片区域渲染为「照片缺失」占位。 | 通过。该探针数据未解析到实际图片文件，但占位通道正常显示，符合判据“base64 内联或照片缺失占位正常显示”。 |
| V8 补全 | 两个会话同开待办页。窗口 A 将首行优先级从「跟进」改为「督办」；窗口 B 刷新后同一行显示「督办」。实际观察 B 在刷新前已自动更新为「督办」，属于加分项；A/B 页面均未崩溃。 | 通过。刷新一致性成立，实时互推也成立。 |
| V9 收尾 | 本轮完成后关闭 `edge-profile` 专属 Edge 进程；关闭 spike 宿主，控制台打印 `CR090_SPIKE_STOPPED`，`http://localhost:5090/__cr090/status` 已不可用。生产库只读复制后查询，今日 `id LIKE 'task-%' AND closed_at LIKE '2026-08-15%'` 为 0；PID 42100 仍在且 `Responding=true`；写报告前 `git status --short` 为空。 | 通过。 |

截图留存在 `work\CR090-spike\shots\`：`01-todo-page.png`、`02-drawer-open.png`、`03-records-photos.png`、`04-v8-window-a.png`、`05-v8-window-b-after-refresh.png`，另有桌面级双窗口并排截图 `06`~`09`。桌面并排截图中 Edge 独立档案弹出过扩展提示浮层，主判据以自动化结果与 `04/05` 两张干净页面截图为准。

附带发现：spike 服务日志中出现过一次早期电路异常：`TodoLive.BuildRenderTree` 枚举时 `Collection was modified; enumeration operation may not execute`，该电路随后关闭；后续 reload 后 V5/V8 主流程正常完成。此发现不推翻 GO，但支持 F3 在 v4.0 中不仅要封送命令入口，也应统一处理 `@bind` setter、集合变更与渲染枚举的线程/快照边界。

V7 按用户裁定不做：手机端定死为闪记 App，浏览器界面不面向手机；第二实体设备验证改为 v4.0 首装时用另一台电脑目验，本 spike 的 V8 双会话覆盖多会话本质。

## 三、§0 证据表

| 红线/证据项 | 本轮证据 |
|---|---|
| 探针库副本与路径硬断言 | 按单 §一原样执行启动脚本；`$db=D:\CCSwitch\claude\site-windows-r2\work\CR090-spike\probe.db`，路径断言通过，且不等于生产库 `D:\CCSwitch\claude\site-windows\data\console.db`。 |
| 双设与假同步配置 | 启动同时设置 `SITE_WINDOWS_DB`、`--db`、`--sync-config`；`config.json` 启动前检查不含 `webdav`，未连接真云盘。 |
| 只绑 localhost+局域网 | 控制台地址为 `http://localhost:5090`、`172.22.16.1:5090`、`192.168.137.1:5090`、`192.168.1.6:5090`；未见公网绑定。 |
| 生产 PID 42100 不停不碰 | `Get-Process -Id 42100` 返回 `工程管理-v3.1-2026-08-15`，路径 `D:\CCSwitch\claude\site-windows-r2\发布\工程管理-v3.1-2026-08-15.exe`，`Responding=true`。 |
| 生产库 SHA/mtime 对拍 | 查询前后 SHA256 均为 `8E36A032A84D5E39A4785BDDC87F2D8DEAFF0FCA3A6F9047948A6371941B162B`；mtime 为 `2026-08-15T09:33:02.1423169-07:00`。 |
| 今日生产无 task-* 闭环 | 只读复制到 `work\CR090-spike\prod-console-copy-20260815-093346.db` 后查询副本，`items` 表中 `id LIKE 'task-%' AND closed_at LIKE '2026-08-15%'` 计数为 0。 |
| 设置页只看不拨 | 本轮未进入设置页；引用预验 V2 的设置页只看不拨结论，无新增设置操作。 |
| 不动 SingleInstanceService | 本轮未改产品代码、未触碰 SingleInstanceService。 |
| 收证后关停服务与测试浏览器 | `edge-profile` 命令行过滤后无 Edge 进程；spike 宿主打印 `CR090_SPIKE_STOPPED`；5090 状态端点不可用。 |
| 产品代码零改动 | 写报告前 `git status --short` 为空；本轮后续仅新增本报告。`work\` 下脚本、截图、生产库副本不入库。 |

## 四、GO/NO-GO 建议

建议 GO。

理由：设计方预验已证明 v4.0 方向的关键假设成立；本轮 V5 证明 OpenCommand 抽屉路径可用且未冻结，V6 证明照片缺失占位通道可用，V8 证明双会话刷新一致性成立且实测自动互推，V9 证明生产库、生产 PID、假配置、浏览器与 spike 服务收尾均可控。

保留风险：`TodoLive` 曾出现一次集合枚举竞态电路异常，说明 v4.0 正式化时不能只处理弹窗触发命令，还要把组件事件、`@bind` setter、集合枚举快照/状态变更边界一起纳入 F3。该风险是修正项，不构成 NO-GO。

## 五、v4.0 修正工作量估算

| 分期 | 内容 | 估算 |
|---|---|---|
| P0 正式 Web 宿主骨架 | 专用 STA/WPF Dispatcher 承载 VM；正式 ASP.NET Core/Blazor Server 宿主；标准静态资产管线；生产/探针路径硬断言与假配置防线移植。 | 1.5~2.5 天 |
| F1 web 导航栏 | 补 web 侧导航栏，覆盖 workbench/todo/stream/issues/progress/settings；同步当前页标题/选中态；保留桌面 WPF 侧栏不受影响。 | 0.5~1 天 |
| F3 交互投递化 | 各 Live 组件统一 `Exec()` 入口改为向应用 Dispatcher `BeginInvoke` 投递；`@bind` setter 与 select/checkbox/text input 写入统一封送；集合枚举处按快照或 Dispatcher 边界处理；覆盖 OpenCommand、RingCommand、批量操作、状态/优先级变更、记录升格/闭环入口。 | 2~3 天 |
| 照片通道正式化 | 将 F5 的 base64/占位逻辑整理成正式 `/photos` 或授权内联策略，明确上限、缺失占位与日志。 | 0.5~1 天 |
| 多会话与回归验收 | 双窗口/双电脑 smoke；闭环弹窗方案甲′回归；生产库只读防线、假同步配置、设置页只看不拨、PID 不碰回归。 | 1~1.5 天 |

合计建议预留 5.5~9 天，其中 F1 与 F3 必做；F3 是本 spike 暴露的主要工程化硬点。

已暂停，等待设计方验收
