# 50 · CR-B3 — 待办管理 + 问题库 in Blazor（本地流程）

> Designer: Fable ｜ 2026-08-14 ｜ Base: local `master` @ `3ebc88a`（v2.13 已发布）｜ Master plan: `设计\47` §1
> **回本地流程**（用户裁定）：在本地 master 上两个提交（①验收归档 本文件 → ②B3 实施），逐文件 add，**不 push**（推送与出包 v2.14 由设计方在验收时做，GitHub/CI 保留为远端门禁）。生产库 `site-windows\data\console.db` 任何工具零接触。
> Method authority: B1/B2 已定型的架构——`Ui\*Live.razor` + `Ui\Blazor*Context.cs` + `Views\Blazor*Page.xaml(.cs)`（Wire 模式）+ `MainViewModel` 页壳替换 + 冒烟测试。照抄 `RecordLive` 的 Exec 封装、订阅/退订、`@onclick:stopPropagation`。
> Visual authority: `设计\R7-定稿-世界B.html` §⑤（待办——**完整基准**）；§⑥（问题库——**已过时**，画的是列表而现实是看板+统计图，见 §3 的处理规则）。
> **Binding-parity rule（B2 已验证的做法，继续）**：现行 `Views\TodoPage.xaml` 与 `Views\IssuesPage.xaml` 是绑定唯一事实源。第一步=枚举其绑定入报告，Razor 只镜像，不发明成员；设计单成员名与源码冲突时以源码为准并记录（B2 已示范）。

## 1. 已核事实

- `TodoRowViewModel`（`TodoViewModel.cs:10`）：`SelectedStatus`（`:126`，setter 即写路径）、静态 `StatusChoices`（`:120`）、`KindMeta`、勾选 `IsChecked`（TwoWay）、`ChecklistSteps` + 每步 `ToggleCommand`（CR-009 分条）。悬停改状态/优先级、批量条、已完成折叠区均在现行 XAML。
- `IssuesPage.xaml` 现行结构：`Columns` → `Cards`（看板）+ `MonthCategoryRows`/`SeverityRows` 两组统计条与图例。
- 导航键 `todo` / `issues`（`MainViewModel.cs:99-100`）；标题走 `ShowPage` 类型 switch。
- 本页无照片，无需 photos.app 虚拟主机。

## 2. 待办管理 — `Ui\TodoLive.razor`（R7 §⑤ 为视觉基准）

结构照 R7 §⑤：筛选行（selectbox 前缀内置）→ 批量条（有勾选时显示）→ 四时间组（组头=节题+计数药丸，逾期组红）→ 行 → 已完成折叠区。行=勾选框+完成圈（逾期红圈）+标题(15.5/500)+辅助行（类型色点+下一步或缺下一步琥珀签）+状态签+优先级+右缘时间列。已完成行划线降灰。

钉死的三个交互模式（其余照 B1/B2 惯例）：

**① 行内下拉双向绑定**（状态/优先级同款；桌面 hover 出下拉的花活不搬——Blazor 里直接常驻紧凑 select，视觉按 selectbox 样式收窄，记录为有意简化）：

```razor
<select class="selectbox rowsel" value="@row.SelectedStatus"
        @onchange="e => row.SelectedStatus = e.Value as string ?? row.SelectedStatus">
    @foreach (var opt in TodoRowViewModel.StatusChoices)
    {
        <option value="@opt" selected="@(opt == row.SelectedStatus)">@opt</option>
    }
</select>
```

setter 即现有写路径，不包 try——错误经宿主既有通道（与 WPF 行为一致）。

**② 勾选框**：

```razor
<input type="checkbox" class="cbx" checked="@row.IsChecked"
       @onchange="e => row.IsChecked = e.Value is true"
       @onclick:stopPropagation="true" />
```

**③ 分条清单**：进度徽标按钮（`qbtn`）→ `Exec(row.ToggleChecklistCommand, row)`；展开块内逐步 `Exec(step.ToggleCommand, step)`，完成步划线（沿 XAML 语义）。

批量条控件（下拉+应用 `softbtn`+清除 `qbtn`）绑现行 `BatchPriorityOptions/SelectedBatchPriority/ApplyBatchCommand/ClearSelectionCommand/CanApplyBatch`。行点击=`OpenCommand`（打开卷宗），内层控件全部 `stopPropagation`。

## 3. 问题库 — `Ui\IssuesLive.razor`（结构以现行 XAML 为准）

R7 §⑥ 过时，**不要照它的列表画**。规则：

1. 结构 1:1 镜像现行 XAML：看板列（`Columns`→`Cards`）+ 统计区（`MonthCategoryRows`/`SeverityRows` + 图例）+ 其余现行绑定（筛选/段选/命令），先枚举后誊写。
2. 视觉全部用既有世界 B 组件语言映射，不发明新样式：看板列容器=`rows` 卡面（列头=节题+计数药丸），卡片=`row`/`rcard` 语汇（标题 15.5/500、类型色点、状态签、右缘天数用 `duecol`），统计条=R7 的 `bar/track` 形态（新增 `.bar/.track` 样式从 `设计\R7-定稿-世界B.html` §③运行概览段搬入 app.css），图例=色点+小字。
3. 拿不准的排布自行落一个最朴素的方案并记录——**设计方将在验收时直接做 CSS 视觉微调**，你的职责是结构与绑定正确、类名服从既有体系。

## 4. 接线与收尾

- `Ui\BlazorTodoContext.cs` / `Ui\BlazorIssuesContext.cs`（B1 Context 同型，各载页 VM）；`Views\BlazorTodoPage` / `BlazorIssuesPage`（Wire 模式）；`MainViewModel`：`todo`/`issues` 键路由到 `BlazorTodoViewModel { Todo = Todo }` / `BlazorIssuesViewModel { Issues = Issues }`（locate and adapt，B1 :587 同法），`ShowPage` 加两行标题（「待办管理」/「问题库」），旧 DataTemplate 保留（B5 拆）。
- `app.css` 增量：从 R7 §⑤ 搬 `cbx/batch/rowsel` 相关样式、从 §③ 搬 `bar/track/kv`；复用既有 `row/chip/duecol/sechead/selectbox`。
- 冒烟：`XamlRenderSmokeTests` 加 `BlazorTodoPage`/`BlazorIssuesPage` 构造冒烟（B1 同款，空 DataContext + SITE_WINDOWS_DB 指空路径）。

## 5. Gates 与 DoD

树外 ArtifactsPath Debug/Release 双 0；Core/App 全量绿（互锁在本地必跑）；两个提交、逐文件 add、不 push、不出包；报告 `docs\验收记录\B3-实施报告.md`（Set-Content -Encoding UTF8）：两页绑定清单、三个钉死模式的落地、问题库映射决策、门禁数字；最后一句「已暂停，等待设计方验收」。v2.14 出包与推送=设计方验收时执行。
