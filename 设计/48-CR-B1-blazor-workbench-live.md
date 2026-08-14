# 48 · CR-B1 — Blazor workbench goes live (write path wired, fonts embedded, replaces WPF page)

> Designer: Fable ｜ 2026-08-14 ｜ Base: `cdae6d1` (B0 accepted) ｜ Master plan: `设计\47` §1
> B1 turns the read-only preview into the real 今日工作台: the Blazor page binds the **live `WorkbenchViewModel`**, executes its four existing commands, embeds Source Han Sans, and takes over the `workbench` nav key. Ships **v2.12**.

## 0. Execution model

Transcribe where code is given; where this order says "locate and adapt", find the real line, adapt minimally, record in the report. Stop only on: ① named symbol/file mismatch; ② missing ruling; ③ the airspace precondition below failing. Two commits: ①验收归档（本文件）→ ②B1 实施。No push/amend. Live DB (`site-windows\data\console.db`) untouched by tooling.

**Precondition (must be recorded in the report before coding):** the user has confirmed on the B0 build that WPF overlays render **above** the Blazor page (the toast/drawer airspace check the designer asked for). If the user reports overlays hidden behind the web view — stop, case ③.

## 1. Verified facts

- `WorkbenchViewModel(IWriteHost host, Action<ItemCardViewModel> openDossier)` — `WorkbenchViewModel.cs:141`.
- Commands (all existing, reuse as-is): `OpenCommand :266`（分派 ReminderItemViewModel/CompletionItemViewModel → `_openDossier(.Card)`）, `PostponeCommand :273`（AppInteraction.ShowPostponeItem）, `CompleteCommand :279`（checklist guard → OpenDossierWithChecklistGuardAsync，否则 ShowCloseItem）, `ConfirmCommand :289`（ShowCompleteItem）。
- Data surface: `StatTiles`（Label/NumberText/FootText/IsCrit/CapBrush）、`ReminderGroups`（Title/IsLateGroup/Items→ReminderItemViewModel: Title/IsLate/IsDueToday/DueMainText/DueSubText/`Card.TypeLabel`/`Card.IsIssue`）、`CompletionQueue`（Title/TypeLabel/MissingText/SuggestionSourceLabel/SuggestText）、`HasReminders`。All `ObservableCollection`/INPC。
- `MainViewModel` exposes `public WorkbenchViewModel? Workbench { get; private set; }` (`:184`); nav key `workbench`; page title via `ShowPage` type switch (B0 report).
- Fonts: `https://github.com/adobe-fonts/source-han-sans/releases/download/2.004R/SourceHanSansCN.zip`（47.8 MB，含 `SourceHanSansCN-Regular.otf` / `-Medium.otf` / `-Bold.otf`；URL 已由设计方核实存在）。
- BlazorWebView 组件运行在 WPF UI 线程——直接 `ICommand.Execute` 即可，无跨线程问题。

## 2. Changes

### B1-1 Fonts（下载失败不算停点：记录后跳过，字体成为 B1-F 跟进项）

```powershell
Invoke-WebRequest -Uri "https://github.com/adobe-fonts/source-han-sans/releases/download/2.004R/SourceHanSansCN.zip" -OutFile "$env:TEMP\shs-cn.zip"
Expand-Archive "$env:TEMP\shs-cn.zip" "$env:TEMP\shs-cn"
# 从解压结果中找出并复制这三个文件（子目录层级以实际为准）：
#   SourceHanSansCN-Regular.otf / SourceHanSansCN-Medium.otf / SourceHanSansCN-Bold.otf
# → src\SiteWindows.App\wwwroot\fonts\
```

`app.css` 头部（`:root` 之前）加：

```css
@font-face{font-family:"Source Han Sans SC";font-weight:400;src:url("../fonts/SourceHanSansCN-Regular.otf") format("opentype")}
@font-face{font-family:"Source Han Sans SC";font-weight:500;src:url("../fonts/SourceHanSansCN-Medium.otf") format("opentype")}
@font-face{font-family:"Source Han Sans SC";font-weight:700;src:url("../fonts/SourceHanSansCN-Bold.otf") format("opentype")}
```

（css 字体栈本就以 "Source Han Sans SC" 开头，无需改。）

### B1-2 `app.css` 追加行内交互样式（逐字，加在文件末尾）

```css
.row{cursor:pointer}
.acts{display:none;gap:6px;flex:none}
.row:hover .acts,.row:focus-within .acts{display:inline-flex}
.qbtn{height:32px;padding:0 13px;border-radius:9px;background:var(--panel);color:var(--ink2);
  border:1px solid var(--hair3);font-size:13px;display:inline-flex;align-items:center;cursor:pointer}
.qbtn:hover{background:#F5F8FC}
.ringbtn{width:40px;height:40px;display:grid;place-items:center;background:none;border:0;cursor:pointer;flex:none;padding:0;margin-left:-9px}
.ring.done{background:var(--good);border-color:var(--good);position:relative}
.ring.done::after{content:"";position:absolute;inset:0;
  background:url("data:image/svg+xml,%3Csvg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 16 16'%3E%3Cpath d='M3.6 8.7l2.9 2.9 5.9-6.6' fill='none' stroke='white' stroke-width='2.6' stroke-linecap='round' stroke-linejoin='round'/%3E%3C/svg%3E") center/68% no-repeat}
.row.dim .t{color:var(--ink3);font-weight:400;text-decoration:line-through;text-decoration-color:#B9C4D6}
.softbtn{height:34px;padding:0 16px;border-radius:9px;border:0;cursor:pointer;
  font:inherit;font-size:13.5px;font-weight:500;flex:none;background:var(--accent-soft);color:var(--accent)}
.softbtn:hover{background:var(--accent-soft-hover)}
```

### B1-3 `src\SiteWindows.App\Ui\WorkbenchLive.razor`（新文件，全文）

```razor
@using SiteWindows.App.ViewModels
@using System.Collections.Specialized
@using System.ComponentModel
@implements IDisposable

<div class="page">
  @if (Vm is null)
  {
    <div class="loading">正在载入工作台…</div>
  }
  else
  {
    <div class="tiles">
      @foreach (var tile in Vm.StatTiles)
      {
        <div class="tile">
          <div class="lab"><i style="background:@TileCap(tile.Label)"></i>@tile.Label</div>
          <div class="num @(tile.IsCrit ? "crit" : null)">@tile.NumberText</div>
          <div class="foot">@tile.FootText</div>
        </div>
      }
    </div>

    @foreach (var group in Vm.ReminderGroups)
    {
      <div class="sechead"><h4>@group.Title</h4><span class="cnt @(group.IsLateGroup ? "crit" : null)">@group.Count</span>
        <span class="hint">行点开卷宗 · 悬停出操作</span></div>
      @foreach (var item in group.Items)
      {
        <div class="row" @onclick="() => Vm.OpenCommand.Execute(item)">
          <button class="ringbtn" title="完成"
                  @onclick="() => Vm.CompleteCommand.Execute(item)" @onclick:stopPropagation="true">
            <span class="ring @(item.IsLate ? "crit" : item.IsDueToday ? "warn" : null)"></span>
          </button>
          <span class="body">
            <span class="t">@item.Title</span>
            <span class="m"><span class="kind"><i class="@(item.Card.IsIssue ? "crit" : "acc")"></i>@item.Card.TypeLabel</span></span>
          </span>
          <span class="acts">
            <button class="qbtn" @onclick="() => Vm.PostponeCommand.Execute(item)" @onclick:stopPropagation="true">推迟</button>
          </span>
          <span class="duecol">
            <b class="@(item.IsLate ? "crit" : item.IsDueToday ? "warn" : null)">@item.DueMainText</b>
            @if (!string.IsNullOrEmpty(item.DueSubText)) { <span>@item.DueSubText</span> }
          </span>
        </div>
      }
    }

    @if (Vm.CompletionQueue.Count > 0)
    {
      <div class="sechead"><h4>待补全</h4><span class="cnt">@Vm.CompletionQueue.Count</span>
        <span class="hint">缺字段,补完才好推进</span></div>
      @foreach (var item in Vm.CompletionQueue)
      {
        <div class="row" @onclick="() => Vm.OpenCommand.Execute(item)">
          <span class="body">
            <span class="t">@item.Title</span>
            <span class="m">
              <span class="kind"><i class="@(item.TypeLabel == "问题" ? "crit" : "acc")"></i>@item.TypeLabel</span>
              @if (!string.IsNullOrEmpty(item.SuggestText))
              {
                <span>·</span><span>@item.SuggestionSourceLabel</span><span>@item.SuggestText</span>
              }
            </span>
          </span>
          <span class="chip">@item.MissingText</span>
          <button class="softbtn" @onclick="() => Vm.ConfirmCommand.Execute(item)" @onclick:stopPropagation="true">确认入账</button>
        </div>
      }
    }
  }
</div>

@code {
    [Inject] public BlazorWorkbenchContext Context { get; set; } = default!;
    private WorkbenchViewModel? Vm => Context.Workbench;
    private readonly List<INotifyCollectionChanged> _hooked = [];

    protected override void OnInitialized()
    {
        if (Vm is null) return;
        ((INotifyPropertyChanged)Vm).PropertyChanged += OnVmChanged;
        Hook(Vm.StatTiles); Hook(Vm.ReminderGroups); Hook(Vm.CompletionQueue);
    }

    private void Hook(INotifyCollectionChanged c) { c.CollectionChanged += OnCollectionChanged; _hooked.Add(c); }
    private void OnVmChanged(object? s, PropertyChangedEventArgs e) => _ = InvokeAsync(StateHasChanged);
    private void OnCollectionChanged(object? s, NotifyCollectionChangedEventArgs e) => _ = InvokeAsync(StateHasChanged);

    private static string TileCap(string label) => label switch
    {
        "已逾期" => "#D64550",
        "今天到期" => "#C07C10",
        "在办事项" => "#2564CF",
        _ => "#1E9E54",
    };

    public void Dispose()
    {
        if (Vm is not null) ((INotifyPropertyChanged)Vm).PropertyChanged -= OnVmChanged;
        foreach (var c in _hooked) c.CollectionChanged -= OnCollectionChanged;
    }
}
```

（`TileCap` 用标签映射色帽而非 `CapBrush`——WPF Brush 进不了 CSS，记录为已知偏差；色值即 R7 令牌。）

### B1-4 `src\SiteWindows.App\Ui\BlazorWorkbenchContext.cs`（新文件）

```csharp
using SiteWindows.App.ViewModels;

namespace SiteWindows.App.Ui;

/// <summary>B1：把主窗创建的活 WorkbenchViewModel 交给 Blazor 组件（同进程直引，无桥）。</summary>
public sealed class BlazorWorkbenchContext
{
    public WorkbenchViewModel? Workbench { get; set; }
}
```

### B1-5 `src\SiteWindows.App\ViewModels\` — 页 VM

`BlazorPreviewViewModel` 改名为 `BlazorWorkbenchViewModel`，加一个成员：

```csharp
/// <summary>B1：Blazor 工作台页路由标记，携带活 VM 供视图注入。</summary>
public sealed class BlazorWorkbenchViewModel
{
    public required WorkbenchViewModel Workbench { get; init; }
}
```

### B1-6 `src\SiteWindows.App\Views\BlazorWorkbenchPage.xaml` + `.cs`（改造自 B0 预览页，重命名文件）

XAML：与 B0 版相同结构，但 **不用 StaticResource**，`BlazorWebView` 命名 `WebView` 且不含 `Services`/`RootComponents` 属性设置（全部转入代码）：

```xml
<UserControl x:Class="SiteWindows.App.Views.BlazorWorkbenchPage"
             xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
             xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
             xmlns:blazor="clr-namespace:Microsoft.AspNetCore.Components.WebView.Wpf;assembly=Microsoft.AspNetCore.Components.WebView.Wpf">
    <blazor:BlazorWebView x:Name="WebView" HostPage="wwwroot\index.html"/>
</UserControl>
```

代码：DataContext 到位后再建服务并挂根组件（避免 Services 先于 VM 可用）：

```csharp
using System.Windows.Controls;
using Microsoft.AspNetCore.Components.WebView.Wpf;
using Microsoft.Extensions.DependencyInjection;
using SiteWindows.App.Ui;
using SiteWindows.App.ViewModels;

namespace SiteWindows.App.Views;

public partial class BlazorWorkbenchPage : UserControl
{
    private bool _wired;

    public BlazorWorkbenchPage()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => Wire();
        Wire();
    }

    private void Wire()
    {
        if (_wired || DataContext is not BlazorWorkbenchViewModel vm) return;
        _wired = true;
        var services = new ServiceCollection();
        services.AddWpfBlazorWebView();
        services.AddSingleton(new BlazorWorkbenchContext { Workbench = vm.Workbench });
        WebView.Services = services.BuildServiceProvider();
        WebView.RootComponents.Add(new RootComponent("#app", typeof(WorkbenchLive), null));
    }
}
```

（若 `RootComponent` 构造签名不同，按包 10.0.90 的实际 API 适配并记录——组件类型与选择器 `#app` 的语义不变。）

### B1-7 `MainViewModel` — 接管 workbench 导航键，撤下预览入口

1. **locate and adapt**：找到 `Workbench = new WorkbenchViewModel(...)` 的赋值处与 `_pages["workbench"]` 的注册处（若 `_pages` 中 workbench 直接放 `Workbench` 实例，或经 `ShowPage` 直取属性——以实际为准），改为路由到 `new BlazorWorkbenchViewModel { Workbench = Workbench }`。原 `WorkbenchViewModel` 实例的创建、`LoadAsync` 驱动、`IWriteHost` 刷新循环**一律不动**——只换"页面壳"。记录实际改动行。
2. `ShowPage` 标题 switch：`BlazorPreviewViewModel => "工作台·预览"` 整行替换为 `BlazorWorkbenchViewModel => "今日工作台"`。
3. 删除 B0 预览三件：SystemNav 的 `("blazorpreview", …)` 元组、`_pages["blazorpreview"]` 行、`BlazorPreviewViewModel` 类。
4. `MainWindow.xaml`：B0 的 `BlazorPreviewViewModel` DataTemplate 改为 `BlazorWorkbenchViewModel` → `views:BlazorWorkbenchPage`；原 `WorkbenchViewModel` → `views:WorkbenchPage` 的 DataTemplate **保留**（B5 才拆）。

### B1-8 删除 B0 预览实现文件

删除 `Ui\WorkbenchPreview.razor`、`Ui\PreviewData.cs`、`Views\BlazorPreviewPage.xaml(.cs)`；`XamlRenderSmokeTests` 中 B0 冒烟改为构造 `BlazorWorkbenchPage`（DataContext 给一个以测试假 `IWriteHost` 构造的 `WorkbenchViewModel` 包进 `BlazorWorkbenchViewModel`——测试项目已有假宿主则复用，没有则 DataContext 留空只断言构造不炸，记录选择）。

## 3. Gates

1. 树外 ArtifactsPath：Debug/Release 双 0；Core/App 全量绿。
2. Publish 冒烟（同 B0 §4.3 参数）成功。
3. **出包 v2.12**：publish 产物 → `发布\工程管理-v2.12-<日期>.exe`，SHA256 + 体积记录；README 发布块更新；v2.11 移入 `发布\历史版本\` 并补说明行。无 schema 变更，不需迁移证明。装机到权威端笔记本由用户按 A5 惯例执行，不在本单内。
4. 报告 `docs\验收记录\B1-实施报告.md`（Set-Content -Encoding UTF8）：决策与偏差记录（TileCap 映射、RootComponent API、_pages 实际接线、字体是否成功内嵌+三 otf 的 SHA256）、门禁数字、包指纹；给用户的目验清单：工作台页=世界B、四个操作（行点开卷宗/圈点完成弹闭环/悬停推迟/确认入账）全部走通且弹窗浮在页面之上、中文字重清晰（Medium/Bold 为真字重）、其余五页照旧。
5. 最后一句「已暂停，等待设计方验收」。

## 4. Definition of done

两个提交；B0 预览入口消失、workbench 导航键直接进世界B活页；四命令接通既有写路径（零新业务逻辑）；字体内嵌或记录为 B1-F；v2.12 出包;门禁全绿。
