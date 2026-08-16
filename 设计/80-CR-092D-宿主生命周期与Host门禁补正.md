# 80 · CR-092D — CR-092C 验收补正：宿主生命周期串行化 + Host 全管线门禁

> **2026-08-16 设计方验收：核心实现提交 `59aa227` 保留，但本单暂不闭环。** Host 全管线与串行槽代码成立；A7 暴露 `SettingsLive` 的绑定模式 radio 不写 VM，且“8 个重叠 Restart”测试实际为顺序调用。后续唯一执行入口为 `设计\83-CR-092E-绑定模式入口与并发证据补正.md`；不得 amend/revert `59aa227`，CR-094 继续冻结。

> Designer: Codex（接任）｜2026-08-16｜前置：CR-092C 实现提交 `6083b35`，**设计方验收未通过**
> **agent A 专用**：主树 `D:\CCSwitch\claude\site-windows-r2`，分支 `master`。本单完成前不得开工 CR-094，不得读写 agent B 的 worktree。

## 〇·裁定：`6083b35` 保留，不 amend；先封死宿主状态机再谈上线

CR-092C 的地址 policy、Tailscale 范围、Host/Origin 正常路径与环境变量闸均成立，**不推翻、不重写**。验收退回只因两条结构性问题：

1. `RemoteHost.Instance` 在 `StartAsync` 完成后才发布，Start / Restart / Dispose 没有同一把异步闸；设置页又 fire-and-forget，快速连续变更可能同时拉起两个宿主。不同端口时可留下**无人跟踪的旧监听**，这在绑定/口令路径上是阻断项。
2. `UseStaticFiles()` 位于 Host 中间件之前，命中静态资源会短路，故“不允许的 Host 一律 400”并未覆盖全管线。

本单是 CR-092C 的**新补正提交**。保留 `6083b35` 及其报告作为首轮实现证据；不 amend、不 revert、不把问题藏进报告措辞。

## 一·文件所有权（表外出现在 `git status` = 失败）

| 文件 | 动作 |
|---|---|
| `Services\SerializedHostSlot.cs` | **新增**。只管单实例异步生命周期，不懂端口、HTTP、VM。 |
| `Services\RemoteHost.cs` | Start / Restart / Stop / Dispose 全部接入串行槽；启动失败清理半成品；Host 中间件移到静态文件之前；端口解析拆纯函数。 |
| `ViewModels\SettingsViewModel.cs` | 不再直接 Dispose；所有宿主任务有统一 async 包装、catch、状态刷新。 |
| `App.xaml.cs` | 启动与退出都走受控 API；启动异常必须观察并记日志。 |
| `tests\SiteWindows.App.Tests\SerializedHostSlotTests.cs` | **新增**。用假 host / `TaskCompletionSource` 做确定性并发测试。 |
| `tests\SiteWindows.App.Tests\RemoteHostSecurityTests.cs` | 追加完整端口解析纯函数，以及 Tailscale IPv4/IPv6/附加主机名的 Host 正反例。管线顺序由 A6 运行时证明。 |
| `docs\验收记录\CR092D-实施报告.md` | **新增**。只写本单 diff、测试与探针，不改写 CR092C 历史报告。 |

**不得动**：`BindAddressPolicy.cs` / `BindAddressPolicyTests.cs`、`AppSettingsService.cs`、`RemoteAccessCredential.cs`、任何 `*Live.razor`、Core、`app.css`、设计 79/81、agent B 文件。

## 二·先写 `SerializedHostSlot<T>`，先写并发测试

新增一个 internal、无业务知识的串行槽；接口固定为：

```csharp
internal sealed class SerializedHostSlot<T> where T : class
{
    public T? Current { get; }

    public Task<T?> EnsureStartedAsync(Func<Task<T?>> start);
    public Task<T?> RestartAsync(Func<T, Task> stop, Func<Task<T?>> start);
    public Task StopAsync(Func<T, Task> stop);
    public Task StopIfCurrentAsync(T expected, Func<T, Task> stop);
}
```

硬约束：

1. 四个入口共用同一个 `SemaphoreSlim(1, 1)`；`start` / `stop` **都在闸内 await 到结束**。
2. `Current` 用 `Volatile.Read/Write`（或等价线程安全读写），不得公开 setter。
3. `EnsureStartedAsync` 并发调用 N 次，`start` 只能执行 1 次。
4. `RestartAsync` 必须先完整 stop 旧实例、清槽，再 start 新实例；stop 失败时不得偷偷启动第二个。
5. start 抛错时槽保持 null，下一次允许重试；不得塞假实例制造“已启动”。
6. `StopIfCurrentAsync(old)` 在槽已换成 new 时不得误停 new。
7. 不许在槽内 catch 后吞错；清理由 `RemoteHost` 完成，错误继续交给调用方呈现。

测试一方法一行为，至少 6 条：并发 Ensure 只启动一次、Restart 最大活动实例数恒为 1、连续两次 Restart 最终指向最后实例、start 失败可重试、stop 失败不拉新、旧实例 Dispose 不误停新实例。**不用真实端口，不启动 exe。**

## 三·`RemoteHost` 只保留一个生命周期入口面

`RemoteHost.Instance` 改为只读代理 `SerializedHostSlot<RemoteHost>.Current`。保留现有外部名称以缩小 diff，但语义统一：

```csharp
public static RemoteHost? Instance => Slot.Current;
public static Task<RemoteHost?> StartIfConfiguredAsync(MainViewModel vm);
public static Task<RemoteHost?> RestartIfRunningAsync(MainViewModel vm);
public static Task StopAsync();
public ValueTask DisposeAsync(); // 仅 StopIfCurrentAsync(this)
```

实现约束：

- `StartIfConfiguredAsync` → `Slot.EnsureStartedAsync(() => StartConfiguredCoreAsync(vm))`。
- `RestartIfRunningAsync` → `Slot.RestartAsync(DisposeCoreAsync, () => StartConfiguredCoreAsync(vm))`；start 委托进入闸后再读当前设置，保证最后一次配置生效。
- `StopAsync` → `Slot.StopAsync(DisposeCoreAsync)`；设置页禁用、清口令、应用退出全部用它。
- `DisposeAsync` 只允许停止“槽里仍是自己”的实例，禁止旧引用把新宿主停掉。
- `StartConfiguredCoreAsync` 若在 Build / Start 任一步抛错，必须 dispose 已创建的半成品后再抛；`Instance` 不能残留。
- `DisposeCoreAsync` 是唯一真正调用 `_app.StopAsync` / `_app.DisposeAsync` 的地方；不得从已持槽锁的路径再调用公开 `DisposeAsync` 造成自锁。

`SettingsViewModel` 可继续从同步 setter 发起任务，但必须只发给一个 `ApplyRemoteTransitionAsync(...)` 包装：内部 `try/await/catch/finally`，失败时状态显示“远程宿主启动失败：…”、已绑地址显示“未监听”，并写 diagnostic log。**不许再出现裸 `_ = RemoteHost...` 或裸 `_ = running.DisposeAsync()`。**

`App.xaml.cs` 的启动同样加可观察包装；退出改 `await RemoteHost.StopAsync()`。退出失败沿现有退出策略记日志，不阻塞永久退出。

## 四·Host / Origin 中间件必须在静态文件之前

顺序固定：

```csharp
_app = builder.Build();
_app.Use(RemoteHostSecurityMiddleware); // Host + POST Origin
_app.UseStaticFiles();
_app.UseAuthentication();
_app.UseAuthorization();
_app.UseAntiforgery();
```

不要求把中间件拆新文件，但必须保证**所有路径**先过 Host：`/`、`/login`、`/_blazor/*`、`/css/app.css`、未来新增静态文件。登录页 CSS 仍允许匿名读取，区别只是 Host 必须合法。

追加运行时判据：

- `Host: evil.com` + `GET /css/app.css` → **400**，体仍为“主机名不被允许”。
- 合法 Host + `GET /css/app.css` → **200**。
- 原 C3/C4 再跑一次，400 / 403 / 302 不回归。

## 五·C5 改成纯解析契约；撤销无 instance 全进程负例

原设计 78 的“清 INSTANCE、只设 PORT 启动完整 exe”会落到生产 `AppKeyPath`，与本项目“碰真机器必须隔离”的总原则冲突。**本单正式撤销该运行步骤，不得为了补证据去启动无 instance 的探针。**

把端口决定拆为纯函数（形参名可等价，语义不可变）：

```csharp
internal static bool TryResolveListenPort(
    string? instance,
    string? environmentPort,
    bool settingsEnabled,
    int settingsPort,
    out int port);
```

生产包装只负责读取环境变量与 `AppSettingsService` 后调用纯函数。测试至少：

1. instance=null、env=5090、settings=false → false。
2. instance=null、env=5090、settings=true、settingsPort=5092 → true / **5092**（证明没有吃 env 5090）。
3. instance=wa、env=5090、settings=false → true / 5090。
4. instance=wa、env 越界或非数字、settings=false → false。

原报告 C5 的 unit 证据保留；本单以这 4 条完整解析测试销账，不再拿“启动前 curl”冒充启动验证。

## 六·验证（先纯代码，后探针）

探针仍用 instance `wa`、端口 5090、`work\wa\`。生产 v3.2 PID **23196** 不停不碰。顺序不可调：

| # | 步骤 | 判据 |
|---|---|---|
| A1 | `SerializedHostSlotTests` | §二至少 6 条全绿；测试期间不打开真实端口 |
| A2 | 安全单测 | BindAddressPolicy 原 18 条不减；RemoteHostSecurity 存量 8 条不减并追加 §五 |
| A3 | 树外门禁 | Release `-warnaserror` 0/0；Core 624/624；App 168 + 新增，全绿 |
| A4 | guard 启动前 | `probe-guard -Mode Env`、`-Mode Baseline -Tag wa` 均 exit 0，否则停 |
| A5 | 监听回归 | 默认与无 Tailscale 两档仍只有 `127.0.0.1:5090`；不得出现第二个 5090 listener |
| A6 | Host 全管线 | `/` 与 `/css/app.css` 的 evil Host 均 400；合法 Host 分别 302 / 200 |
| A7 | 连续重配 | 设置页快速交替“仅本机/Tailscale”10 轮，最后停在仅本机；等待 5 秒后仅 1 个 5090 listener、日志无端口占用/未观察异常，设置页显示与实际一致 |
| A8 | 鉴权抽查 | 匿名 `/` 302、匿名 negotiate 401、正确口令后 200/200 |
| A9 | 收尾 | 停探针、关浏览器、删 edge-profile；`probe-guard -Mode Check -Tag wa` exit 0；生产 PID 不变 |

A7 不是并发正确性的唯一证明，确定性证明来自 A1；A7 只防 UI 调用面接错。

## 七·自检、报告与提交

实现前后都跑并贴原始输出：

1. `rg -n "StartIfConfiguredAsync|RestartIfRunningAsync|StopAsync|DisposeAsync" src\SiteWindows.App\Services\RemoteHost.cs src\SiteWindows.App\ViewModels\SettingsViewModel.cs src\SiteWindows.App\App.xaml.cs`：逐条解释调用面；设置页不得有裸 RemoteHost fire-and-forget。
2. `rg -n -F -e "IPAddress.Any" -e "IPv6Any" -e "UseUrls" -e "http://+" src\SiteWindows.App`：空。
3. `git diff --check`：空；`git status --short` 只能出现 §一文件。

报告 `docs\验收记录\CR092D-实施报告.md` 必须写：退回原因、SerializedHostSlot 6 条测试逐条结果、端口纯函数 4 条、A1~A9 原始证据、树外门禁数字、probe-guard 三段输出。末句仍为「已暂停，等待设计方验收」。

新起 **1 个实现提交**，不得 amend `6083b35`；不 push、不出包、不 merge。CR-094 继续冻结。

## 八·停点

1. 任何测试或实测出现同时活动实例数 >1、旧端口仍监听、`Instance` 与实际 listener 不一致 → 立即停。
2. 为了写并发测试需要启动真实 Kestrel / 改系统网络 → 停，说明为什么假 host 不够；未经设计方批准不做。
3. Host 中间件前移后登录页 CSS、Blazor negotiate 或 WebSocket 受损 → 停，附完整请求/响应头。
4. guard 任一模式 exit 1、生产 PID 改变、生产注册表或数据库出现探针写入 → 立即停手，不得自行“修回后继续”。
