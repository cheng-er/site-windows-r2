# 58 · CR-B7 — 弹窗 Blazor 化：框架 + 首个弹窗打通（其余分批跟进）

> Designer: Fable ｜ 2026-08-15（**v2：加探针红线，重开**）｜ Base: local `master`（v3.1 / CR-B6 / B7-FIX 之后，HEAD 含 3a51544）
> 事实源：`site-windows\设计\R7-定稿-世界B.html`（弹窗视觉）+ 各弹窗现行 `.xaml`（绑定唯一事实源）。
> 流程：本地两提交（归档→实施）、逐文件 add、不 push、不出包。生产库零接触。
> **本单曾因探针漏 `--db` 误写生产库被整体回撤（见 `B7-FIX-验收.md`）。技术路线不变，唯一新增是下面 §0 探针红线。违反 §0 任一条即停机。**

## 〇·安全（探针红线 —— 本次事故根因，最高优先，违反即停机）

上次事故：验活探针漏传 `--db` → 回落应用默认解析 = 生产库 → 误闭环真事项。本单验活**必须**满足全部下列条件，任一不满足就**停机报告、绝不启动**：

1. **库路径硬断言**：任何"启动应用做验活"的脚本，**第一步**先断言目标库路径同时满足 (a) 含子串 `\work\`、(b) `-ne 'D:\CCSwitch\claude\site-windows\data\console.db'`；不满足即 `throw` 拒启。`--db` 与环境变量 `SITE_WINDOWS_DB` **双设**且指向**同一个** `work\b7-probe\` 副本。
2. **隔离实例**：验活探针必须走**隔离单实例 mutex**（临时 env 门控 hook，同 B5-F 取证先例：验完在**实施提交前拆除**）。**绝不复用生产 mutex** `Local\SiteWindows.App.SingleInstance`——否则会激活/撞上正在跑的生产实例。
3. **生产实例现在正在跑**（PID 42100，v3.1，占生产 mutex + 生产库）。**探针隔离后二者可并存**，但：探针**只连** `work\b7-probe\` 副本，**永不**连生产库；启动探针前先 `Get-CimInstance Win32_Process` 记录生产实例状态入报告。**不要去停生产实例**（那是用户在用的活库，B7 无权动它）。
4. **探针库只用备份副本**：从备份链复制一份到 `work\b7-probe\probe.db`（同 B5-F 方法），绝不默认解析、绝不指生产库。
5. **提交前拆临时 hook**：验活结束、进实施提交前，拆除所有临时探针 hook（隔离 mutex 门控、env 分支），`grep` 证明零残留，写进报告。
6. **生产库前后哈希对拍（终极安全网）**：B7 全过程**开始前**与**结束后**各记一次生产库 `D:\CCSwitch\claude\site-windows\data\console.db` 的 SHA256 与 mtime 入报告。**两次不一致 = 说明验活期间碰了生产库 = 立即停机报告**（生产库是活库，正常运行也会变；故此项判据是"agent 自己的任何动作不得导致它变"——做法=agent 全程不打开生产库、不启动连生产库的进程；若因用户的生产实例后台自跑导致变化，需在报告用审计 source 说明并与 agent 动作切割）。

> 说明：第 6 条的执行方式——agent 记录开始前 SHA；若结束后不同，**必须**能证明差异来自"用户那个 PID 42100 生产实例的正常后台备份/同步"（查 edit_log 尾部 source=win/win-sync 的时间戳），而**不是** agent 的探针。证明不了=按事故处置。

## 〇、为什么这样切（设计方定的范围，实施方不要扩大）

现在 13 个 WPF 弹窗都经**同一个同步接缝** `IAppInteraction`（`Services\AppInteraction.cs`）：每个 `ShowXxx(...)` 返回 `bool`，调用方（页面 VM 的命令里）**同步拿到结果就地分支**。每个弹窗的逻辑**早就在独立的 `*DialogViewModel` 里**，WPF 窗口只是个外壳（见 `NewItemDialog.xaml.cs:21-22`：`new XxxDialogViewModel(host, r => window.Dismiss(r), …)`）。

**关键结论**：把渲染从 WPF 窗口搬进 Blazor，**不需要改接缝、不需要改任何调用方、不需要改弹窗 VM**——只要复刻 `ShowDialog()` 内部干的事：压一个 `DispatcherFrame` 阻塞等结果。这一条是 B7 能低风险的全部原因。

**所以 B7 只做两件事**：① 建这套"Blazor 模态框架"；② 用**一个**弹窗（闭环 `CloseItemDialog`）把框架端到端打通验活。**其余 12 个弹窗本单一律不动**（仍走 WPF），分批在 B7-2/3/4 跟进（清单见 §6）。一次搬 13 个 + 接缝改造是多轮翻车的配方，明令禁止。

## 一、框架（本单的真正风险，务必先跑通再往下）

### 1.1 `BlazorDialogHost`（同步接缝的 Blazor 实现）

新增 `Ui\BlazorDialogHost.cs`：

- 持有 `Dispatcher`（构造时传入 `Application.Current.Dispatcher`）与一个"当前活动弹窗 VM"字段（`object? ActiveDialog`）+ `event Action? Changed`。
- `public bool ShowModal(object dialogVm)`：
  1. 断言在 UI 线程（`Dispatcher.CheckAccess()`），否则 `Dispatcher.Invoke` 回来；
  2. 记 `var frame = new DispatcherFrame();` 与 `bool result = false;`；
  3. 约定：弹窗 VM 的**完成回调**（就是各 VM 构造函数第二参 `Action<bool>`）已被接到 `r => { result = r; ActiveDialog = null; Changed?.Invoke(); frame.Continue = false; }`；
  4. `ActiveDialog = dialogVm; Changed?.Invoke();`（触发 DialogHost.razor 渲染出层）；
  5. `Dispatcher.PushFrame(frame);`（**阻塞并抽水**——WebView 继续渲染、按钮可点；这正是 WPF `ShowDialog` 的内核）；
  6. `return result;`
- `public static BlazorDialogHost? Current { get; set; }`（镜像 `AppInteraction.Current` 模式；`BlazorShellHost` 起壳时 set）。
- ESC / 点遮罩：由 DialogHost.razor 调 `Cancel()`＝`ActiveDialog=null; Changed?.Invoke(); frame.Continue=false; result=false`。**为此把 `frame`/`result` 存成字段**，别只做局部变量。仅当"当前弹窗允许取消"时才响应（沿用各弹窗现有的可关语义；CloseItemDialog 允许）。

> 复用性提示：`ShowModal` 只认 `object` + 一个"给 VM 装完成回调"的约定。B7-2+ 加新弹窗时无需再动本类。

### 1.2 `BlazorAppInteraction`（装饰器，逐个搬）

新增 `Services\BlazorAppInteraction.cs implements IAppInteraction`，构造传入一个 `IAppInteraction fallback`（= 现有 `new AppInteraction()`）：

- `ShowCloseItem(...)`：**走 Blazor**——`new CloseItemDialogViewModel(host, card, mode, r => host_complete)`… 具体见 §2.2；返回 `BlazorDialogHost.Current!.ShowModal(vm)`。
- **其余 11 个方法 + `Confirm` + `Alert`**：一律 `=> fallback.Xxx(...)`（继续走 WPF）。
- `BlazorShellHost` 起壳、`BlazorDialogHost.Current` 就绪后：`AppInteraction.Current = new BlazorAppInteraction(new AppInteraction());`。
- **这样每个后续弹窗迁移 = 把一个方法从"委托 fallback"改成"走 Blazor"**，增量、可回退、互不影响。

### 1.3 DialogHost.razor（AppShell 内的模态层）

- 在 `Ui\AppShell.razor` 里，页面出口**之后**挂 `<DialogHost />`（始终 mount，覆盖任意页）。
- `Ui\DialogHost.razor`：`[Inject] BlazorDialogHost Host`（经 BlazorShellHost 的 `ServiceCollection` 注册单例，与既有 context 同法）；订阅 `Host.Changed → InvokeAsync(StateHasChanged)`；
  ```razor
  @if (Host.ActiveDialog is not null)
  {
    <div class="scrim" @onclick="() => Host.Cancel()"></div>
    <div class="dlg" @onclick:stopPropagation="true">
      @switch (Host.ActiveDialog)
      {
        case CloseItemDialogViewModel vm: <CloseItemLive Vm="vm" />; break;
        // B7-2+ 在此加 case
      }
    </div>
  }
  ```
- CSS（`app.css`，世界 B 令牌）：`.scrim`（已存在，复用）；`.dlg{position:fixed;left:50%;top:50%;transform:translate(-50%,-50%);z-index:41;background:var(--panel);border-radius:var(--r-card);box-shadow:var(--sh-pop);width:520px;max-width:calc(100vw - 64px);max-height:calc(100vh - 96px);overflow:auto}`。键盘 ESC：DialogHost 根 `@onkeydown` 或在 AppShell 既有键处理里加"有活动弹窗时 ESC→Cancel"。

## 二、首个弹窗：闭环 `CloseItemLive.razor`（唯一验活对象）

选它的理由：它同时有**文本输入**（`ResultText`）、**两段式二次确认**（`IsConfirming`）、**错误条不关窗**、返回 `bool`——是 confirm 类弹窗的超集，却只 53 行。框架能扛住它，简单的就都能扛。

### 2.1 绑定枚举（事实源 `Views\Dialogs\CloseItemDialog.xaml`，先誊写入报告）

`DialogTitle`、`Subtitle`、「结果如何？」标签、`ResultText`(oninput 双向)、`ResultHint`、`ErrorText`(空则藏)、常态 `RequestCloseCommand`+`CanSubmit`、二次确认态 `IsConfirming`/`ConfirmationText`/`BackCommand`/`ConfirmButtonText`/`ConfirmCommand`/`CanSubmit`。**逐字段镜像，不发明成员。**

### 2.2 VM 复用，只换完成回调的落点

现行 `CloseItemDialog.Show`（`CloseItemDialog.xaml.cs`）里 `new CloseItemDialogViewModel(host, card, mode, r => window.Dismiss(r))`。Blazor 版在 `BlazorAppInteraction.ShowCloseItem` 里改成 `r => BlazorDialogHost.Current!.Complete(r)`（`Complete` = 1.1 第 3 点那个回调体）。**VM 一行不改。** 其"提交→进 IsConfirming→确认→写库→Dismiss(true)/失败留 ErrorText"的全部逻辑原样复用。

### 2.3 样式

世界 B：标题 `--fs-sec`/700、副标题 `--ink3`、输入用 `.input`（多行加 `min-height`）、错误条 `.err`、按钮用 `.btn primary`/`.btn second`、二次确认区红底 `--crit-bg`。视觉对 R7 弹窗块；**红只出现在不可逆确认区**（沿用红色纪律）。

## 三、验活判据（本单的重头，必须真跑）

框架的唯一风险是 **`PushFrame` 在 WebView 渲染中重入是否死锁/漏渲染**。所以：

1. 真机起应用**（必须满足 §0 全部六条：隔离 mutex + `--db`/`SITE_WINDOWS_DB` 双设指向 `work\b7-probe\probe.db` + 路径硬断言 + 开始前记生产库 SHA）**，从"待办→某行→卷宗抽屉→完成闭环"或问题库闭环入口打开闭环弹窗；
2. 观察：遮罩压暗、弹窗居中出现、输入能打字、"提交"进二次确认、"确认"写库后弹窗消失、列表刷新；点遮罩/ESC 能取消；写失败时错误条显示且**弹窗不关**；
3. **报告写下实际观察**（不许"应该能"）：`ShowModal` 是否正常返回 bool、有没有卡死、点两次会不会重入异常；
4. 截图 2 张存 `work\b7-shots\`：`闭环弹窗-常态`、`闭环弹窗-二次确认`（方法与红线同 `设计\52` §7：真机、探针库、不入库、严禁设计稿冒充）。

## 四、不做 / 红线

- **其余 12 个弹窗一律不动**（仍走 fallback WPF）。不删任何 WPF 弹窗、不删 `DialogWindow`（B7-4 全搬完才拆）。
- 不动内容区六页 razor、不动 Core、不碰冻结代码、不动 `app.css` 的 `:root`（只加 `.dlg` 等新类）。
- 弹窗 VM 不改逻辑（只换完成回调落点）。
- 不改 `IAppInteraction` 接口签名（保持同步 `bool`）。

## 五、Gates 与 DoD

| 项 | 要求 |
|---|---|
| 构建 | 树外 ArtifactsPath 全新 Debug + Release，`-warnaserror`，双 0 |
| 测试 | Core 623 / App 全绿；若加冒烟（DialogHost 构造 / BlazorAppInteraction 委托路由）计入并说明；契约扫描"VM 零 Views 引用"仍绿 |
| **探针红线** | **§0 六条全部满足并在报告逐条留证**（隔离 mutex、--db/SITE_WINDOWS_DB 双设指 work 副本、路径硬断言、探针库=备份副本、提交前拆 hook 且 grep 零残留、生产库前后 SHA 对拍） |
| 验活 | §三 四项真跑 + 2 截图；报告写实际观察与 `PushFrame` 重入结论 |
| 提交 | 归档 1（设计\58）+ 实施 1；逐文件 add；不 push、不出包 |
| 生产库 | 全程不打开 `site-windows\data\console.db`；**不停用户的生产实例（PID 42100）** |
| 报告 | `docs\验收记录\B7-实施报告.md`（`Set-Content -Encoding UTF8`）：**§0 六条留证**、CloseItemDialog 绑定枚举表、框架三件（Host/Interaction/DialogHost）落地说明、验活观察、下一批（§6）确认；最后一句「已暂停，等待设计方验收」 |

## 六、后续分批（本单不做，仅公示路线，验收通过后逐张出单）

- **B7-2**（简单确认类，4 个）：`CompleteItemDialog`、`PostponeDialog`、`ProgressImportConfirmDialog`、`ProgressImportResultDialog`。
- **B7-3**（输入类，3 个）：`NewItemDialog`(215 行，最常用)、`PromoteDialog`、`NextStepsEditor`（后者是新建/升格内嵌编辑器，随宿主一起）。
- **B7-4**（复杂 + 收尾，剩余）：`ProgressNodeEditDialog`、`RecurrenceDialog`、`WebDavConfigDialog`、`AuditLogDialog`、`CompletionPanelView`；全搬完后**拆 WPF 弹窗与 `DialogWindow`、`Views\Dialogs\` 清空、AppInteraction 的 WPF 委托移除**，出 v3.2。

每批同法：`*Live.razor` 绑定平价 + 在 `BlazorAppInteraction` 把对应方法从 fallback 改走 Blazor + DialogHost 加一个 `case`。框架不再动。
