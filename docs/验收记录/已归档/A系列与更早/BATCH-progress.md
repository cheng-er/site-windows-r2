# BATCH 进度

0843cbaa542ca1d311734eb3b66b194cbc2b722b / CR-034 落库 / Debug 0 warning 0 error；Release 0 warning 0 error；Core 489/0/0；App 58/0/0 / 无停点（提交前证据行尾空白已机械纠正）
5062280ef482388973f428b89ad9f5a507d82938 / 站 1 证明 + v2.3 出包 / Debug 0 warning 0 error；Release 0 warning 0 error；Core 489/0/0；App 58/0/0 / 无停点（九项迁移证明全 PASS；一次性 probe 编译装配问题已如实记证）

fffa479c9cf15733bf2b37dec4a3a45cc3339e8a / B1 · R3 时间语义 / Debug 0 warning 0 error；Release 0 warning 0 error；Core 514/0/0；App 67/0/0 / 无停点（实施会话只读进度文件元数据的过程偏差已记录；提交依据为 root 独立门禁）

dd3866f7639d905586724fb35fd5c45a24ab9ec5 / B2 · R4 审计与关联 / Debug 0 warning 0 error；Release 0 warning 0 error；Core 537/0/0；App 73/0/0 / 无停点（1.8→1.9 前置/后置真字节证明全 PASS；CR-034 F1-F7 已吸收）

d1bfdfe9252db100816684eec23c6332c5eb5a1b / B3 · R5 视觉主题 / Debug 0 warning 0 error；Release 0 warning 0 error；Core 537/0/0；App 77/0/0 / 无停点（全 App XAML 语义画刷动态化；待装机走查清单已入报告）

提交 6（B1R） / R-1 + R-2 + R-5 / Debug 0 warning 0 error；Release 0 warning 0 error；Core 537/0/0；App 77/0/0 / 无停点（证据：docs/测试输出/B1-time-semantics-tests.txt）

提交 7（B2R） / R-3 + R-3b / Debug 0 warning 0 error；Release 0 warning 0 error；Core 538/0/0；App 77/0/0 / 无停点（最新 500 行窗口；边界 batch 完整补齐）

提交 8（B3R） / R-4 a/b/c + 契约扫描加固 / Debug 0 warning 0 error；Release 0 warning 0 error；Core 538/0/0；App 78/0/0 / 无停点（命名色、代码冻结画刷及对话框遮罩均纳入主题契约门禁）

提交 9（N-1） / AccentShade2/3/4 实色色带 + Coordination 独立取色 + L-9 / Debug 0 warning 0 error；Release 0 warning 0 error；Core 538/0/0；App 78/0/0 / 无停点（light/dark 键集全量相等；选中日期轮廓恢复较强语义令牌）
17cbb8a / CR-063 V1 视觉改版 / Debug 0 warning 0 error、Release 0 warning 0 error、Core 538/0/0、App 79/0/0 / 暂停点（无；V1-g 圆角静态扫描四档豁免清单已记录于实现报告）
T1（C1）停机报告 / 代码零改动 / option 1 按字面不可实施：下行 payload 五种形态均不含 status（冻结协议），ack 路径看不到『实际发送给手机的状态』，日报条目连 outbox 行都没有；详见 docs\验收记录\CR063-T1-STOP-report.md，等待设计方裁定
T1（C1）option 3 完成 / 导出成功后按手机快照播种空基线（sj_last_status='' 守卫 + note 排除，无审计无复制记账）/ Debug 0 warning 0 error、Release 0 warning 0 error、Core 545/0/0、App 79/0/0 / 真字节证明 docs\测试输出\CR063-T1-c1-status-baseline.txt ALL_PASS（生产 55 行中 4 行合格空基线播种，仅 sj_last_status 列变化，其余 9 表计数不变）
T2（R1+R2+R3+L-4）完成 / SqliteWriteTransaction 统一七个写事务入口 + ItemSurface 单一列面（36列/31复制面，含协议测试）+ MigrationResult 具名构造 + FlushThenAudit 固化顺序 / Debug 0 warning 0 error、Release 0 warning 0 error、Core 549/0/0、App 79/0/0 / 真字节证明 docs\测试输出\CR063-T2-write-path-proof.txt ALL_PASS（装机前 1.4 底档副本、AppliedChangeCount 8 后 0、逐断言同 RELEASE24）
T3（R4+R5+R6）完成 / 站点今天全面替换机器时区（含 V1 新增 BuildStatTiles 经 Build 的 today 与 AppEnvironment.SectionHeader）+ 合同扫描零 DateTime.Today；RelayCommand Func<Task> 路径全量接管异步命令（零 async void），TimeStream 闭环圈与主窗卷宗火忘任务挂宿主错误通道；IAppInteraction 接缝落地（零 MessageBox、零 Views 引用，合同扫描守卫）/ Debug 0 warning 0 error、Release 0 warning 0 error、Core 549/0/0、App 86/0/0 / 暂停点（无）
T4（O1-O8、O10-O12、L-2、L-3、L-11）完成 / O1 搜索防抖+取消+按日缓存；O2 脏页切片刷新；O3 v1 上行同 v2 硬上限；O4 日报匹配按日期预过滤；O5 寄存器读回改单 JOIN；O6 field_versions 按 segment 键查询；O7 版本变更时迁移前快照+迁移后完整性检查（真字节证明 ALL_PASS）；O8 摘要移出写门；O10 keep/dismiss 补审计行（4 个既有测试改断言）；O11 脏整数带字段名大声失败；O12 删 DownlinkEvent/Bundle（PeerEndpointTransport 有引用保留，已记录偏差）；L-2 导入重校验；L-3 删死重载+旧构造；L-11 提醒诊断复位+按条目去重 / Debug 0 warning 0 error、Release 0 warning 0 error、Core 552/0/0、App 86/0/0 / 暂停点（无）
T5（Nit 1-12 + L-1、L-7、L-10、L-12~L-18）完成 / Nit1 版本常量单一来源；Nit2 SiteClock 统一（原已是站点时间，现同源）；Nit3 备份审计 JSON 改 JsonSerializer；Nit4 SiteClock/IdGen 抽离（6 处 Now/5 处 ChinaOffset/9 处 Guid）；Nit5 GetAsync 加 ct（反射测试适配）；Nit6 失败退避+类别；Nit7 AI 响应体 1MiB 上限+配置 IO 包装；Nit8 中文数词至 99；Nit9 TextUtil.FirstLine（4 份归 1，占位符归调用方）；Nit10 同步卡绑定真实断流预警；Nit11 GetByStatus 收紧空白；Nit12 显式 Select()（OneWay+Checked）；L-1 变更集首尾按解析时刻；L-7 InfoSoftBrush 改 info 色相；L-10 Freezable 渲染断言（真抓到 CardShadow 冻结缺陷，x:Shared=False 修复）；L-12 ReminderTimeText 标记冻结待接线；L-13 多轮结算测试；L-14 下周X+7 与当日吸收备案测试；L-16 仓库根 AssemblyMetadata 固化（树外产物 8 项扫描测试全绿）；L-17 注释更正；L-18 删 OfCategory+协调专属色相双调色板 / Debug 0 warning 0 error、Release 0 warning 0 error、Core 554/0/0、App 87/0/0（树内+树外产物同绿）/ 暂停点（无）
T6（R7 MainViewModel 拆分）完成 / 纯移动拆出 AiSessionHost（AI 三 gate+客户端生命周期）、SyncHost（手机+C2C 编排）、DailyOperationsHost（备份/结算/提醒），MainViewModel 1481→838 行保留导航与 IWriteHost 门面；七个关停步骤主体原样移入宿主、顺序与 gate 语义零改动；公共行为/签名全部保留 / Debug 0 warning 0 error、Release 0 warning 0 error、Core 554/0/0、App 87/0/0 / 暂停点（无）
CR-064 完成 / 逐元素按 3bce6b8 恢复 18 个直接 999 圆角（BtnPill=14、ScheduleBar=4）并把 KindChip Setter 改为实际半高 11；契约硬禁 999 与任何单值 >20 / 树外 ArtifactsPath：Debug 0 warning 0 error、Release 0 warning 0 error、Core 554/0/0、App 87/0/0 / 暂停点（无）
e574826 / CR065 W1 主题层 / 树外 ArtifactsPath：Debug 0 warning 0 error、Release 0 warning 0 error、Core 554/0/0、App 87/0/0 / 无停点（契约测试补两条具体几何豁免：细滚动条 7px 滑块半高 3.5、主按钮内层 1px 高光内缩半径 7）
7a544ac / CR065 W2 窗框与顶栏合并 / 树外 ArtifactsPath：Debug 0 warning 0 error、Release 0 warning 0 error、Core 554/0/0、App 87/0/0 / 无停点（渲染冒烟在离屏环境照常全绿，WindowChrome 惰性）
2db4781 / CR065 W3 工作台重做 / 树外 ArtifactsPath：Debug 0 warning 0 error、Release 0 warning 0 error、Core 554/0/0、App 87/0/0 / 无停点（行点击/完成圈按旧 XAML 契约传条目 VM 而非 Card，OpenCommand 两分支均以 VM 命中）
082fbeb / CR065 W4 时间流打磨 / 树外 ArtifactsPath：Debug 0 warning 0 error、Release 0 warning 0 error、Core 554/0/0、App 87/0/0 / 无停点（StatusText 三值 未处理/跟进中/已闭环 已确认，字符串触发器按实际值集挂）
075aed9 / CR065 W5 待办与问题库扫尾 / 树外 ArtifactsPath：Debug 0 warning 0 error、Release 0 warning 0 error、Core 554/0/0、App 87/0/0 / 无停点（完成行标题划线降灰按无条件样式实现，与 W4-3 同型）
e6d0b8d / CR065 W6 侧栏设置与契约扫描 / 树外 ArtifactsPath：Debug 0 warning 0 error、Release 0 warning 0 error、Core 554/0/0、App 90/0/0 / 无停点（①三处遗留 → 按字形禁令一并改写成 到/空格/斜杠，纳入扫描首跑即绿；②主窗 2×2 冒烟把 SITE_WINDOWS_DB 先指到不存在路径，InitializeAsync 走「库未找到」分支，全程零 SQLite 句柄；③冒烟收尾用 Hide() 而非 Close()——主窗 OnClosing 强转真实 App 类，测试宿主只有裸 Application，Close 会击穿进程；④角标文字按裁定复用 SwitchThumbBrush）
2eb5f71 / [发布] v2.7 出包 / 1.9 no-op 证明 ALL_PASS（源=备份链最新档 41C4AABC…，真实迁移器两次 AppliedChangeCount=0、integrity ok、1.9、shadow、14 表计数全不变，证据 docs\测试输出\RELEASE27-migration-1.9-noop.txt）；exe 201,867,950 B、SHA256 9C5EA8DD…；v2.6 移入历史版本并更新说明.txt；README 发布块更新
v2.8 出包 / R2 视觉定稿落入 WPF + 设计去重 / Debug 0 warning 0 error；Release 0 warning 0 error；Core 554/0/0；App 90/0/0 / exe 201,872,046 B、SHA256 FF1D4ABD…；v2.7 移入历史版本；未改 Core/schema，未写主仓发布目录
v2.9 出包 / 滴答+To Do 中文排版 + 强调色 #4772FA（侧栏深色底不变） / Debug 0 warning 0 error；Release 0 warning 0 error；Core 554/0/0；App 90/0/0 / exe 201,876,142 B、SHA256 4BE1A7B9…；v2.8 移入历史版本；未改 Core/schema，未写主仓发布目录
