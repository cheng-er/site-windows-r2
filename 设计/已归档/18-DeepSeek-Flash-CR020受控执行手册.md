# 18 · DeepSeek Flash CR-020 受控执行手册

> 设计评审补充 ｜ 2026-08-10 ｜ 面向 DeepSeek Flash 最新版
> 上位：`设计\16-路线R2实施总控.md`、`设计\17-CR020-NET10升级任务单.md`
> 本文只收紧执行边界、证据和停点，不改变 CR-020 的业务范围。若本文与 16/17 冲突，以 17 的技术规格和 16 的全程铁律为准；任何冲突都应停下报告，不自行解释。

## 一、评审结论

路线 R2 的施工组织 **通过评审，可以执行**。四个核心决定均保留：三泳道并行、双仓隔离、装机站合批、数据正确性改动不省验证。

执行前补五道护栏：

1. **SDK 前置**：2026-08-10 已由用户授权安装机器级 .NET SDK `10.0.302`，`C:\Program Files\dotnet` 现同时保留 `8.0.423` 与 `10.0.302`，并已用新 SDK 验证原 net8 基线 157 项全绿。Gate 0 仍必须复查；若环境变化导致 `10.0.x` 缺失，实施 agent 无权自行下载安装，应停在预检。
2. **副本仓防误删**：`D:\CCSwitch\claude\site-windows-r2` 已存在时，不删除、不清空、不 reset、不复用，报告其 HEAD/status 后停下，由设计方决定。
3. **基线漂移归设计方**：主仓可能承接紧急快修。每次开工以主仓当时的干净 HEAD 为 `BASE_COMMIT`，且必须包含 `000459b`；副本 clone 后 HEAD 必须与它完全相同。开工后实施 agent 不 pull、不 merge、不 rebase。后续漂移由设计方在 CR 间处理。
4. **人工证据不可伪造**：没有 Windows 桌面交互和截图能力时，只能完成自动门禁并以 `NEEDS_MANUAL_UI` 停下；不得用“理论上可用”“已启动进程”冒充六页、托盘、退出和 Toast 走查。
5. **依赖版本由设计方定值**：本轮 `Microsoft.Data.Sqlite` 固定为 `10.0.10`。这是 2026-08-10 从 NuGet 官方 V3 索引核验到的最新 10.x 稳定版；实施 agent 不重新猜版本、不用预览版。`CommunityToolkit.WinUI.Notifications` 仍固定 `7.1.2`，即使看到其已弃用提示也不得顺手替换。

已核验基线：

| 项目 | 基线 |
|---|---|
| 主仓设计基线祖先 | `000459b` |
| .NET SDK | `10.0.302`（机器级，与 `8.0.423` 并存） |
| 当前测试 | 157 通过 = Core 135 + App 22，0 失败 |
| SQLite 目标包 | `Microsoft.Data.Sqlite 10.0.10` |
| 冒烟源库 | `D:\CCSwitch\claude\site-windows\work\CR010R\walkthrough-final.db` |
| 冒烟源库大小 | 475136 bytes |
| 冒烟源库 SHA256 | `8868F89DB36EDB2051852D3319E653BC050846834137757D2B64F14A13748C82` |
| 唯一提交标题 | `[R0-CR020] .NET 10 升级` |

NuGet 核验源：`https://api.nuget.org/v3-flatcontainer/microsoft.data.sqlite/index.json`。

## 二、权限面：先看这里，再动手

### 2.1 锁定面（只读/禁止）

- 主仓 `D:\CCSwitch\claude\site-windows\**`：全部只读，包括任务单；不得在主仓生成日志、构建产物或修改 `.git`。
- 副本仓内的 `设计\**`、`README.md`、`发布\**`、所有 `*.cs`、XAML、schema、SQL、同步协议、手机 03 通道：不得修改。
- 生产 `site-console\data\console.db`、封存底档及其备份：不得读取、复制、启动或写入。
- `CommunityToolkit.WinUI.Notifications 7.1.2` 和业务接口：不得替换、升级或改签名。
- 禁止 `git add -A`、`git add .`、push、pull、merge、rebase、reset、clean、强制 checkout；禁止创建正式发布包。
- 禁止自行安装 SDK、IDE、通知库、数据库工具或其它系统软件。

### 2.2 可编辑面（白名单）

代码只允许编辑以下四个文件：

- `src\SiteWindows.Core\SiteWindows.Core.csproj`
- `src\SiteWindows.App\SiteWindows.App.csproj`
- `tests\SiteWindows.Core.Tests\SiteWindows.Core.Tests.csproj`
- `tests\SiteWindows.App.Tests\SiteWindows.App.Tests.csproj`

允许新增/更新的证据文件：

- `docs\测试输出\CR020-dotnet-test.txt`
- `docs\验收记录\CR020-走查.md`
- `docs\验收截图\CR020-*.png`
- `work\CR020\**`（本地验证产物，不入提交）

当前仓库没有 `global.json`，因此不创建。MSTest 先保持不动；若它明确导致 net10 编译/运行不兼容，保存原始错误并停下，请设计方给出目标版本，不自行试版本。

## 三、执行状态机

一次只推进一个阶段。任一命令非零、证据不符或触发停点时，立即停在当前阶段；保留现场，不提交“半成品成功”。

### Gate 0：只读预检

先从主仓完整阅读 16、17、18，再执行：

```powershell
$Main = 'D:\CCSwitch\claude\site-windows'
$Dev = 'D:\CCSwitch\claude\site-windows-r2'

git -C $Main status --porcelain=v1
$BaseCommit = git -C $Main rev-parse HEAD
git -C $Main merge-base --is-ancestor 000459b $BaseCommit
$AncestorExit = $LASTEXITCODE
Test-Path -LiteralPath $Dev
dotnet --list-sdks
Get-FileHash -Algorithm SHA256 -LiteralPath "$Main\work\CR010R\walkthrough-final.db"
```

只有以下条件全部成立才允许 clone：

- 主仓 status 输出为空；
- `merge-base --is-ancestor` 返回 0；
- 副本仓路径不存在；
- SDK 清单至少含一个 `10.0.x`；
- 冒烟源库存在，SHA256 与 §一一致。

任何一项不满足，按 §五模板回报并停止。尤其不得为通过预检而安装 SDK、删除副本仓或修改主仓。

### Gate 1：建立隔离副本

```powershell
git clone $Main $Dev
$CloneCommit = git -C $Dev rev-parse HEAD
git -C $Dev status --porcelain=v1
```

必须满足 `$CloneCommit -eq $BaseCommit` 且副本 status 为空。此后所有命令的工作目录均为 `$Dev`，但 16/17/18 始终从 `$Main\设计\` 读取。

为了让本地验证产物不污染 Git 状态，只在副本仓的本地排除文件中加入 `/work/`；不得修改项目 `.gitignore`：

```powershell
$LocalExclude = Join-Path $Dev '.git\info\exclude'
if (-not (Select-String -LiteralPath $LocalExclude -SimpleMatch '/work/' -Quiet)) {
    Add-Content -LiteralPath $LocalExclude -Value '/work/'
}
New-Item -ItemType Directory -Force -Path "$Dev\work\CR020" | Out-Null
```

在 `work\CR020\THREAD.md` 追加记录每个 Gate 的开始时间、命令、退出码、证据路径和当前结论。它只用于中断恢复，不入 Git。

### Gate 2：最小编辑

只做以下机械修改：

1. 四个 TFM 按 17 §3.1 升为 `net10.0` / `net10.0-windows10.0.18362.0`；
2. 两处 `Microsoft.Data.Sqlite 8.0.10` 改为 `10.0.10`；
3. 其它属性和所有其它包保持原值。

编辑后立即检查：

```powershell
git diff -- src/SiteWindows.Core/SiteWindows.Core.csproj `
  src/SiteWindows.App/SiteWindows.App.csproj `
  tests/SiteWindows.Core.Tests/SiteWindows.Core.Tests.csproj `
  tests/SiteWindows.App.Tests/SiteWindows.App.Tests.csproj
git status --short
```

若任何 `*.cs`、XAML、设计、README 或白名单外文件出现真实差异，停止；不要顺手还原用户文件，也不要继续构建。

### Gate 3：自动门禁

在副本仓依次执行 restore、Debug build、Release build、全量测试。每条命令都要保留完整输出并在执行后立即检查 `$LASTEXITCODE`，非零即停；不得用 `NoWarn`、吞异常或修改测试换绿。

最低验收：

- Debug：0 warning / 0 error；
- Release：0 warning / 0 error；
- 全量测试：恰好 157 通过、0 失败、0 跳过；
- `XamlRenderSmokeTests` 没有被过滤或跳过；
- 原始测试输出写入 `docs\测试输出\CR020-dotnet-test.txt`。

推荐命令：

```powershell
dotnet restore SiteWindows.sln --nologo
dotnet build SiteWindows.sln -c Debug --no-restore --nologo
dotnet build SiteWindows.sln -c Release --no-restore --nologo
dotnet test SiteWindows.sln -c Debug --no-build --nologo --logger "console;verbosity=detailed" 2>&1 |
    Tee-Object -FilePath 'docs\测试输出\CR020-dotnet-test.txt'
$TestExit = $LASTEXITCODE
if ($TestExit -ne 0) { throw "dotnet test failed: $TestExit" }
```

若 Notifications、MSTest 或新的 WPF 告警成为阻塞，保留完整输出后停点，不扩大改动面。

### Gate 4：发布验证产物

按 17 §四原命令发布，不改发布属性。将产物复制到 `work\CR020\publish\`，记录 `SiteWindows.App.exe` 的绝对路径、字节数与 SHA256。这里的产物只供验证，不能复制到 `发布\`，不能更新 README，不能称为 v2.3 正式包。

发布若出现 warning/error、缺少 exe、不是 self-contained 单文件可启动形态，停点并保留输出。

### Gate 5：副本库真机冒烟

1. 从主仓 **复制** 冒烟源库到副本 `work\CR020\smoke.db`，不得移动源文件；复制前后 SHA256 应一致。
2. 使用发布产物和绝对路径参数启动：`--db <smoke.db> --sync-config <明确不存在的路径>`。
3. 实际核对并截图：启动、事项与进度计数（进度节点应为 3）、六页打开、托盘缩回与双击唤回、正常退出后进程消失。
4. 再启动一次，确认无新增迁移动作且计数不变。
5. 尝试 Toast；不弹或取不到 task id 时按 17 停点，不换通知库、不深挖。

只有真实操作和真实截图才算通过。执行环境没有桌面交互/截图能力时，回报 `NEEDS_MANUAL_UI` 并停在此 Gate；自动门禁通过不等于 CR-020 完成。

截图统一放 `docs\验收截图\CR020-*.png`。不得把数据库内容、凭证或本机隐私路径截入图中。

### Gate 6：证据、审差与提交

补全 `docs\验收记录\CR020-走查.md`，至少包含：

- `BASE_COMMIT`、clone HEAD、SDK 版本；
- 四个 TFM 与包版本前后对照；
- Debug/Release warning/error 数；
- 157 项测试分项计数与原始输出路径；
- 发布 exe 字节数、SHA256；
- 冒烟库复制前后 SHA256、两次启动计数、六页/托盘/退出/Toast 结果；
- 全部截图路径；
- 新告警及处理，或明确“无”。

提交前：

```powershell
git diff --check
git status --short
git diff
git diff --name-only
```

人工逐项确认真实差异只在 §2.2 白名单。然后只对实际文件逐个 `git add -- <路径>`；截图也逐文件加入。严禁目录级兜底和 `git add -A/.`。检查：

```powershell
git diff --cached --check
git diff --cached --name-only
git diff --cached
```

确认没有 `work\`、数据库、凭证、主仓文件、白名单外文件后，唯一一次提交：

```powershell
git commit -m "[R0-CR020] .NET 10 升级"
```

提交后不得 push，不得开始 CR-021。记录提交 hash 与 `git status --short`，暂停送验。

## 四、禁止越权的判定表

| 现场 | DeepSeek Flash 的唯一动作 |
|---|---|
| 没有 .NET 10 SDK | 报现有 SDK 清单，停；不安装 |
| `site-windows-r2` 已存在 | 报 HEAD/status，停；不删、不复用 |
| 主仓不干净或不含 `000459b` | 报差异/HEAD，停；不改主仓 |
| clone HEAD 与 `BASE_COMMIT` 不同 | 报两者，停 |
| 冒烟源库缺失或 hash 不符 | 报路径/hash，停；不找生产库替代 |
| 需要改 `*.cs`、XAML、schema 或协议才能编译 | 报最小错误，停 |
| Notifications 7.1.2 编译/运行不兼容 | 报原始错误或截图，停；不换库 |
| MSTest 不兼容 | 报原始错误，停；等设计方指定版本 |
| warning 无法在白名单内安全消除 | 报 warning，停；不 `NoWarn` |
| 测试失败或少于 157 项 | 保存原始输出，报失败项，停；不改测试 |
| 无桌面操作/截图能力 | 报 `NEEDS_MANUAL_UI`，停；不声称走查通过 |
| Toast 不弹/取不到 task id | 截图或日志留证，停；不深挖 |
| 网络还原失败 | 原命令重试至多一次；仍失败则报错停 |
| 任一命令超时 | 记录命令、持续时间、进程状态，停；不无限重跑 |

停点不是失败。停点状态下不创建成功提交；除非设计方给出明确续令，否则保持现场等待。

## 五、停点与完成回报模板

### 5.1 停点

```text
CR-020 停在 Gate <n>：<停点名称>
主仓 HEAD：<hash>
副本仓：<不存在 / HEAD + status>
已完成证据：<路径或命令摘要>
原始错误：<首个决定性错误，不改写>
未执行：<后续 Gate>
越权动作：无（未安装/未删除/未改主仓/未提交/未 push）
等待设计方决定：<唯一需要的决定>
```

### 5.2 完成送验

```text
CR-020 已完成并暂停送验。
提交：<hash> [R0-CR020] .NET 10 升级
基线：主仓 BASE_COMMIT=<hash>，副本 clone HEAD=<hash>
SDK / SQLite：<10.0.x> / 10.0.10
构建：Debug 0 warning 0 error；Release 0 warning 0 error
测试：157/157 通过（Core 135，App 22，0 失败，0 跳过）
发布验证产物：<bytes>，SHA256=<hash>（仅 work，不是正式包）
冒烟：两次启动计数一致；六页、托盘、正常退出、Toast=<结果>
证据：<测试输出>；<走查>；<截图列表>
Git：status=<空>；未 push；未开始 CR-021
已暂停，等待设计方验收。
```

## 六、给 DeepSeek Flash 的启动指令

把以下文字与本文件路径一并交给执行模型：

```text
你是 CR-020 的受控实施 agent，只执行 .NET 10 基础设施升级，不做设计、不扩大范围。

权威文件全部从主仓只读：
1. D:\CCSwitch\claude\site-windows\设计\16-路线R2实施总控.md
2. D:\CCSwitch\claude\site-windows\设计\17-CR020-NET10升级任务单.md
3. D:\CCSwitch\claude\site-windows\设计\18-DeepSeek-Flash-CR020受控执行手册.md

先完整读取三份文件，严格按 18 的 Gate 0→6 状态机执行。主仓一个字不写；只有 Gate 0 全绿才 clone 到 D:\CCSwitch\claude\site-windows-r2，此后只写副本仓。可写面仅限 18 §2.2；不得安装 SDK、删除或复用既有副本仓、改业务代码、换 Notifications、动生产库、git add -A/.、push 或开始 CR-021。

命中任何停点，立即用 18 §5.1 原样回报，不猜、不绕、不创建成功提交。全部 Gate 和真实 UI 证据通过后，逐文件 add，一次提交 [R0-CR020] .NET 10 升级，再用 18 §5.2 回报并暂停等待验收。
```
