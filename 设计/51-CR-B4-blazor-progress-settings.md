# 51 · CR-B4 — 工程进度 + 设置 in Blazor，附 B3 两项目验修正（本地流程）

> Designer: Fable ｜ 2026-08-14 ｜ Base: local `master` @ `366e6c6`（v2.15）｜ Master plan: `设计\47` §1（本单微调:弹窗/抽屉全面 Blazor 化移入 B5 壳统一,理由见 §5）
> 流程同 B3：本地 master 两提交（归档→实施）、逐文件 add、不 push、不出包（v2.16=设计方验收时）。生产库零工具接触。Binding-parity 规则继续：现行 `ProgressPage.xaml` / `SettingsPage.xaml` 为绑定唯一事实源，先枚举入报告。

## 1. B3-F1 — 待办分条清单点开不显示（用户复现的 bug，最先修）

**已核事实**：`TodoLive.razor` 只挂了页级钩子（`Vm` INPC + `Groups/CompletedRows/四个 Options` 集合，`HookAll` 处），**行级 `TodoRowViewModel` 的 PropertyChanged 与 `ChecklistSteps` 的 CollectionChanged 均未订阅**；`ToggleChecklistCommand`（`TodoViewModel.cs:54`）只翻 `IsChecklistExpanded`。

两条并行线索，先诊断后修，都写进报告：

1. **渲染通知缺失**：点击事件后 Blazor 会自动重画一次，但其后任何**异步**到达的行级变化（步骤装载、勾选回写、错误文案）都无人监听。修法=行级挂钩模式：

```csharp
// Groups/CompletedRows 变化时重挂；Dispose/重挂前逐一退订。
private void HookRows()
{
    foreach (var g in Vm.Groups)
        foreach (var row in g.Rows)
        {
            HookInpc(row);
            HookCol(row.ChecklistSteps);
            foreach (var step in row.ChecklistSteps) HookInpc(step);
        }
}
```

（`OnCollectionChanged` 里对 `Groups`/行集合的变化调用 `HookAll` 级联重挂——防泄漏与漏挂。）

2. **步骤装载路径**：查 WPF 侧 `ChecklistSteps` 何时何地被填充（构造期同步？还是展开时由某异步装载器填？grep `ChecklistSteps` 的写方）。若是展开触发的懒装载且入口在 WPF code-behind/触发器,把该入口接到 Blazor 展开路径（仍走既有 VM 方法,零新业务逻辑）。

验收判据：待办行点进度徽标→分条逐条显示→逐步打勾即写库、完成步划线、错误文案可见。

## 2. B3-F2 — 问题库看板改「横向排列、纵向分区」（用户裁定）

现行 `.board` 是四列横排、列内纵堆。改为：**分类=纵向分区段，卡片=区内横向流式**。结构：

```razor
<div class="wall">
  @foreach (var col in Vm.Columns)
  {
    <div class="wallband">
      <div class="sechead"><h4><i class="coldot" style="background:@BrushCss(col.TitleBrush)"></i>@col.Title</h4>
        <span class="cnt">@col.CountText</span></div>
      <div class="wallcards">
        @foreach (var card in col.Cards) { /* 卡片模板原样复用（含 v2.15 的空字段/严重度/clamp4 规则） */ }
      </div>
    </div>
  }
</div>
```

```css
.wallband + .wallband{margin-top:26px}
.wallcards{display:grid;grid-template-columns:repeat(auto-fill,minmax(250px,1fr));gap:12px;align-items:start}
.wallcards .rcard + .rcard{margin-top:0}
```

空分类（计数 0）整段隐藏正文只留段头；`.board/.boardcol` 旧样式删除（css 与 razor 同步清理）。

## 3. 工程进度 — `Ui\ProgressLive.razor`（R7 §⑦ 为视觉基准，结构以现行 XAML 为准）

- 先枚举 `ProgressPage.xaml` 绑定（预期含：横道/表格切换、节点行集合、计划与实际区间分数、滞后标记、今天线、`导入年度计划` 命令与从机禁用态、编辑相关命令、CR-012 底部横向滚动条区）。
- 视觉映射按 R7 §⑦：名称列 + 泳道（计划=灰轨 `track`、实际=蓝条、滞后=琥珀）、今天线=红竖线（位置来自 VM 既有分数值，缺则按现行 XAML 的等效换算,记录来源）；横道条圆角 **4px**（既有红线：条不是药丸）。
- **CR-012 语义保留**：横道区 `overflow-x:scroll`（恒显）,用与全局同风格但加宽一档的横向滚动条样式;名称列 `position:sticky;left:0` 固定。
- 表格视图与统计随现行绑定镜像;年度导入按钮=`btn second`,从机禁用态照绑。**节点编辑与导入确认弹窗全部沿用既有 WPF 交互流（命令照调,弹窗浮于 WebView 已实证）,本单零新编辑逻辑。**
- `todo`→B1 同法接管 `progress` 导航键;标题「工程进度」。

## 4. 设置 — `Ui\SettingsLive.razor`（R7 §⑧ 为视觉基准）

- 枚举 `SettingsPage.xaml`：外观（深色主题/深色侧栏 PillToggle）、同步区、AI 区、系统区、诊断/关于等,一律镜像。
- 开关映射（钉死,`IsDarkTheme`/`IsDarkSidebar` 的 setter 即持久化+应用路径）：

```razor
<label class="switch"><input type="checkbox" checked="@Vm.IsDarkTheme"
  @onchange="e => Vm.IsDarkTheme = e.Value is true" /><i></i></label>
```

（`.switch` 样式=R7 控件表 toggle 形态,46×26 全圆,选中强调色;加入 app.css。）
- 密钥类一律「已配置/未配置」chip + 更换按钮走既有命令,**任何输入框不回显密钥**(红线沿用);危险操作按钮=`btn danger`。
- 接管 `settings` 导航键;标题「设置与同步」。**注意**:`ShowPage` 现存 `SettingsViewModel` 分支与占位页逻辑（`_pages["settings"]` 曾是 Placeholder）——locate and adapt,以现行为准记录。

## 5. WPF 抽屉与新建弹窗 —— 本单只做「急救」,全面 Blazor 化移入 B5

理由（记录在案）：抽屉/弹窗是全窗浮层,须能覆盖任意页面;待 B5 六页齐后壳统一为单 BlazorWebView,浮层才适合整体 Blazor 化。本单急救两处（XAML 级,小改）：

1. `DossierDrawer.xaml` 字段表：值为「—」的行隐藏（DataTrigger Value="—" → Collapsed;逐字段行套用,枚举实际字段行数记录）。用户截图里「分类/部位/严重度/提醒/关联节点」满屏横杠即此。
2. 抽屉头部状态若为纯文本,不动;其余不改。

## 6. Gates 与 DoD

树外 ArtifactsPath Debug/Release 双 0;Core/App 全量绿(含互锁);冒烟 +2（`BlazorProgressPage`/`BlazorSettingsPage` 构造,B1 同款);两个提交、不 push、不出包;报告 `docs\验收记录\B4-实施报告.md`(Set-Content -Encoding UTF8):B3-F1 诊断结论(两线索各查到什么)、两页绑定清单、CR-012 映射、决策与偏差;最后一句「已暂停，等待设计方验收」。v2.16 出包推送=设计方验收时。
