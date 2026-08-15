# M5-2 · WebDAV 配置保存崩溃修复与 v1.9 出包

日期：2026-08-10 ｜ 执行：设计方直接修复（用户要求）
性质：P0 生产现场阻断。未读取、复制或写入生产库 `console.db`；未写入生产 `app\config.json`（只读探测过键名，未打印或记录任何值）。

## 一、现象与根因

设置页 →「WebDAV 配置」→ 保存，弹窗内红字报 `The node already has a parent.`，配置写不进去。

根因在 `Services/SyncConfigService.cs` 的 `Save`：

```csharp
var webdav = oldWebdav is null ? new JsonObject() : new JsonObject(oldWebdav);
```

`JsonObject(IEnumerable<KeyValuePair<string, JsonNode?>>)` 会把传入的**子节点实例**挂到新对象上。而 `oldWebdav` 取自 `root["webdav"]`、仍挂在 `root` 下，其子节点都已有父节点，System.Text.Json 抛 `InvalidOperationException("The node already has a parent.")`。

**触发条件：`config.json` 已存在 `webdav` 节。** 生产配置的 `webdav` 有 6 个子键（`enabled` / `url` / `username` / `password` / `downlink_path` / `mobile_path`），因此**必现**，与用户填什么无关。

异常发生在 `WriteAtomically` 之前，**未产生半写状态**，配置文件完好。

## 二、为什么现有测试没覆盖

`SyncConfigService` 此前**没有任何测试**。而 M5-1 预演为了隔离，显式传入了"不存在的同步配置路径" —— `ReadRoot()` 返回空对象 → `oldWebdav` 为 null → 走 `new JsonObject()` 分支 → 缺陷路径永远不执行。

这与 M5-2 前一次事故（截图宿主放开假 VM 的 setter 掩盖只读绑定崩溃）是**同一个病**：为了隔离，把真实输入换成更干净的替身，于是真实路径从未被验证。已按此补规则，见第五节。

## 三、修复

```csharp
var webdav = oldWebdav is null ? new JsonObject() : oldWebdav.DeepClone().AsObject();
```

深拷贝出无父节点的副本再挂载，保住原注释的意图：**只覆盖 `enabled`/`url`/`username`/`password` 四个键，`downlink_path`/`mobile_path` 等其余键原样保留。**

全库扫描其余可能的重新挂载点（`new JsonObject(...)` / `new JsonArray(...)` / `AsObject()` / `AsArray()`）：仅 `RecurrenceViewModel.cs:435` 的 `new JsonArray("周期")` 一处，构造的是字面量、无既有父节点，**不受影响**。

## 四、回归测试

新增 `tests/SiteWindows.App.Tests/SyncConfigServiceTests.cs`，7 个用例，夹具一律为**生产形态**的 `config.json`（含 webdav 节 + 额外键 + 顶层其他节）：

| 用例 | 断言 |
|---|---|
| `Save_WhenWebdavSectionAlreadyExists_DoesNotThrowAndPersists` | 已有 webdav 节时保存不抛、值落盘、三项齐全自动启用 |
| `Save_PreservesUnrelatedKeysInsideAndOutsideWebdav` | `downlink_path`/`mobile_path`/`vault_dir`/`port`/`ai` 一字不动，webdav 子键仍为 6 个 |
| `Save_WithBlankCredentials_KeepsStoredOnes` | 用户名/密码留空＝保留原值 |
| `Save_RepeatedSavesStayStable` | 连续三次保存不漂移、不增删键 |
| `Save_IncompleteCredentials_DisablesSyncButStillWrites` | 缺密码时不自动启用，但 url 仍写入 |
| `Save_RejectsPlainHttpEndpointWhenEnabling` | 非 HTTPS 拒绝，且**校验失败不写文件**（逐字节比对） |
| `Load_ReadsProductionShapedConfigWithoutExposingSecrets` | 快照不携带用户名/密码 |

**缺陷复现验证**：把 `new JsonObject(oldWebdav)` 塞回去后重跑，3 个用例失败，报错为 `System.InvalidOperationException: The node already has a parent.`——与生产现场一字不差；恢复修复后 7/7 通过。这道回归确实拦得住它。

## 五、规则补充

`设计\10` 铁律 8 原文针对界面证据。本次扩展到配置与数据路径：

> 验证配置/数据读写路径时，夹具必须是**真实文件的副本或真实形态**，不得用空文件、缺节文件或不存在的路径。凡为隔离而替换掉真实输入的验证，不构成该路径的证据。

## 六、构建、测试与发布物

```text
dotnet build SiteWindows.sln -c Release   成功，0 警告 0 错误
dotnet test  SiteWindows.sln -c Release   App 22/22，Core 124/124，合计 146/146，失败 0 跳过 0
dotnet publish ... -c Release -r win-x64 --self-contained -p:PublishSingleFile=true   成功
```

- 文件：`发布\工程管理-v1.9-2026-08-10.exe`
- 字节数：`190,139,547`
- SHA256：`541e812554a2acd5b0474d4ff928e8bff3e6cfa4ebc5c4d0abd5e36756d5beec`

`README-工程管理系统.md` 第二节已更新为 v1.9 文件名与校验值。v1.7 / v1.8 保留作历史包。

## 七、边界

- 未接触生产 `console.db`，未做迁移或业务写入。
- 未修改生产 `app\config.json`；探测其结构时只输出键名与"是否非空"，未输出任何值。
- 未 push、未进入 M5-3。
- **未包含 S1（手机中间态回滚 PC 状态）的修复**，该项按用户裁决（中间态要传、电脑改得更晚以电脑为准）单独排期。
