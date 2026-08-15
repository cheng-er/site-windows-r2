# CLEAN 实施报告

> 依据：`设计\56-CR-CLEAN-仓库与磁盘整洁.md`（唯一执行依据）｜ 基线：`2167b5f`（`[整洁] 出 CR-CLEAN:仓库与磁盘整洁(归档分层,不删历史)`）｜ 会话：2026-08-15
> 提交：归档已在基线 `2167b5f` 收入 `设计\56`，本会话不再空提交归档；实施 1 个（本报告所在提交）。未 push、未 amend、未出包。
> `git mv` 71 件全部显示为 rename；内容 SHA256 71/71 一致。C2C / Replication V2 / shadow 播种零改动。生产资产零接触。`work\a5-package\` 保留。

## 0. 门禁

| 项 | 结果 |
|---|---|
| Debug 全量构建（树外 ArtifactsPath 全新，`-warnaserror`） | 0 warning / 0 error |
| Release 全量构建（树外 ArtifactsPath 全新，`-warnaserror`） | 0 warning / 0 error |
| Core 全量 | **623 / 0 / 0**（与 v3.0 一致） |
| App 全量 | **115 / 0 / 0**（与 v3.0 一致） |
| 生产库 / 退役目录 / 装机前备份 / restore-drill | 任何工具未打开、未列举其内部文件 |
| 出包 / push / amend | 未做 |

树外产物根：`%TEMP%\site-windows-clean\artifacts-debug` 与 `artifacts-release`。

## 1. 清理前后磁盘对照

动手前先量了 `work\` 逐目录体积（见第二节），再动手。

| 范围 | 动手前 | 动手后 | 说明 |
|---|---|---|---|
| `work\` | 10.2 GB / 10440 MB | 9.78 GB | 只删了点名的一次性目录；大头 gate/stage 未动 |
| `src\`+`tests\` 的 bin/obj/TestResults | 873.4 MB | 0（已删） | 仅 src/tests 下；未拆 `work\` 内同名目录 |
| `发布\历史版本\` 待搬 exe+说明 | 14 个 / 2.456 GB | 留下 v2.16 + `已移出说明.txt` | 移动到仓外，不是删除 |
| `发布\工程管理-v3.0-2026-08-14.exe` + `wwwroot\` | 保留 | 保留 | 当前版本 |
| `设计\` 文档 | 根下 00–18/43/54/旧视觉稿 | 根下只留现行面 + `已归档\` | `git mv`，不删 |
| `docs\验收记录\` | 根下 67 个文件 | 根下 19 个现行面 + `已归档\` | `git mv`，不删 |

## 2. work 逐目录处置（先列表，后动手）

动手前总量 **10.2 GB**。处置规则按单：`a5-package` 保留；点名一次性目录可删；其余拿不准不删。

### 2.1 保留

| 目录 | 动手前体积 | 处置 |
|---|---|---|
| `work\a5-package\` | 192.68 MB / 8 文件 | **保留**（A5 P3） |

### 2.2 已删（仅点名）

| 路径 | 体积 / 文件数 | 为什么可删 | 复核 |
|---|---|---|---|
| `work\b5-shots` | 3.11 MB / 16 文件 | 单点名一次性产物 | 已消失 |
| `work\b5f-shots` | 1.29 MB / 7 文件 | 单点名一次性产物 | 已消失 |
| `work\CR070-spike` | 196.77 MB / 398 文件 | 单点名一次性产物 | 已消失 |
| `work\CR065\probe` | 34.34 MB / 56 文件 | 单点名一次性产物 | 已消失 |
| `work\CR034\e-probes` | 0.0 MB / 0 文件 | 单点名一次性产物 | 已消失 |
| `work\a5-rehearsal\install-target-已预演-2026-08-14` | 194.48 MB / 7 文件 | 单点名一次性产物 | 已消失 |
| `src\SiteWindows.App\bin` | 622.64 MB / 988 文件 | gitignore 构建产物 bin/obj/TestResults | 已消失 |
| `src\SiteWindows.App\obj` | 15.04 MB / 399 文件 | gitignore 构建产物 bin/obj/TestResults | 已消失 |
| `src\SiteWindows.Core\bin` | 2.92 MB / 6 文件 | gitignore 构建产物 bin/obj/TestResults | 已消失 |
| `src\SiteWindows.Core\obj` | 4.04 MB / 31 文件 | gitignore 构建产物 bin/obj/TestResults | 已消失 |
| `tests\SiteWindows.App.Tests\bin` | 132.85 MB / 387 文件 | gitignore 构建产物 bin/obj/TestResults | 已消失 |
| `tests\SiteWindows.App.Tests\obj` | 1.19 MB / 35 文件 | gitignore 构建产物 bin/obj/TestResults | 已消失 |
| `tests\SiteWindows.App.Tests\TestResults` | 0.0 MB / 0 文件 | gitignore 构建产物 bin/obj/TestResults | 已消失 |
| `tests\SiteWindows.Core.Tests\bin` | 86.99 MB / 381 文件 | gitignore 构建产物 bin/obj/TestResults | 已消失 |
| `tests\SiteWindows.Core.Tests\obj` | 6.95 MB / 35 文件 | gitignore 构建产物 bin/obj/TestResults | 已消失 |
| `tests\SiteWindows.Core.Tests\TestResults` | 0.75 MB / 1 文件 | gitignore 构建产物 bin/obj/TestResults | 已消失 |

删除合计 **1366665468** 字节（约 1.27 GB）。`a5-package` 仍在。`b5-shots` / `b5f-shots` / `CR070-spike` / `a5-rehearsal\*已预演*` / `CR065\probe` / `CR034\e-probes` 已消失。

`bin/obj/TestResults` 只清了 `src\` 与 `tests\`。`work\` 里大量 gate/stage 目录内部也有构建产物，但宿主目录本身未点名，**未拆**，列入拿不准。

### 2.3 拿不准、未删（等设计方裁定）

`work\` 动手后仍约 **9.78 GB / 89 个目录**。下列均未删：

- 门禁/发布残留：`stage0-isolated-build`、`A0-gate`～`A6-gate`、`A4-2-publish`、`A6-publish`、`final-app-*`、`final-core`、`handoff-verify`、`migration-verify`
- 金标红绿夹具：`*-green*`、`*-red*`、`todo-lifecycle-*`、`lifecycle-*`、`schema-22-*`、`schema-23-*`、`android-local-promotion-*`、`close-lww-*`、`counterpart-*` 等
- 其它过程目录：`audit`、`rehearsal`、`baseline`、`a0-verify`、`a4-4`、`a4-f1`、`_b1_rc`、`CR065`（已只拆内部 probe）、`CR034`（已只拆内部 e-probes，现空）、`a5-rehearsal`（只拆了已预演子目录，留下 db-copy 与 txt）
- 散文件：`b5-*.py` / `b5f-*.py` / `b5*.ps1`、`A3-02.md`、`A3-03.md`、各类 log、本单临时 `clean-*.py/json`（gitignore，不入库）

## 3. 历史安装包（移动，不是删除）

目标：`D:\CCSwitch\claude\_归档-历史安装包\`（新建）。原处留下 `发布\历史版本\已移出说明.txt`。

保留未搬：`发布\工程管理-v3.0-2026-08-14.exe`、`发布\wwwroot\`、`发布\历史版本\工程管理-v2.16-2026-08-14.exe`。

搬了 **14** 个（13 个 exe + `说明.txt`），合计 **2,637,332,709** 字节（**2.456 GB**）。移动前后 SHA256 14/14 一致：

| 文件 | 字节 | SHA256（搬前=搬后） | 比对 |
|---|---|---|---|
| `工程管理-v2.10-2026-08-14.exe` | 202035374 | `1d14deb18d3580b5addf7a334aa7dc497454371ecc994a215150825156b4688e` | 一致 |
| `工程管理-v2.11-2026-08-14.exe` | 202035374 | `62aa8f0ba7efd0268c467760d39dbc65203b4e1cdcc015acb31d5026f6a229b4` | 一致 |
| `工程管理-v2.12-2026-08-14.exe` | 205064865 | `65a46b94f210e8c3f1225f51089ab9e632229d73c8040da76399e6994cfcccbf` | 一致 |
| `工程管理-v2.13-2026-08-14.exe` | 205081249 | `ee866f9fa98f2dbc947e2dc754a516ec2c71ba8994dadade9a9ade410f056737` | 一致 |
| `工程管理-v2.14-2026-08-14.exe` | 205109921 | `61a47da863e3747a8cb151f8da4f33a2752c15ffabfb78ccb917f75662005874` | 一致 |
| `工程管理-v2.15-2026-08-14.exe` | 205109921 | `63243bf139fbcf2e143609aa3472ee54ac8f59cb9ea5a63fc66eeb9134021e08` | 一致 |
| `工程管理-v2.3-2026-08-11.exe` | 201730734 | `18fe1d9ec72031b51b0079c015df4a4648d3395d20f576bd5a0b8db3d75aa59a` | 一致 |
| `工程管理-v2.4-2026-08-12.exe` | 201829038 | `656a2606a3c977bc717aae23f6403ca5e7c842d31b41d92f6711aa43f02646d3` | 一致 |
| `工程管理-v2.5-2026-08-12.exe` | 201859758 | `1994327322f98b5ab7a6ded45ca52d3b41180fb3fa0148184611f79a0552342e` | 一致 |
| `工程管理-v2.6-2026-08-12.exe` | 201859758 | `cb4b23f7f306989564cf71ac9d669e7cc7257b9ed20e11741c84dbf6efa8c0a4` | 一致 |
| `工程管理-v2.7-2026-08-12.exe` | 201867950 | `9c5ea8dd0da548a0e999bafd400005f2af64692b2c448eb7cfef273896db9f9a` | 一致 |
| `工程管理-v2.8-2026-08-13.exe` | 201872046 | `ff1d4abd78a225dae264e1e843e370c50145c606875518516c45726aa7fc4d75` | 一致 |
| `工程管理-v2.9-2026-08-13.exe` | 201876142 | `4be1a7b9294e8c9ee8a8cea225b6373a5d6c28b2d70faa75a532be14d0e1df34` | 一致 |
| `说明.txt` | 579 | `16f1ceb78420e231d431c3c2733fa71a7098dd49ea792ca3cb2ace17c12ce6c3` | 一致 |

目标目录现有上述 14 个文件。需要时按文件名从该目录拷回 `发布\历史版本\`。

## 4. git mv 哈希比对（71/71 一致）

`git status` 71 条均为 `R`（rename），0 条删+增。

| 原路径 | 新路径 | SHA256 | 比对 |
|---|---|---|---|
| `设计\00-立项与路线.md` | `设计\已归档\00-立项与路线.md` | `b69f58730fe832940beb5f4869ea16ec716e3404c72e4d06581602ad0cf4f737` | 一致 |
| `设计\01-功能界面定稿.md` | `设计\已归档\01-功能界面定稿.md` | `f64fb6d78184ca8c47265063b1ec319096c7aa009152a50889ce46acb94d00a0` | 一致 |
| `设计\02-W5双轨对拍与退役方案.md` | `设计\已归档\02-W5双轨对拍与退役方案.md` | `aefd5723d1e6e2c940f35a241240ba43469386aa0b2642fcc78ee358f4c84a5f` | 一致 |
| `设计\03-R1界面精简与美化.md` | `设计\已归档\03-R1界面精简与美化.md` | `4fe026e4e592cd3f099159b9e07017c539c2a28f8f6f78a443c51829fb3becbc` | 一致 |
| `设计\04-R1实施任务单.md` | `设计\已归档\04-R1实施任务单.md` | `bbca78f7323e535e36ce6e3b9f24d66d6278b79ae50ab83da0307fc534b8d7df` | 一致 |
| `设计\05-R1补遗实施任务单.md` | `设计\已归档\05-R1补遗实施任务单.md` | `3ac6cb60f591a54101a11d603eda601bc766d3f3b2bf08b5989550ecfb2214ea` | 一致 |
| `设计\06-多端同步04协议设计RFC.md` | `设计\已归档\06-多端同步04协议设计RFC.md` | `b1d3c63cac10fdbf496f9b23e033fe4f7da84ad6aaded90c0b46ff6eac250cc0` | 一致 |
| `设计\07-多端P1实施任务单.md` | `设计\已归档\07-多端P1实施任务单.md` | `7a05b35fb36ddcc803eb319a569db0d0244d12961f91ae2efb607b7bcda2da19` | 一致 |
| `设计\08-多端P2实施任务单.md` | `设计\已归档\08-多端P2实施任务单.md` | `fe771eccfabb4cd7eb193028cb43364d8cf4bf3681608a1b3e59d9aa668f3dfc` | 一致 |
| `设计\09-CR010工程进度可编辑实施任务单.md` | `设计\已归档\09-CR010工程进度可编辑实施任务单.md` | `f680f622481010e4d1ae545af5ad5cc819dd7dd61169bcd3ca09095efed90c24` | 一致 |
| `设计\10-压缩工期派活总控.md` | `设计\已归档\10-压缩工期派活总控.md` | `5a55e1c20ce66daf591ed8fab1fb6de1b0e0c07fd14011f735be3bd019645ab3` | 一致 |
| `设计\11-CR011手机上行中间态边沿触发实施任务单.md` | `设计\已归档\11-CR011手机上行中间态边沿触发实施任务单.md` | `32ed933ffcfe67eb6cea00bf6f3b630920776a02b3a1aaf1f6be2ddb1a24891f` | 一致 |
| `设计\12-CR012横道图底部横向滚动条实施任务单.md` | `设计\已归档\12-CR012横道图底部横向滚动条实施任务单.md` | `c87a54227fe1b390804d6218cfa587b16e491288cd5980e644dd9cdb7759f725` | 一致 |
| `设计\13-CR013记录页月历自适应实施任务单.md` | `设计\已归档\13-CR013记录页月历自适应实施任务单.md` | `2e8d7b36be04fabc41133dc3dee069f5eb65de497837e001cde6c308d2faff92` | 一致 |
| `设计\14-优秀开源项目对标案例调研.md` | `设计\已归档\14-优秀开源项目对标案例调研.md` | `dbfea0cbdeb22096fab46f4bf81a292e825452103eaf9d152ee7ee376cdea717` | 一致 |
| `设计\15-开源借鉴定案清单.md` | `设计\已归档\15-开源借鉴定案清单.md` | `2814017aadc8b02e6def1a180fbaf770aa95d9d2659faa20d213527578d8b398` | 一致 |
| `设计\16-路线R2实施总控.md` | `设计\已归档\16-路线R2实施总控.md` | `6bb4873e1bffdb0501a5f2ce937b03e4b962d7f6754836fde4c97dabc8fec55b` | 一致 |
| `设计\17-CR020-NET10升级任务单.md` | `设计\已归档\17-CR020-NET10升级任务单.md` | `471c6c6ef376dd1f94c5e4ef2d466fc2b7d159a153d5766f0f7aab3105c34f53` | 一致 |
| `设计\18-DeepSeek-Flash-CR020受控执行手册.md` | `设计\已归档\18-DeepSeek-Flash-CR020受控执行手册.md` | `683fc0dd1f59151234cf55434fb67d4d5910ea5d6006d8cd058dfa38e2205f4d` | 一致 |
| `设计\43-R2视觉定稿.md` | `设计\已归档\43-R2视觉定稿.md` | `97a3f4c9d65a00ec4517630efbe4abfe7a0fb4b65c1d5ea0812cd4cde1f7cf2f` | 一致 |
| `设计\54-多端同步双机联试方案.md` | `设计\已归档\54-多端同步双机联试方案.md` | `bf7b94d0da04f3abc61ff26b425a6eeca6ba84c8577cbb1c3652c0f99aad4e4e` | 一致 |
| `设计\R1终稿渲染.html` | `设计\已归档\R1终稿渲染.html` | `b292b24e4b822fa2f7c0d375038913a9ec6f9b599af2e01f78ac6cd4be5fd967` | 一致 |
| `设计\R2视觉定稿渲染.html` | `设计\已归档\R2视觉定稿渲染.html` | `24df57713ac0b199aa3ace086ea1274f5c2b174b69bf586936cf07aaca8ee9f0` | 一致 |
| `docs\验收记录\A0-验收.md` | `docs\验收记录\已归档\A系列与更早\A0-验收.md` | `af51c306ae0c1319844b97f0ba46605822b162d93d8d341b567189c3b82daa11` | 一致 |
| `docs\验收记录\A1-验收.md` | `docs\验收记录\已归档\A系列与更早\A1-验收.md` | `99fc39978731af0e8f9e6147784505a1fff7200a0e219bc6c21bf7a252325074` | 一致 |
| `docs\验收记录\A2-验收.md` | `docs\验收记录\已归档\A系列与更早\A2-验收.md` | `fc16106d4b16b5246d517c7eb0ee250b4948b3fe550f316fbb69d75b4d5ff3fe` | 一致 |
| `docs\验收记录\A3-验收.md` | `docs\验收记录\已归档\A系列与更早\A3-验收.md` | `c1c778053c67b0f349dedbf47592d245964a7fb9a9aa302304a01959af7dfa7d` | 一致 |
| `docs\验收记录\A4-0-GoNoGo审计.md` | `docs\验收记录\已归档\A系列与更早\A4-0-GoNoGo审计.md` | `085d0c9751b0f028b7526332639ae0108e8f7394fb71347631d1d8600a21a272` | 一致 |
| `docs\验收记录\A4-3-预演.md` | `docs\验收记录\已归档\A系列与更早\A4-3-预演.md` | `4613aeaf184bda419b2accd6f00c7c121d66540c387bdbe5a4daca0131682947` | 一致 |
| `docs\验收记录\A4-退役与出包执行报告.md` | `docs\验收记录\已归档\出包记录\A4-退役与出包执行报告.md` | `a66d30a895080807d3bca986690f41a13a8b2ea4cdbe6ec1a1908c147b5ee0dc` | 一致 |
| `docs\验收记录\A4-验收.md` | `docs\验收记录\已归档\A系列与更早\A4-验收.md` | `2490c5a498d469ba88e0a16fefc0d129c3ad2cd942755c8cbe88030d83d2358b` | 一致 |
| `docs\验收记录\BATCH-progress.md` | `docs\验收记录\已归档\A系列与更早\BATCH-progress.md` | `547c9ad384bcc8de5e61986b14a39af55dc847fb944af968a5c80550230366cb` | 一致 |
| `docs\验收记录\CR010-副本库对拍.json` | `docs\验收记录\已归档\A系列与更早\CR010-副本库对拍.json` | `107910f925601e33c24ddef579cabc9d1c050bd3deb46b8c5910d67c2c6600c0` | 一致 |
| `docs\验收记录\CR010-走查.md` | `docs\验收记录\已归档\A系列与更早\CR010-走查.md` | `45f8f8d2c7131a59dc78b89a09575408e82fd40d9bbfd3bb3b92151585680b53` | 一致 |
| `docs\验收记录\CR011-副本库对拍.json` | `docs\验收记录\已归档\A系列与更早\CR011-副本库对拍.json` | `5f40be668ba6c0bd7369579d0d46d7275915b582a52a026ae6c28a220c911d4b` | 一致 |
| `docs\验收记录\CR011-走查.md` | `docs\验收记录\已归档\A系列与更早\CR011-走查.md` | `db7d5b5aa29e1db15e4b16ef25ea764605234ce6eeb0ad102900c4505881a720` | 一致 |
| `docs\验收记录\CR012-走查.md` | `docs\验收记录\已归档\A系列与更早\CR012-走查.md` | `abcc933b4263d80a7a552c7da9d8f5ad641417b23f40eee840e47326f802cb55` | 一致 |
| `docs\验收记录\CR013-走查.md` | `docs\验收记录\已归档\A系列与更早\CR013-走查.md` | `fc7037d8b3094d9c456931e0f238f857599172970bf248cdc83edefbd3110c53` | 一致 |
| `docs\验收记录\CR020-走查.md` | `docs\验收记录\已归档\A系列与更早\CR020-走查.md` | `ddb686240c35c8e8651cab2c2ab291e326c63738e4b6a6e2475e26df57580e2b` | 一致 |
| `docs\验收记录\CR021-副本库对拍.json` | `docs\验收记录\已归档\A系列与更早\CR021-副本库对拍.json` | `b5df91e72a80c63985ffa5e44c0acf57b1b8968f72912be8cdf367c61ea1d4f3` | 一致 |
| `docs\验收记录\CR021-走查.md` | `docs\验收记录\已归档\A系列与更早\CR021-走查.md` | `49b6c42a2139cfdb82fa30b46aeca4cea39f5b6deb9e568f6b6291fb9c5966e6` | 一致 |
| `docs\验收记录\CR031-implementation-report.md` | `docs\验收记录\已归档\A系列与更早\CR031-implementation-report.md` | `45d599e78f133cdc40d8b77ab0ba8e7bfc1d50beb3eb5834d4791912328dc80f` | 一致 |
| `docs\验收记录\CR032-implementation-report.md` | `docs\验收记录\已归档\A系列与更早\CR032-implementation-report.md` | `f07e88b4248f5ec0e1392c4d92151653cc2ef532a2edde6b3c2a6a630200f2fe` | 一致 |
| `docs\验收记录\CR033-implementation-report.md` | `docs\验收记录\已归档\A系列与更早\CR033-implementation-report.md` | `94b073c1e761766c7f64dd45608742522feaa7c01390ac9df407e198f6d59208` | 一致 |
| `docs\验收记录\CR034-implementation-report.md` | `docs\验收记录\已归档\A系列与更早\CR034-implementation-report.md` | `3c25e1487ced24330ec8dfdc54dfef9473c12d6f14d19e0732d8314fab27f773` | 一致 |
| `docs\验收记录\CR063-implementation-report.md` | `docs\验收记录\已归档\A系列与更早\CR063-implementation-report.md` | `2949dbe08252797e6eda00048844356ee0b798e475e80bc05672f9a3d5bd97ec` | 一致 |
| `docs\验收记录\CR063-T1-STOP-report.md` | `docs\验收记录\已归档\A系列与更早\CR063-T1-STOP-report.md` | `5c6e34df8919701735ee010fb7145ed2a036a941c560c01dd4d4e54e4168580c` | 一致 |
| `docs\验收记录\CR065-implementation-report.md` | `docs\验收记录\已归档\A系列与更早\CR065-implementation-report.md` | `9ab792806bc334a9653c4b11ad0780c74e4e16b3a068863026f459d515e59287` | 一致 |
| `docs\验收记录\F1-A5-A6-合并回报.md` | `docs\验收记录\已归档\A系列与更早\F1-A5-A6-合并回报.md` | `3a34d055e5ac996ab9533b7c4b7983d9ecbe46966f30eb72ba9654530e973160` | 一致 |
| `docs\验收记录\F3-走查.md` | `docs\验收记录\已归档\A系列与更早\F3-走查.md` | `ff395dbc18927445814dd75d1182bec43393ff302b4b1d127b05914fa0d38d7c` | 一致 |
| `docs\验收记录\M1-v1.6出包.md` | `docs\验收记录\已归档\出包记录\M1-v1.6出包.md` | `5fd3d606d1f4bb7e8c4e26fdde64d3fb0c80ed10c5fc60f7415ed1d04c004d0a` | 一致 |
| `docs\验收记录\M5-2-WebDAV保存修复.md` | `docs\验收记录\已归档\A系列与更早\M5-2-WebDAV保存修复.md` | `18d87bf3782cbbe6c74066cf89ca68a2e449eb693a28dd487789b98fa6e1282f` | 一致 |
| `docs\验收记录\M5-2-设置页崩溃修复.md` | `docs\验收记录\已归档\A系列与更早\M5-2-设置页崩溃修复.md` | `ccfa59707fca4b743a1499062ec5469fa6c41075fbf9076a078fcad8c7d238ea` | 一致 |
| `docs\验收记录\M5-底档.md` | `docs\验收记录\已归档\A系列与更早\M5-底档.md` | `b06c605ac534a89d60549d5b07239f498cec95c00231a34f0afa116dca5655c3` | 一致 |
| `docs\验收记录\M5-预演.md` | `docs\验收记录\已归档\A系列与更早\M5-预演.md` | `1686d6a8a3fdfd5870871e555d29fe64fd227d73712781844ee4224e025b74e3` | 一致 |
| `docs\验收记录\R1-设置页与Fable预览差异.md` | `docs\验收记录\已归档\A系列与更早\R1-设置页与Fable预览差异.md` | `4de96b905c0f6fbe0ae2832c6f783af501fc712deb28ba7aa9f3971bcda41e73` | 一致 |
| `docs\验收记录\R1-走查.md` | `docs\验收记录\已归档\A系列与更早\R1-走查.md` | `8f72671118d14e81047ef6df6bc83bf584e7973bd3ecaf63f97afde55fe7d4b0` | 一致 |
| `docs\验收记录\R1补遗-走查.md` | `docs\验收记录\已归档\A系列与更早\R1补遗-走查.md` | `c23186543e68f85a4d0850caa82051523c67283455597d08b211841df466f0ff` | 一致 |
| `docs\验收记录\STATION1-implementation-report.md` | `docs\验收记录\已归档\A系列与更早\STATION1-implementation-report.md` | `8318400d11f22661566ae5f4ea5b246439d14c645166f46abca6bb52a1918cc2` | 一致 |
| `docs\验收记录\UI改造-按钮与层级-任务单.md` | `docs\验收记录\已归档\A系列与更早\UI改造-按钮与层级-任务单.md` | `8dac8827ee0f4aca50bd94e25f3a0309161ad7b4dabac45a58055ba4598f355b` | 一致 |
| `docs\验收记录\v2.8-出包.md` | `docs\验收记录\已归档\出包记录\v2.8-出包.md` | `ff77f0a238f5a91565e91fc639fc5cb7798b8f1cee33c87e55f56af659da735d` | 一致 |
| `docs\验收记录\v2.9-出包.md` | `docs\验收记录\已归档\出包记录\v2.9-出包.md` | `fd5becdc301211d78e6ebb5e78375aa68bff8745ee886d4f711756b2b3762e32` | 一致 |
| `docs\验收记录\W3-F-走查.md` | `docs\验收记录\已归档\A系列与更早\W3-F-走查.md` | `ea0aeabdef91638f54a5af5673085e85baa466ef9b4558298a2eb0d7ff24d71a` | 一致 |
| `docs\验收记录\W4-F-走查.md` | `docs\验收记录\已归档\A系列与更早\W4-F-走查.md` | `62ef81a1ac930d335dc54e33e8aa937e31945905ff7b0b6035e4d146ca92ab5c` | 一致 |
| `docs\验收记录\多端P1-走查.md` | `docs\验收记录\已归档\A系列与更早\多端P1-走查.md` | `473665e4b9f1179004c8c631f0e4fc6786151a6f7663636ef9d582dd5eb16f14` | 一致 |
| `docs\验收记录\多端P2-3-关联口径调查.json` | `docs\验收记录\已归档\A系列与更早\多端P2-3-关联口径调查.json` | `dec0bd8feabed18ace131dd353fb94b3a0a12dc018462438d5c02e4420c6c547` | 一致 |
| `docs\验收记录\多端P2-3-副本库对拍.json` | `docs\验收记录\已归档\A系列与更早\多端P2-3-副本库对拍.json` | `bc2dc0164c6bbb8ccac530db5d4fc7bedfd8bdb2ab5440ed532e9ba6e4e0d374` | 一致 |
| `docs\验收记录\多端P2-3-走查.md` | `docs\验收记录\已归档\A系列与更早\多端P2-3-走查.md` | `c19d6d13a030410f665ffa40abc32eab44796c115ab5c35c0ca7d07fa72b550e` | 一致 |
| `docs\验收记录\多端P2-副本库对拍.json` | `docs\验收记录\已归档\A系列与更早\多端P2-副本库对拍.json` | `e44c3b27c0ecdc84b7029f68ed18aae7e89a11942db6a425ca9849e80c218f5a` | 一致 |
| `docs\验收记录\多端P2-参考对拍.py` | `docs\验收记录\已归档\A系列与更早\多端P2-参考对拍.py` | `bbcaa9aa475456a496423632e78eb9739b99696b87bbf4e96950dc75cddd14fa` | 一致 |
| `docs\验收记录\多端P2-走查.md` | `docs\验收记录\已归档\A系列与更早\多端P2-走查.md` | `2c7b8d9fd766d5f0c4267c67c3397b4ef89badcb09a7dac029282b4d548438c8` | 一致 |

设计根现行面：`44`～`53`、`55`、`56`、`R7-定稿-世界B.html`、`README.md`、`契约\`。`00`～`18`、`43`、`54`、`R1/R2` 视觉稿在 `设计\已归档\`。

验收记录根现行面：`验收交接说明.md`、`A5-移交记录.md`、`A5-笔记本准备说明.md`、B0～B5 / B5F 实施与验收（含 B2/B3 的 implementation-report）。出包 4 件进 `已归档\出包记录\`，其余 44 件进 `已归档\A系列与更早\`。

## 5. README 六处（F-2）修改前后

| 项 | 动手前 | 动手后 |
|---|---|---|
| `.NET 8` → .NET 10 | 原文第五节已是「需 .NET 10 SDK」，未再改字 | 保持 .NET 10 |
| `单测 92 项` → Core 623 / App 115 | 写的是「644 项：Core 554 + App 90」 | **Core 623 / App 115** |
| `net8.0-…` 发布路径 | 原文已是 `net10.0-windows10.0.18362.0\win-x64\publish` | 保持 |
| 数据字典 `v1.4` → schema 2.3 | 第六节写 site-console 02「schema 1.9」 | 改为 `设计\契约\02` **schema 2.3** |
| `W5开跑前底档` → M5 | 原文已是 `M5开跑前底档-2026-08-10.db` | 保持 |
| 加《当前技术路线一句话》 | 无 | 已加，与 `设计\README.md` 同口径 |

`设计\README.md` 已改写：当前技术路线、现行文档索引、已归档说明。`验收交接说明.md` 只改被 `git mv` 打断的相对路径，正文不重写。

## 6. 生产资产声明

| 路径 | 本单 |
|---|---|
| `D:\CCSwitch\claude\site-windows\data\`（含 console.db / wal / shm / 备份链） | 零接触（未打开、未拷贝、未列内部文件） |
| `D:\CCSwitch\claude\site-console-已退役-2026-08-14\` | 零接触（仅知目录存在） |
| `D:\CCSwitch\claude\装机前备份-2026-08-12\` | 零接触（仅知目录存在） |
| `D:\CCSwitch\claude\restore-drill\`（含 restored.db） | 零接触（仅知目录存在） |

冻结代码 `SqlitePeerC2CService` / `PeerEndpointTransport` / `PeerSyncCoordinator` / `replication_v2_*` / 迁移器 shadow 播种：`git diff` 无名。

## 7. 提交说明

- 归档提交：已是基线 `2167b5f`（只含 `设计\56`）。
- 实施提交：本报告 + 71 rename + README 两份 + 交接说明路径修正。
- 不 push、不出包、不 amend。`发布\` 与 `work\` 不入库。

已暂停，等待设计方验收

