# 66 · CR-090 — 远程界面 spike（Blazor Server 自托管可行性验证）

> Designer: Fable ｜ 2026-08-15 ｜ Base: local `master`（HEAD 含 3b10f6c）｜ 依据：`设计\65` 选型调研，用户已拍板（①接受电脑侧无离线 ②GO spike）
> 性质：**spike，GO/NO-GO 验证**，同 CR-070 先例。产物 = 真机证据 + 结论报告 + 用户目验。**产品代码零改动**（硬红线，见 §0-7）。spike 全部活在 `work\CR090-spike\`（gitignore，不入库）。
> 澄清：spike 在**台式机**上跑（服务端=台式机自己），不等笔记本移交；移交是 v4.0 上线的前置。

## 一、要验证的两个难点（`设计\65` §4.3，spike 的全部意义）

1. **弹窗同步模态**：产品的 `IAppInteraction` 是同步 bool 接缝，靠 `BlazorDialogHost` 的 `Dispatcher.PushFrame` 阻塞抽水——这是 WPF 专属机制，Blazor Server 电路线程上没有。
2. **VM 单线程假设**：全部 VM 假定单 UI 线程；Blazor Server 电路跑在线程池上，多会话并发访问必须定序。

### 钉死的主假设（方案甲，优先验证）

**专用应用线程 + 真 WPF Dispatcher**：spike 宿主启动时开一条专用 STA 线程，在其上 `Dispatcher.Run()` 跑一个真 WPF Dispatcher；**整个 VM 图（MainViewModel 及其页面 VM）、`BlazorDialogHost`、`BlazorAppInteraction` 原样活在这条线程上**。浏览器电路是远程视图：

- 所有交互（按钮点击→Exec 命令）统一 `appDispatcher.InvokeAsync(...)` 封送进应用线程；
- VM 的 `PropertyChanged`/`CollectionChanged` 在应用线程发出，现有组件的 `OnVmChanged => _ = InvokeAsync(StateHasChanged)` 恰好是电路安全的（Blazor 的 `InvokeAsync` 自动封送回电路）——**现有钩子模式有望原样可用**；
- 弹窗：VM 命令在应用线程上调 `AppInteraction.Current.ShowXxx` → `PushFrame` 在**应用线程**上抽水（不阻塞任何电路线程）→ `DialogHost.razor` 收 Changed 事件 → 电路渲染弹窗 → 用户点按钮封送回应用线程 → `Complete` 结束 frame。**若成立：产品弹窗栈零改动直接复用。**

若方案甲某环节失败：**停点，把失败位置与机理写死在报告里**（file:line + 现象），并简要评估方案乙（接缝异步化的改动面），**不许在 spike 里擅自开始改产品代码**。

## §0 安全红线（继承 `设计\58` §0 全部六条，另加五条；违反即停机）

继承六条照旧：探针库=备份副本复制到 `work\CR090-spike\probe.db`、路径硬断言（含 `\work\` 且 ≠ 生产库）、`--db`/`SITE_WINDOWS_DB` 双设、生产 PID 42100 不停不碰、生产库前后 SHA 对拍 + 今日无 task-* 新增/闭环只读证据、临时产物不入库。

新增五条（本 spike 特有）：

- **0-A 假同步配置强制**：spike 里 MainViewModel 会启动同步引擎——**必须**用 `work\CR090-spike\config.json` 假配置（`site_record_dir` 指 work 内本地目录，无 webdav 段）。**绝不允许 spike 连真实 123 云盘**——生产实例正在与云盘对账，第二个同步者会写坏云端状态。启动前断言 config 路径含 `\work\`。
- **0-B 网络边界**：Kestrel 只绑 `localhost` + 本机局域网地址；**禁止**任何公网暴露、端口映射、frp/内网穿透；Windows 防火墙放行仅限"专用网络"。Tailscale **不在本 spike 范围**（属用户自装工具，v4.0 阶段再上）。
- **0-C 收证即停**：目验与截图完成后关停 spike 服务进程，不留常驻。
- **0-D 设置页开关不碰**：注册表（主题/侧栏/自启）是与生产应用共享的 HKCU 键。spike 目验**只读浏览设置页，不拨动任何开关**（拨了会写共享注册表影响生产实例）。
- **0-E 单实例锁说明**：spike 宿主不是 WPF App（不经 `App.xaml.cs`），不会触碰生产 mutex——直接构造 MainViewModel 即可，无需隔离 mutex hook。**因此本 spike 不许改 `SingleInstanceService`。**

## 二、spike 内容（全部在 `work\CR090-spike\`）

1. **宿主项目** `Spike.Host.csproj`：`net10.0-windows`、`UseWPF=true`（要 Dispatcher）、`Microsoft.NET.Sdk.Web` 或 Sdk.Razor+FrameworkReference AspNetCore；`ProjectReference` 指向 `src\SiteWindows.Core` 与 `src\SiteWindows.App`（**引用，不复制**——复用真组件是本 spike 的意义所在；若 WinExe 工程引用受阻，可在报告记录后改为 `<OutputType>Library</OutputType>` 的变通评估，但**不许改产品 csproj**，此路不通即停点报告）。
2. **应用线程启动**：照抄 `BlazorShellHost.Wire()` 的服务装配（AddSingleton 各 Context、`BlazorDialogHost.Current`、`AppInteraction.Current = new BlazorAppInteraction(new AppInteraction())`、Progress 装饰器），但在专用 Dispatcher 线程上构造 MainViewModel 并 `InitializeAsync`；`AppEnvironment` 经命令行/环境变量喂 `--db` 探针副本 + `--sync-config` 假配置。若构造中撞到硬 WPF 依赖（如必须有 `Application.Current` 的路径），**记录 file:line，尝试最小绕行（spike 侧 new 一个 `Application` 于该线程），仍不通即停点**。
3. **Blazor Server 管线**：`AddServerSideBlazor`；`_Host.cshtml` 挂 `AppShell`（产品的，原样）；静态资产：`UseStaticFiles` 指向 `src\SiteWindows.App\wwwroot\`（app.css + 思源字体原样服务）。
4. **照片端点**：`MapGet("/photos/{**path}")` 从现有照片根目录只读回流（对齐 `RecordPhotoServing` 的根解析；探针库照片路径若不存在则显示缺失占位即可，不算失败）。
5. **交互封送**：组件事件回调如何进应用线程——首选验证"现有组件不改、靠 `SynchronizationContext`/DispatcherSynchronizationContext 让电路回调直接跑在应用线程"；若不可行，spike 侧包一层轻量转发（**只写在 spike，不改产品组件**），记录改动面结论。

## 三、验证清单（逐项真跑，报告逐项给"实际观察"）

| # | 验证 | 判据 |
|---|---|---|
| V1 | 本机浏览器打开首页 | AppShell 渲染出世界 B 工作台，字体/样式正确（思源黑体在浏览器加载） |
| V2 | 六页导航 | 至少 工作台/待办/记录/问题库 四页正常渲染与滚动（进度/设置渲染即可，设置不拨开关） |
| V3 | **写路径** | 待办行内改状态/优先级 → 写入探针副本（edit_log 佐证）→ 列表刷新 |
| V4 | **弹窗模态（核心）** | 从浏览器打开"推迟"与"闭环"弹窗：出层、输入、提交/二次确认、写库、关闭、取消——全程电路不冻结、无死锁；PushFrame 在应用线程抽水的行为写入报告 |
| V5 | 卷宗抽屉 | 行点击开抽屉、ESC/遮罩关 |
| V6 | 照片 | 记录页照片经 `/photos` 端点显示（或缺失占位正常） |
| V7 | **第二台设备** | 同一局域网的另一设备（手机浏览器即可）访问台式机 IP:端口，完成 V1+V3+V4 的最小重复；主观记录输入延迟 |
| V8 | 双会话并发 | 两个浏览器会话同时开（台式机+手机），一边写一边看：无崩溃、无数据错乱（刷新后一致即可，不要求实时互推） |
| V9 | 生产隔离 | §0 六条+五条全部留证；spike 全程生产库/云盘/注册表零写 |

截图 ≥4 张存 `work\CR090-spike\shots\`：本机首页、弹窗二次确认态、手机浏览器访问、双会话并存（真机截图，禁设计稿）。

## 四、Gates 与 DoD

| 项 | 要求 |
|---|---|
| **产品代码零改动** | `git status` 干净（除报告文件）；`git diff` 为空——这是 spike 的第一门禁 |
| 产品门禁复跑 | 树外 Debug/Release 双 0 + Core 623 / App 129 全绿（证明引用式 spike 没有连带污染） |
| spike 自身 | 能编译能跑即可，不要求 -warnaserror |
| 提交 | 归档 1（设计\66）+ 报告 1（仅 `docs\验收记录\CR090-spike报告.md`，`Set-Content -Encoding UTF8`）；spike 代码留 `work\` 不入库；不 push、不出包 |
| 报告内容 | V1~V9 逐项实际观察（禁"应该能"）、方案甲各环节成败与机理、若有停点则 file:line+现象+方案乙改动面评估、§0 十一条留证、**GO/NO-GO 建议**、若 GO：v4.0 分期工作量的修正估算 |
| 收尾句 | 「已暂停，等待设计方验收」 |

## 五、GO 之后（本单不做，仅公示）

设计方验收 + 用户目验（用户在手机/第二设备上亲手点一遍）→ GO 则出 v4.0 分期总控（宿主与鉴权 → 六页远程 → 弹窗全量 → 照片/上传 → Tailscale 接入与加固），硬前置补齐：笔记本移交（A5R + `设计\45` P3）。NO-GO 则回 `设计\65` §五评估 PowerSync 路线。
