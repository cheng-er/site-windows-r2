# CR-093B~G 协议复核（设计方独立审查，`设计\88` §六 交付）

> 设计方 Fable ｜ 2026-08-16 ｜ 对象：工作树中未提交的 `VmTextInput.razor` / `VmTextCommitOrder.cs` / `VmTextOfferState.cs` / `wwwroot\js\vm-text-input.js`
> 门禁复核（我亲跑，树外 Release `-warnaserror`）：**0 警告 0 错误；Core 624/624、App 156/156** —— 数字属实。

## 〇·总评

| 维度 | 评价 |
|---|---|
| **代码手艺** | **好**。两个状态机类各二十余行、职责单一、`checked` 防溢出、命名清楚；测试覆盖扎实。挑不出脏活。 |
| **线程模型** | **正确**。`VmTextOfferState` 全部触点都在电路同步上下文（`OnParametersSet` / `OnAfterRenderAsync` / `await` 后的续体），`VmTextCommitOrder` 全部触点都在 `AppThread.Post` 内即 WPF 应用线程。两者各自单线程，无需加锁，与注释自述一致。**这条我逐个触点追过，成立。** |
| **协议形状** | **过重，且重的部分来源可指认**（见 §二）。 |
| **验证** | **缺最关键的一环**——零真浏览器证据。 |

## 一·逐条查证结论（我担心的都没成立，如实记）

| # | 我怀疑的 | 结论 |
|---|---|---|
| 1 | `ReadCurrentAsync` 的续体是否跑到了 WPF 线程去碰 `_offerState` | **不成立**。`tcs` 虽在应用线程 `SetResult`，但 `await read` 捕获的是电路上下文，续体回到电路线程。安全 |
| 2 | revision 乱序到达是否会让旧值覆盖新值 | **不成立**。三个产出点共用一个计数器且同线程递增，JS 侧 `revision <= lastRevision` 直接丢弃，先到后到都是高 revision 胜 |
| 3 | `pending === 0` 时 VM 写是否真的已完成 | **成立且正确**。`CommitAsync` 的 `tcs` 在 `OnCommit` 之后才 `SetResult`，故 JS 侧 promise 落定即等于 VM 已写 |
| 4 | settle 期间继续打字，`dirty` 会不会被误清 | **不成立**。`capturedGeneration` 比对挡住了；后续 `pending--` 再触发 `maybeSettle` 补上。**这一处设计是对的** |
| 5 | settle 读回失败后 `latestExternal` 变陈旧，会否落进 DOM | **不成立**。`tryApply` 要求 `!dirty`，失败路径下 `dirty` 保持 true，陈旧值进不去 |

**也就是说：这套协议在它自己设定的模型内是自洽的。我没找到功能性 bug。** 下面的问题不在"错"，在"重"和"没验"。

## 二·核心批评：**两条权威推送路径，其实只需要一条拉取路径**

组件同时存在两条把"权威值"送进 JS 的路径：

1. **推**：`OnParametersSet` → `Observe(Value)` → 下一次 `OnAfterRenderAsync` → `TryStartOffer` → `offerExternal(revision, value)`
2. **拉**：JS 失焦后 `ReadCurrentAsync()` → `CreateAuthoritySnapshot` 返回

**两条路径都会产出 revision，于是必须引入 revision 单调序来仲裁二者——`VmTextOfferState` 这个类的全部存在理由就是仲裁这场自己制造的冲突。** 若砍掉推送路径（JS 需要权威值时自己拉），`revision` / `_valueRevision` / `_startedValueRevision` / `_messageRevision` / `offerExternal` 一并消失，协议规模少一半以上。

### 由此派生的实际代价：**每次击键多一次 interop 往返**

父组件写法是 `Value="@Vm.SearchText"`。用户每敲一个字符 → VM 改 → 父组件重渲染 → `Observe` 看到新值 → `_valueRevision++` → `TryStartOffer` 返回 true → **`offerExternal` 把用户刚打的字回推给 JS**。

即每个字符：**进 1 次（`CommitAsync`）+ 出 1 次（`offerExternal`）**。JS 侧靠 `if (!dirty)` 挡住了它落 DOM，功能上无害，但：
- 本机看不出来；**Tailscale 上往返 30ms 时，每击键的 interop 流量翻倍**，而这一半纯属自己的回声；
- 这正是 `设计\88` 判定规则要用真机数据回答的问题之一。

## 三·其余可改项（都不阻塞，按轻重排）

1. **三参数指同一个属性**：`Value` / `OnCommit` / `ReadValue` 都指向 `Vm.X`。CR-094 有 **42 处**调用点，三处参数写错一处就是静默 bug（例如 `ReadValue` 拼错成另一个属性，只在失焦读回时才现形）。若最终保留组件，**应收敛为 get/set 两个参数**，并加一条契约测试断言三者一致。
2. **`invokeMethodAsync("CommitAsync", …)` 无 `.catch`**（`onInput` 内只有 `.finally`）。今天不会触发（`sequence` 从 1 起，`TryAccept` 只在 `<=0` 抛），但**电路断开时会产生未处理的 promise rejection**，控制台刷错。`pending--` 在 `finally` 里，状态不会错乱——只是噪音。加个 `.catch` 一行的事。
3. **`VmTextRevisionPayload` 的公开属性用小写 `revision` / `value`**，靠 `JsonPropertyName` 兜住。功能无碍，但违反本仓 C# 命名惯例。
4. **`settleSucceeded` 失败即 `return`、不重试** —— 注释写了"不自旋"，是有意的，认可；但**读回永久失败时 `dirty` 会一直挂着**，此后所有 `offerExternal` 都进不了 DOM（`if (!dirty)` 挡住）。当前需求下无外部更新，看不出来；将来弹窗预填场景要留意。

## 四·结论

**代码质量：好。协议设计：过度，且过度的来源是可指认、可拆除的（§二）。验证：不足以支撑验收。**

不因"重"就否定它——`设计\88` 的三臂对照实验会用真机数据回答"到底需不需要这么重"。**若 A 组（无 JS，`_seed` 永不重赋）在真浏览器里 10 轮零丢字，则三个搜索框不该背这套协议**；若 A 组失败，则本协议的复杂度成立，届时按 §二/§三 收敛后再验收。

无论走哪条，**§二那条"每击键多一次回声往返"必须修**——它在本机隐形，在 Tailscale 上直接变成手感问题，而 Tailscale 正是 v4.0 的目的地。
