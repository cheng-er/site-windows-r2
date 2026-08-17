# 门禁脚本（入库副本）

这三个脚本此前只存在于 `work\gates\`，而 `work\` 是 gitignore 的——清一次就永久丢失，
而它们是每次验收的执行依据。CR-A5R2 已经为移交包脚本吃过这个亏（`设计\96` §〇.1），
2026-08-17 一并把门禁脚本入库，同样的错不犯第二次。

**这里是权威副本。** 改脚本改这里，再拷到 `work\gates\` 使用；`work\gates\` 下的视为工作副本，随时可重建。

| 脚本 | 管什么 | 什么时候跑 |
|---|---|---|
| `verify.ps1` | 一键验收表：工作树干净 / 本轮无 amend / 改动面对白名单 / 树外 Release `-warnaserror` / Core+App 测试数 | 每张单验收前。**先提交再跑**——脏树会给出假结果，脚本会直接拒绝构建 |
| `probe-guard.ps1` | 探针隔离与生产零污染：`-Mode Env` 启动前校验、`-Mode Baseline` 记基线、`-Mode Check` 对拍 | 任何要启动 exe 的探针 |
| `desktop-smoke.ps1` | **桌面点击路径**烟测：界面渲染 → 点页内按钮开弹窗 → 渲染器存活 → 弹窗可关 | 任何动到 `AppThread` / `BlazorDialogHost` / 弹窗 / razor 事件的改动 |

## 为什么有 desktop-smoke

v3.3 出过一次致命卡死：页面内按钮开弹窗会锁死整个程序。它逃过了全部门禁，
因为**探针历来在浏览器里点**——浏览器电路是跨线程、天然 `BeginInvoke`；桌面点 WebView
内按钮是同线程，走的是另一条分支。两条分支行为不同，浏览器全绿不代表桌面能用。
`desktop-smoke.ps1` 专门驱动桌面 WebView，补的就是这个盲区。

## 两个踩过的坑（都会让判据莫名其妙全空）

1. **探针缺 `<库父目录>\app\config.json`** → 工作台永远停在「正在载入…」，界面全空。
2. **那个 config 不能带 BOM**。PS 5.1 的 `Out-File -Encoding utf8` 会写 BOM，应用解析 JSON 直接失败，
   症状与"没有这个文件"一模一样。用 `[IO.File]::WriteAllText(..., [UTF8Encoding]::new($false))`。

## 红线

- 探针配置**不许有 `webdav` 段**——生产正在与 123 云盘同步，探针绝不能连上去。
- 探针库必须是副本，绝不打开生产 `console.db`。
- 生产进程不停、不碰。
