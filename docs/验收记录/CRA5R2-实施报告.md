# CR-A5R2 实施报告（移交包入库与版本无关化）

> 实施：agent B ｜ 分支 `master` @ `6bdbf32` ｜ 设计：`设计\96`（报告按 `设计\92` 一页四节）
> 并行：CR-094（设计\95）agent 同期在主树作业——本单未触碰其任何文件。

## 一·判据表

| # | 判据 | 结果 | 说明 |
|---|---|---|---|
| verify 改动面 | `-Baseline f495020 -Allow work\gates\allow-a5r2.txt` | PASS | 共 11 文件（本单 10 + 设计\55），越界 0 |
| verify 工作树 | 干净 | **FAIL（非本单）** | 树上有 CR-094 agent 的 16 个未提交条目（src\Ui\* 等）；本单无权处理，未触碰。门禁可信项随之 FAIL（拒构建） |
| verify 本轮无 amend | 范围内 amend 0 | PASS | — |
| 手动门禁（verify 拒构建的等价替代） | Release `-warnaserror` 树外 | **0 warning / 0 error** | `C:\Users\程环宇\AppData\Local\Temp\opencode\a5r2-gate` |
| 手动门禁 Core | 624 总数 | **623/624** | 1 个失败为**基线预存在**：`B2SyncTests.IngestAsync_SectionFiveClosesAnExistingOpenTaskInsteadOfDuplicating`——已在基线 `f495020` 独立 worktree 复跑，同样失败（夹具日期 2026-08-16 已过站点日期 08-17，日期轮转所致，与本单零关联） |
| 手动门禁 App | 209 | **209/209** | 与基线一致 |
| V1 | 假包 test 安装 | PASS | 自动发现 `工程管理-v9.9-test.exe`；输出含「将要执行的命令行」；未写注册表、未启动进程；exit 0 |
| V2 | 两个 exe | PASS | Fail 并列出两个（`工程管理-v8.0-old.exe, 工程管理-v9.9-test.exe`），exit 1，绝不"挑最新的" |
| V3 | 无 exe | PASS | Fail "app\ 下没有找到 工程管理-v*.exe"，exit 1 |
| V4 | 无 data\console.db | PASS | Fail "data\console.db missing; put db in at handoff time"（原有校验保留），exit 1 |
| V5 | 目标已存在 | PASS | 改名备份 `target5-bak-20260816-092634`（旧文件完整保留）而非删除；新目标正常安装 |
| V6 | 暂存清单无违禁 | PASS | `git diff --cached --name-only` 10 文件，无 `.exe`/`.db`/真实 `config.json`；`config.模板.json` 的 webdav/ai 段全空占位（enabled=false，url/username/password/base_url/api_key/model 全空） |
| V7 | HKCU Run 未被写 | PASS | 跑前 `[]`、跑后 `[]` 一致（test 模式全程未写注册表） |

## 二·证据索引

- 实现提交 `6bdbf32`（10 文件：tools\移交包\ 9 文件 + 设计\55 作废标注）。
- verify 产物：`work\verify\6bdbf32-9583\`（verdict.csv / changed-files.txt / git-status.txt）。
- 假包与 V1~V5 现场：`C:\Users\程环宇\AppData\Local\Temp\opencode\a5r2-v\`（fake-pkg、target1~5、target5-bak-*）。
- 基线复跑证据：`f495020` 独立 worktree 上同一 Core 用例同样失败（worktree 已移除）。
- 原移交包历史现场 `work\a5-package\工程管理-移交包\` 未动。

## 三·偏差与停点

1. **verify.ps1 总判定 FAIL**：仅因 CR-094 agent 的未提交现场（16 条目）导致"工作树干净"与"门禁可信"两项不通过；白名单/无 amend 均 PASS。已用手动等价格禁补数（见 §一），并留 verify 证据目录供合流后复跑。
2. **Core 1 例失败为基线预存在**（同用例在 f495020 独立 worktree 复现失败），夹具日期轮转所致，与本单无关；Core 总数 624 与基线一致、App 209/209 与基线一致。
3. **设计 §二 产物树补充**：树中未列 `app\` 与 `data\` 目录，但 install.ps1 的 robocopy 校验需要二者存在（原有逻辑不许改），故各以一个说明性占位文件入库（`app\README.txt`、`data\数据库备份移交时放入.txt`，后者为原包原文照搬）。
4. **UU远程条目删除理由**：`设计\65` 已裁定远程访问走「笔记本 Blazor Server + 浏览器 + Tailscale」，远程桌面不再是交付模型；未保留作兜底（Tailscale 已覆盖远程通道，且 UU远程需第三方账号）。
5. 停点未触发（无需启动真 exe；模板可无凭据构造；自动发现与原有 robocopy/Run 校验无冲突）。

已暂停，等待设计方验收
