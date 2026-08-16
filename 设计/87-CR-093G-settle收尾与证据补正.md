# 87 · CR-093G — settle 收尾与证据补正

> Designer: Codex（接任）｜2026-08-16｜承接：CR-093F（设计 86）C3 停点
> **agent B 专用**：worktree `D:\CCSwitch\claude\site-windows-r2-wt-b76`，分支 `cr093-pages`。本设计提交落地后以该提交为基线；当前未提交的 CR093 连续现场全部保留，不得 reset、stash、checkout、清理或另起树。
>
> **并行边界**：agent A 同时只在主树实施 CR-095A，所有权为 `RemoteHost` / `RecordPhotoServing` / 新照片端点与对应测试。agent B 不得读写主树，也不得触碰这些文件。

## 〇·验收裁定：停手合规，但 CR-093F 实现未通过

设计方只读复核结论：

1. agent B 在 C3 首败后停止、未叠等待/补丁、未提交实现，处理正确；
2. CR-093F 的 TDD、C1 与立即失焦 200/200 可以保留，但不能证明权威读回一定真正写回 DOM；
3. C3 报告中的“B VM echo 为空”证据不足：`p86-matrix.js` 只读取 B DOM，没有读取页面过滤或独立权威值；
4. `p86-matrix.js` 用固定 250/600ms，未记录 selection、过滤、samples、pageerror，也未作条件等待，故 Progress d0 7/10 只能算**探针停点**，不能直接归因为 VM 清空；
5. 更早的 `p86-blur-20260816132136-0e63e9-progress.jsonl` 已留下有效同型失败：外部清空第 3 轮 A DOM=12、B DOM=""，但 A/B 过滤均为 `显示 0 / 157`。过滤状态证明权威 `Keyword` 仍是 12，失败是 B DOM 卡在旧空值；该失败随后被无解释重跑覆盖，CR093F 报告必须补记。

产品根因已经静态闭合：

```javascript
.then(() => {
  // 此时 settleInFlight 仍为 true
  tryApply();       // 必被 tryApply 门禁挡回
})
.finally(() => {
  settleInFlight = false;
  // 没有再次 apply，也没有为新 generation 重新 settle
});
```

因此本单只修一个源头：**settle 完成后的门闩释放、成功应用与新 generation 活性**。不修改 C# 协议、不增加第四套状态机。

CR-094 继续冻结；CR-095A 由 agent A 独立做照片后端纯代码，不依赖本单中间结果。

## 一·先修 CR093F 报告口径

修改 `docs\验收记录\CR093F-实施报告.md`：

1. “合法外部清空/缩短三页各 10/10”改为：
   - Record / Issues 首轮各 10/10；
   - Progress 首次执行在 empty r3 失败：A DOM=12、B DOM=""、两边过滤均 0/157；
   - 随后完整重跑 10/10，但没有产品改动，故只能作补充复测，不能抹掉首败；
   - 设计方已将首败归因到 settle 门闩释放后没有 apply。
2. C3 的“B VM echo”全部改为“B DOM”；明确该脚本不能独立证明 VM 值。
3. 写明 C3 脚本使用固定等待、字段不足，因此 Progress 7/10 是有效停手信号，但不是有效产品根因证据。
4. `p86-matrix-summary.txt` 混入 C2 Issues 120 轮，`GRAND 187/190` 作废；C3 实际已执行 7 组共 70 轮，67/70，尚未执行 Progress d8/d40。
5. 保留原 JSONL、summary、截图与失败文件，不删除、不覆盖、不重命名。

## 二·文件所有权（表外出现在 `git status` = 失败）

| 文件 | 动作 |
|---|---|
| `src\SiteWindows.App\wwwroot\js\vm-text-input.js` | 只修 settle 成功/失败收尾顺序和新 generation 活性。 |
| `tests\SiteWindows.App.Tests\VmTextInputContractTests.cs` | 在现有 10 条上新增 1 条收尾顺序契约。 |
| `docs\验收记录\CR093F-实施报告.md` | 按 §一修正。 |
| `docs\验收记录\CR093G-实施报告.md` | **新增**。红绿、门禁、运行证据与提交。 |

以下 CR093F 现场文件只保留并参与最终整体验收，本单不得借机重构：三页 Live、`VmTextInput.razor`、`VmTextCommitOrder.cs`、`VmTextOfferState.cs`、已有两个状态测试、CR093B/C/D/E 报告。

`work\wb\p87-*` 脚本、JSONL、summary、SHA、截图不入 Git。

**不得动**：任何 ViewModel、`AppThread.cs`、宿主/入口、`RemoteHost.cs`、`RecordPhotoServing.cs`、Services、Core、`app.css`、其它 Live/弹窗、主树及 agent A 文件。不得增加 Timer/debounce/sleep、Promise tail、内容启发式、第二 DOM/setter、自动无限重试。

发现需要表外产品文件 → 停手报告。

## 三·TDD 红门：当前 GREEN 不算覆盖

### 3.1 新契约测试先红

新增第 11 条：

`JavaScript_SettleReleasesLatchBeforeApplyingOrRescheduling`

必须约束：

- settle 成功后的 DOM apply 发生在 `settleInFlight = false` 之后；
- 成功但 generation 已变化时存在再次 `maybeSettle()` 的路径；
- catch/失败路径不得自动递归重试；
- finally 不得只清标志后结束。

在改产品 JS 前运行目标测试，确认因当前收尾顺序失败为 RED；不是正则写错或路径错误。

### 3.2 新 D0：直接 import 产品 JS，至少 5 个确定性场景

新建 `work\wb\p87-protocol.js`，沿用 fake element / 可控 Promise，但不得覆盖 p86 文件。先在当前 CR093F 产品代码上形成 RED：

1. **权威值必须实际改 DOM**：本地 DOM=11，权威读回=12；最终必须从 11 变 12。当前代码应失败。
2. **settle 在途收到更高 offer**：本地 DOM=12，settle 在途收到 revision 更高的外部值 4，随后较低读回完成；门闩释放后 DOM 必须为 4。当前代码应失败。
3. **新 generation 活性**：旧 settle 在途时 refocus 输入第 13 字并再次 blur；新提交 ack 已完成后旧 settle 返回，必须自动产生第二个 `ReadCurrentAsync`，第二读回后 DOM=13。当前代码应失败。
4. **失败不自旋**：读回 reject 后 ReadCurrent 调用数保持 1、dirty 保留、旧候选不落 DOM；只有一次真实 focus→blur 才允许发起第二次读回。
5. **同 generation 去重**：多次 blur/finally 时最多一个读回在途。

每个场景都必须让错误实现确实失败，不能再用“本地 DOM 与权威值本来相同”的假绿。保存 RED 原始输出。

## 四·最小修复

只在 `maybeSettle` 内增加本次读回是否成功的局部状态，等价约束：

```javascript
let settleSucceeded = false;
dotNetRef.invokeMethodAsync("ReadCurrentAsync")
  .then((msg) => {
    if (disposed) return;
    // 现有 revision / generation 规则保持
    settleSucceeded = true;
  })
  .catch((err) => {
    console.error("vm-text-input ReadCurrentAsync failed", err);
  })
  .finally(() => {
    if (disposed) return;
    settleInFlight = false;
    if (!settleSucceeded) return; // 失败不自动重试
    if (dirty) maybeSettle();     // 期间产生了新 generation；门禁自行判断 focus/pending
    else tryApply();              // 门闩已释放，权威候选现在可以落 DOM
  });
```

硬约束：

1. `tryApply()` 不得再位于 `settleInFlight=false` 之前；
2. generation 相同才清 dirty 的现有规则保留；
3. generation 不同且已经失焦/pending=0 时，旧 settle 成功后必须能启动下一次 settle；仍聚焦或仍 pending 时由现有事件入口稍后触发；
4. 读回失败不清 dirty、不应用候选、不在 finally 立即重试；
5. dispose 后不写 DOM、不重启 settle；
6. 不改 revision 比较、提交 sequence、C# ReadValue 或页面接口。

## 五·D1/C1：纯代码阶段，可立即并行完成

修后：

1. p87-protocol 五场景全部 GREEN；
2. `VmTextInputContractTests` **11/11**；
3. `VmTextCommitOrderTests` 5/5、`VmTextOfferStateTests` 6/6；
4. Release `-warnaserror` 0 warning / 0 error；
5. Core 624/624；App 预期 **156/156**（134 存量 + 11 契约 + 5 sequence + 6 offer）；
6. static-web-assets 仍含 `js/vm-text-input.js`；
7. `_needsOffer`、Timer、debounce、sleep、Promise tail、MutationObserver、第二 DOM/setter 均为 0；
8. `git diff --check` 空；`git status --short` 只能出现 §二文件及承接的 CR093 连续现场。

完成 C1 后必须暂停在 **R0 运行闸**，先报告纯代码结果；不得自行启动 exe。

## 六·R0 运行闸：生产缺失必须先有人确认

设计方在本单出具前只读复核：生产 v3.2 当前不在运行，5091 无 listener。CR093F 的 Baseline 从空 PID 开始，只能证明 agent B 没在该基线之后关闭生产，不能解释生产此前为何消失。

因此在收到用户/设计方明确的以下任一口径前，agent B **不得**运行 guard Env/Baseline、不得发布/启动探针、不得开端口：

- “生产是有意关闭的，本轮允许以空 PID 作为基线”；或
- “生产已恢复”，并给出 agent B 启动前重新实测的生产 PID。

未收到口径时：C1 完成后停手报告，不提交实现。等待不算失败。

## 七·R1：获准后重跑运行门，不复用宽松 p86 脚本

R0 放行后，guard Env / Baseline 均 exit 0 才能启动 wb/5091。

### 7.1 权威 settle 专项

把 D0 两个关键交错移到真实双 circuit，三页各 20 轮：

1. A 本地输入后立即失焦，在 A settle 窗口内由 B 写外部短值；最终 A/B DOM、页面过滤均为短值；
2. A settle 在途时 refocus 继续输入再失焦；最终 A/B DOM、selection、过滤均为新完整值；
3. 每轮条件等待本轮基线和目标状态，记录 samples/console/pageerror；不得固定 sleep 猜完成。

合计 120/120；首败即停。

### 7.2 C2 复跑

公共 JS 已变，设计 86 的立即失焦 Record40 + Issues120 + Progress40 必须重跑 **200/200**。合法外部清空和 12→4 缩短三页各 10 轮；任何首败保留并停，不允许无解释重跑覆盖。

### 7.3 C3 矩阵重写

废弃 p86-matrix 的固定等待实现，新 p87 矩阵必须：

- 每轮先条件等待 A/B DOM 为空且页面专属过滤回到基线；
- 输入后条件等待 A/B DOM=目标、selection 正确、两边过滤正确；
- 20ms 新鲜轮询，最长 3 秒；保存 samples、首次回退、console、pageerror；
- 三页 × delay 0/8/40 × 10 = **90/90**；首败立即结束该单，不继续凑轮次；
- summary 只能汇总九个矩阵 JSONL，不得混入 C2 文件；SHA 独立写 `.sha256`。

## 八·完整 C3，不再遗漏

矩阵通过后继续完成 CR093F 未执行项：

1. 非空初值：DOM + B DOM + 页面专属过滤三页 3/3；
2. Record/Issues 双电路聚焦保护、失焦回灌，并覆盖空串/缩短；
3. Progress 清除：两 DOM 与过滤同时 157→0→157；
4. 快速 refocus：三页各 10 轮，旧 settle 不覆盖新输入，30/30；
5. 桌面三页 TARGET、桌面→VM/清空；
6. 浏览器→桌面按 12→4→空逐字符剪贴板回读；
7. 全程 console 无 interop/Promise/断线错误。

## 九·停点

1. 修复需要改 C#、ViewModel、AppThread、宿主或表外产品文件 → 停；
2. D0 场景不能先红后绿，或只能靠等待/重试通过 → 停；
3. ReadCurrent reject 后自动自旋，或新 generation 丢失活性 → 停；
4. R0 未放行却启动 exe/端口 → 立即停并报告；
5. R1/C2/C3 任一 DOM/过滤/selection 不一致或证据字段缺失 → 停，不重跑覆盖、不叠补丁；
6. guard exit 1、生产状态与获准口径不符、生产库/注册表污染 → 立即收尾。

## 十·报告与提交

新增 `docs\验收记录\CR093G-实施报告.md`，包括：

- CR093F 口径修正、被遗漏的 Progress empty r3、C3 脚本缺陷；
- settle 根因与最小 diff；
- 新契约 RED→GREEN、p87 五场景 RED→GREEN；
- Build/Core/App/C1；
- R0 的用户/设计方放行原文与实测生产状态；
- 真实 settle 120/120、立即失焦 200/200、合法清空/缩短；
- 新矩阵 90/90、完整 C3、guard 三段；
- `git diff --check`、`git status`、最终提交号。

全部通过后新起 **1 个实现提交**，包含 CR093B–G 连续现场；不得提交 `work\wb`。不得 amend/revert `7121e89`、`cebf54d` 等历史设计提交；不 push、不出包、不 merge。

任一停点或停在 R0 时不提交实现。末句「已暂停，等待设计方验收」。
