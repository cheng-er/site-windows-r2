# 67 · CR-090B — spike 收尾验证（V5/V6/V8 补全/V9 + 截图 + 总报告）

> Designer: Fable ｜ 2026-08-15 ｜ 前置：`设计\66`（spike 单）+ `docs\验收记录\CR090-设计方预验记录.md`（**必读**——V1~V4、V8 半程已由设计方亲验并留证，**不要重做**，总报告引用即可）
> 你的上次停点（无法安全驱动用户现有 Edge）本单已解：**用独立浏览器档案开自己的窗口**（§二），你控制的是自己创建的窗口，内容确定，computer-use 安全。

## 〇·安全红线（继承 `设计\66` §0 全部十一条，逐条留证）

探针库副本+路径硬断言+双设、**假同步配置（无 webdav 段，绝不连真云盘）**、只绑 localhost+局域网禁公网、生产 PID 42100 不停不碰、生产库前后 SHA 对拍+今日无 task-* 闭环只读证据（**只查生产副本，探针库今天当然有闭环——那是测试写入，别搞混**）、设置页只看不拨、不动 SingleInstanceService、**收证后关停 spike 服务与测试浏览器**、产品代码零改动（git diff 为空，除报告）。

## 一、启动（spike 宿主已由设计方修好并编译，**不要改 Program.cs**，直接用）

```powershell
$db="D:\CCSwitch\claude\site-windows-r2\work\CR090-spike\probe.db"
$cfg="D:\CCSwitch\claude\site-windows-r2\work\CR090-spike\config.json"
$prod="D:\CCSwitch\claude\site-windows\data\console.db"
if ($db -notmatch '\\work\\' -or $db -ieq $prod) { throw "探针库路径未过硬断言" }
if ((Get-Content $cfg -Raw) -match 'webdav') { throw "假配置含 webdav 段" }
$env:SITE_WINDOWS_DB=$db
Set-Location D:\CCSwitch\claude\site-windows-r2
& "work\CR090-spike\bin\Debug\net10.0-windows10.0.18362.0\win-x64\Spike.Host.exe" --db $db --sync-config $cfg --port 5090
```

等控制台出 `CR090_SPIKE_READY`。可用端点：`/__cr090/status`（状态）、`/__cr090/nav/{key}`（切页：workbench/todo/stream/issues/progress/settings）、`/__cr090/ring`（投递式触发首行完成圈——方案甲′已验，你一般用不到）。

## 二、测试浏览器（解你上次的停点）

**不碰用户现有 Edge。** 用独立档案开专属窗口：

```powershell
Start-Process msedge -ArgumentList '--user-data-dir=D:\CCSwitch\claude\site-windows-r2\work\CR090-spike\edge-profile','--no-first-run','--new-window','http://localhost:5090'
```

这个窗口是你创建的、档案独立、唯一标签页就是 spike——computer-use 对它截图/点击无歧义。第二会话再开一个同档案新窗口即可。**收尾时关闭这些窗口并可删 edge-profile 目录。**

## 三、验证项（只做这些；V1~V4 已验，勿重做）

| # | 步骤 | 判据 |
|---|---|---|
| **V5 抽屉** | `/__cr090/nav/todo` 切待办 → 点任一行正文（不是圈/下拉）→ 卷宗抽屉应滑出（遮罩+右侧面板）→ ESC 或点遮罩关闭 | 抽屉开/关正常、电路不冻结。**注意：行点击=电路线程执行 OpenCommand，若抽屉打不开或界面僵住，如实记录现象与 `/__cr090/status` 输出——这本身就是有价值的发现（说明 OpenCommand 路径也需投递化），不算你失败** |
| **V6 照片** | `/__cr090/nav/stream` 切记录页 → 找带照片的记录卡 | 照片以 base64 内联显示（或"照片缺失"占位正常显示）。截图 |
| **V8 补全** | 两个窗口同开待办页 → 窗口 A 行内改一个优先级（下拉）→ 窗口 B 按 F5 刷新 | B 刷新后看到 A 的修改；两窗口全程无崩溃。（实时互推**不要求**——两条电路各自订阅，A 改后 B 不刷新也能自动更新的话如实记录为加分项） |
| **V7 预留** | 不做。**2026-08-15 用户裁定：手机端定死=闪记 App，浏览器界面不面向手机**。第二实体设备验证改为 v4.0 首装（常驻笔记本）时用**另一台电脑**目验；本 spike 的 V8 双窗口已覆盖多会话本质 | 报告里写明此裁定 |
| **V9 收尾** | ①关 spike 进程与测试浏览器 ②生产 `console.db` 只读复制后查：SHA/mtime 记录、今日 `closed_at LIKE '2026-08-15%'` 且 `id LIKE 'task-%'` 的行=0（探针写入不在生产）③PID 42100 仍在 ④git status 干净 | §0 证据表齐 |

**截图 ≥4 张**存 `work\CR090-spike\shots\`：待办页全貌、抽屉打开态、记录页（含照片/占位）、双窗口并排。真机窗口截图，禁设计稿。

## 四、总报告 `docs\验收记录\CR090-spike报告.md`（`Set-Content -Encoding UTF8`）

结构：
1. 引用 `CR090-设计方预验记录.md` 的 V1~V4/V8 半程结论与 F1~F5 发现（**不复述细节，只引用+确认无翻案**）；
2. 本单 V5/V6/V8/V9 逐项**实际观察**（禁"应该能"）；
3. §0 证据表；
4. **GO/NO-GO 建议**——基于全部证据（设计方预判：GO，方案甲′ 为 v4.0 的钉死架构；你若有相反发现如实写）；
5. 若 GO：v4.0 分期的修正工作量估算，必含 F1（web 导航栏）与 F3（交互投递化——各组件 Exec 入口+@bind setter 封送）两项；
6. 末句「已暂停，等待设计方验收」。

## 五、提交

归档 1（本单 `设计\67`——若设计方已提交则跳过）+ 报告 1（仅报告文件）。spike 代码与截图留 `work\` 不入库。不 push、不出包、不 amend。
