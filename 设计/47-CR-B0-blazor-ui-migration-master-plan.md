# 47 · Blazor UI migration — master plan (B-series) + CR-B0 task order

> Designer: Fable ｜ 2026-08-14 ｜ Base: `site-windows-r2` @ `f9b58b0` (v2.11, schema 2.3, A6 accepted)
> Decision record: after CR-070 (`work\CR070-spike\`) the user eyeballed SpikeB.exe against the WPF build and ruled **GO**. UI layer migrates to **Blazor Hybrid** (existing WPF shell hosts `BlazorWebView`/WebView2; UI authored in Razor + HTML/CSS; one language, in-process, no JS bridge). Visual authority: `site-windows\设计\R7-定稿-世界B.html` (World-B design system; its `:root` tokens are the only source of style values).
> Relationship to the A-series: A-series (architecture convergence, schema 2.3, authority-end operations) is untouched and takes precedence on any conflict. B-series changes the **App presentation layer only** — zero Core, zero schema, zero sync, zero shell-lifecycle changes.

---

## 1. Master plan — six CRs, one at a time, each individually accepted

| CR | Scope | Ships |
|---|---|---|
| **B0**（本单） | Foundation: App csproj → Razor SDK, WebView package, wwwroot + R7 app.css, one read-only Blazor 工作台 preview page behind a new nav entry `工作台·预览` | no version bump |
| B1 | 工作台 for real: service bridge (IWriteHost/命令接线), ring-complete/postpone/row→dossier interactions, replaces WPF workbench; Source Han Sans SC embedding (400/500/700) | v2.12 |
| B2 | 记录 page (list + 月历) in Blazor | v2.13 |
| B3 | 待办管理 + 问题库 | v2.14 |
| B4 | 工程进度（横道）+ 设置 + 新建弹窗/卷宗抽屉 Blazor 化 | v2.15 |
| B5 | Remove superseded WPF pages/styles, dark theme + dark sidebar derived from tokens, final sweep | v3.0 |

Discipline per CR (inherited from `设计\16` + A-series practice): one CR at a time; per-file `git add`; no push; first commit of B0 is a standalone **验收归档** commit that collects this file; gates green before报验; stop-and-ask on any semantic fork. **Production zero-touch now means: never open `D:\CCSwitch\claude\site-windows\data\console.db` with any tool** (A4-1 moved the live DB there; the legacy `site-console\` path is retired). The App itself reading its own live DB at runtime is normal operation, not a violation.

## 2. Verified facts (measured on this machine, 2026-08-14; CR-070 evidence)

- Package pin: `Microsoft.AspNetCore.Components.WebView.Wpf` **10.0.90** (spike-resolved; do not float).
- App TFM `net10.0-windows10.0.18362.0` already ≥ 17763 — the spike's `WebView2CompositionControl` crash on bare `net10.0-windows` does **not** apply to the App project. Do not change the TFM.
- Schema **2.3**; `canonical_type` exists (`DAILY_REMINDER/SITE_FACT/SITE_ISSUE/WORK_TASK/WORK_NOTE`), legacy `ItemType` (`issue/task/note`) still populated — B0 preview keeps legacy fields (proven in spike); the B1 order will rule on canonical_type adoption against the A3 contract docs.
- `DueAt` observed format: date-only `2026-06-25`.
- Nav wiring: `MainViewModel.cs:96-105` builds groups via `BuildGroup(label, (key,title,iconKey)…)`; `_pages` dict (`:109-113`) maps nav key → page VM; `MainWindow.xaml:11-34` maps VM type → view via `DataTemplate`.
- DB path: `AppEnvironment.DatabasePath` resolves `--db`/env/default (`DatabasePathPolicy.DefaultDatabasePath = D:\CCSwitch\claude\site-windows\data\console.db`).
- A6 already applied `TextOptions … Display/ClearType/UseLayoutRounding` and the shadow-sibling pattern on drawer/toast — do not touch those.
- SDK 10 `dotnet new sln` emits `.slnx` — irrelevant here: **B0 adds no new project** (Razor components live inside `SiteWindows.App`), `SiteWindows.sln` is not edited.

## 3. CR-B0 — execution model

Transcribe, don't design. Stop only when: ① NuGet cannot restore `10.0.90`; ② a named file/symbol/line mismatches this order; ③ a decision is missing. Everything else — decide, record in the report.

One block, **two commits**: ①`验收归档`（本文件, per-file add）→ ②B0 implementation. No pushes, no amends.

### B0-1 `src\SiteWindows.App\SiteWindows.App.csproj`

Line 1: `<Project Sdk="Microsoft.NET.Sdk">` → `<Project Sdk="Microsoft.NET.Sdk.Razor">`.
In the existing `PackageReference` ItemGroup add:

```xml
    <PackageReference Include="Microsoft.AspNetCore.Components.WebView.Wpf" Version="10.0.90" />
```

Nothing else in the csproj changes.

### B0-2 `src\SiteWindows.App\wwwroot\index.html`（新文件）

```html
<!DOCTYPE html>
<html lang="zh-CN">
<head>
    <meta charset="utf-8"/>
    <meta name="viewport" content="width=device-width, initial-scale=1.0"/>
    <base href="/"/>
    <link href="css/app.css" rel="stylesheet"/>
</head>
<body>
    <div id="app">正在载入…</div>
    <script src="_framework/blazor.webview.js"></script>
</body>
</html>
```

### B0-3 `src\SiteWindows.App\wwwroot\css\app.css`（新文件，R7 令牌与工作台样式，逐字）

```css
/* R7 世界B tokens — 唯一取值来源：site-windows\设计\R7-定稿-世界B.html */
:root{
  --canvas:#F3F6FB; --side:#E9EEF7; --panel:#FFFFFF; --panel-hover:#FAFCFF;
  --hair:rgba(30,60,110,.07); --hair2:rgba(30,60,110,.10); --hair3:rgba(30,60,110,.14);
  --ink:#1B1E24; --ink2:#434852; --ink3:#7C8798; --ink4:#93A0B4;
  --accent:#2564CF; --accent-hover:#1D55B4; --accent-soft:rgba(37,100,207,.10);
  --accent-soft-hover:rgba(37,100,207,.16); --on-accent:#FFFFFF;
  --crit:#D64550; --crit-bg:rgba(214,69,80,.11);
  --warn:#C07C10; --warn-ink:#B0730F; --warn-bg:rgba(192,124,16,.12);
  --good:#1E9E54; --good-bg:rgba(30,158,84,.12);
  --neutral:#8A97AB; --track:#E4EAF3;
  --r-ctl:10px; --r-row:12px; --r-card:14px; --r-pill:999px;
  --sh-row:0 1px 3px rgba(30,60,110,.08);
  --sh-card:0 1px 4px rgba(30,60,110,.08);
  --sh-pop:0 12px 40px rgba(30,60,110,.20);
}
*{box-sizing:border-box;margin:0;padding:0}
html,body,#app{height:100%}
body{font-family:"Source Han Sans SC","Noto Sans CJK SC","Segoe UI Variable Text","Segoe UI","Microsoft YaHei UI",sans-serif;
  font-size:15.5px;line-height:1.6;color:var(--ink);background:var(--canvas);font-feature-settings:"tnum"}
.page{height:100%;overflow-y:auto;padding:10px 32px 40px}
.page::-webkit-scrollbar{width:10px}
.page::-webkit-scrollbar-thumb{background:rgba(30,60,110,.22);border-radius:5px;border:2px solid var(--canvas)}
.page::-webkit-scrollbar-thumb:hover{background:rgba(30,60,110,.38)}
.tiles{display:grid;grid-template-columns:repeat(4,1fr);gap:16px;margin-top:14px}
.tile{background:var(--panel);border-radius:var(--r-card);padding:18px 20px 16px;box-shadow:var(--sh-card)}
.tile .lab{display:flex;align-items:center;gap:8px;font-size:13.5px;color:var(--ink3)}
.tile .lab i{width:7px;height:7px;border-radius:4px;flex:none}
.tile .num{font-size:30px;font-weight:700;line-height:1.25;margin-top:8px}
.tile .num.crit{color:var(--crit)}
.tile .num small{font-size:16px;font-weight:500;color:var(--ink3)}
.tile .foot{font-size:12.5px;margin-top:2px;color:var(--ink4)}
.sechead{display:flex;align-items:baseline;gap:10px;margin:32px 2px 12px}
.sechead h4{font-size:16px;font-weight:700}
.sechead .cnt{font-size:12px;border-radius:var(--r-pill);padding:2px 9px;background:rgba(30,60,110,.08);color:#5B6472}
.sechead .cnt.crit{background:var(--crit);color:#fff}
.sechead .hint{margin-left:auto;font-size:12.5px;color:var(--ink4)}
.row{display:flex;align-items:center;gap:14px;padding:0 20px;min-height:54px;background:var(--panel);
  border-radius:var(--r-row);box-shadow:var(--sh-row)}
.row + .row{margin-top:10px}
.row:hover{background:var(--panel-hover)}
.ring{width:22px;height:22px;border-radius:50%;border:2px solid #B9C4D6;flex:none}
.ring.crit{border-color:var(--crit)} .ring.warn{border-color:var(--warn)}
.row .body{min-width:0;flex:1;padding:9px 0}
.row .t{font-size:15.5px;font-weight:500;line-height:1.5;white-space:nowrap;overflow:hidden;text-overflow:ellipsis}
.row .m{font-size:12.5px;margin-top:1px;display:flex;gap:8px;align-items:center;color:var(--ink4)}
.kind{display:inline-flex;align-items:center;gap:6px}
.kind i{width:6px;height:6px;border-radius:3px}
.kind i.crit{background:var(--crit)} .kind i.acc{background:var(--accent)}
.chip{height:24px;display:inline-flex;align-items:center;font-size:12.5px;font-weight:500;
  border-radius:var(--r-pill);padding:0 12px;flex:none;background:var(--warn-bg);color:var(--warn-ink)}
.soft{height:34px;padding:0 16px;border-radius:9px;display:inline-flex;align-items:center;
  font-size:13.5px;font-weight:500;flex:none;background:var(--accent-soft);color:var(--accent)}
.duecol{width:110px;flex:none;text-align:right;line-height:1.4}
.duecol b{display:block;font-size:13.5px;font-weight:600;color:var(--ink2)}
.duecol b.crit{color:var(--crit)} .duecol b.warn{color:var(--warn)}
.duecol span{display:block;font-size:12px;color:var(--ink4)}
.loading{padding:60px;text-align:center;color:var(--ink4);font-size:14px}
.preview-note{margin-top:10px;font-size:12.5px;color:var(--ink4)}
```

（B0 用系统字体栈回退；思源黑体内嵌是 B1 条目。）

### B0-4 `src\SiteWindows.App\_Imports.razor`（新文件）

```razor
@using Microsoft.AspNetCore.Components
@using Microsoft.AspNetCore.Components.Web
```

### B0-5 `src\SiteWindows.App\Ui\WorkbenchPreview.razor`（新文件）

Port of the proven spike page (`work\CR070-spike\SpikeB\WorkbenchPage.razor`) with three changes only: ① root element is `<div class="page">` (content area only — the WPF window keeps sidebar/topbar in B0); ② data loads via `PreviewData` (B0-6) against the app's resolved DB path; ③ a one-line note marks it read-only. Copy the spike file, apply:

- wrap everything previously inside `.content` in `<div class="page">…</div>`, delete the `.shell/.side/.main/.topbar` markup entirely;
- `@inject PreviewData Data` and `@using SiteWindows.App.Ui` adjustments per B0-6 namespace;
- keep the spike's grouping code verbatim (including its recorded simplifications: `DateTime.Now.Date`, legacy `ItemType`, `DateTime.TryParse(DueAt)`);
- add as the first child of `.page`:

```html
<div class="preview-note">只读预览 · 世界B（B0）——操作按钮在 B1 接线,此页暂不可写</div>
```

- delete the spike's 待补全 `确认入账` soft button (`<span class="soft">确认入账</span>`) — B0 must not render dead controls; the amber chip stays.

### B0-6 `src\SiteWindows.App\Ui\PreviewData.cs`（新文件）

```csharp
using SiteWindows.Core;
using SiteWindows.Core.Models;
using SiteWindows.App.Services;

namespace SiteWindows.App.Ui;

/// <summary>B0 只读预览数据源：对 App 已解析的库路径开只读查询（与主界面并行读,零写入）。</summary>
public sealed class PreviewData
{
    public async Task<IReadOnlyList<SiteItem>> LoadAsync()
    {
        var path = AppEnvironment.DatabasePath;
        if (string.IsNullOrWhiteSpace(path)) return [];
        var query = new SiteWindowsCoreFactory().OpenReadOnly(path);
        return await query.GetAllAsync();
    }
}
```

（若 `AppEnvironment.DatabasePath` 属性名不同,按实名改并记录;语义=App 当前实际使用的库路径。）

### B0-7 `src\SiteWindows.App\Views\BlazorPreviewPage.xaml`（新文件）

```xml
<UserControl x:Class="SiteWindows.App.Views.BlazorPreviewPage"
             xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
             xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
             xmlns:blazor="clr-namespace:Microsoft.AspNetCore.Components.WebView.Wpf;assembly=Microsoft.AspNetCore.Components.WebView.Wpf"
             xmlns:ui="clr-namespace:SiteWindows.App.Ui">
    <blazor:BlazorWebView HostPage="wwwroot\index.html" Services="{StaticResource previewServices}">
        <blazor:BlazorWebView.RootComponents>
            <blazor:RootComponent Selector="#app" ComponentType="{x:Type ui:WorkbenchPreview}"/>
        </blazor:BlazorWebView.RootComponents>
    </blazor:BlazorWebView>
</UserControl>
```

### B0-8 `src\SiteWindows.App\Views\BlazorPreviewPage.xaml.cs`（新文件）

```csharp
using System.Windows.Controls;
using Microsoft.Extensions.DependencyInjection;
using SiteWindows.App.Ui;

namespace SiteWindows.App.Views;

public partial class BlazorPreviewPage : UserControl
{
    public BlazorPreviewPage()
    {
        var services = new ServiceCollection();
        services.AddWpfBlazorWebView();
        services.AddSingleton(new PreviewData());
        Resources.Add("previewServices", services.BuildServiceProvider());
        InitializeComponent();
    }
}
```

### B0-9 `src\SiteWindows.App\ViewModels\MainViewModel.cs` — nav entry + page registration

`:103-105` SystemNav block gains a third tuple **before** settings:

```csharp
        SystemNav = BuildGroup("系统",
            ("conflicts", "同步冲突", "IconIssue"),
            ("blazorpreview", "工作台·预览", "IconHome"),
            ("settings", "设置与同步", "IconSettings"));
```

`_pages` dict (`:109-113`) gains:

```csharp
            ["blazorpreview"] = new BlazorPreviewViewModel(),
```

New VM — append to the file where the small page VMs live (next to `PlaceholderPageViewModel`):

```csharp
/// <summary>B0：Blazor 只读预览页占位 VM（视图自管数据,VM 仅作导航路由标记）。</summary>
public sealed class BlazorPreviewViewModel
{
}
```

Check how `PageTitle` resolves for nav keys (follow how `progress`/`settings` placeholder pages surface their title); wire `工作台·预览` the same way — if titles come from the nav item automatically, nothing to do; if from the VM, give the VM a `Title = "工作台·预览"` matching the existing pattern. Record which it was.

### B0-10 `src\SiteWindows.App\MainWindow.xaml` — DataTemplate

In the `Window.Resources` VM→页 block (`:11-34` region) add:

```xml
        <DataTemplate DataType="{x:Type vm:BlazorPreviewViewModel}">
            <views:BlazorPreviewPage/>
        </DataTemplate>
```

## 4. Gates (B0)

1. Fresh Debug + Release build of `SiteWindows.sln`, **0 warning / 0 error**, out-of-repo `-p:ArtifactsPath`.
2. Full Core + App suites green（树外产物）。Contract scans must stay green — if the color-literal scan flags `wwwroot\css\app.css`, add a **path-scoped exemption for `wwwroot\**`** with a comment naming R7 as its token authority (record it); do not weaken the XAML rules.
3. Publish smoke（不发布不装机,仅证明单文件自包含仍能出包）: `dotnet publish src\SiteWindows.App\SiteWindows.App.csproj -c Release -r win-x64 --self-contained -p:PublishSingleFile=true` with out-of-repo artifacts — must succeed; delete the output after recording its size. WebView2Loader 与单文件抽取由 `IncludeNativeLibrariesForSelfExtract=true` 兜底,若 publish 失败即停点②。
4. 渲染冒烟：现有 XamlRenderSmokeTests 全绿。为 B0 加一条最小断言——`BlazorPreviewPage` 能实例化且无绑定错误（WebView2 在无桌面环境可能无法完成内容加载,**断言只到控件构造与模板应用,不断言网页内容**;记录该边界）。
5. `git diff-tree --check` clean ×2 commits；报告 `docs\验收记录\B0-实施报告.md`（沿用 A 系列编码坑规避:该目录写中文 md 用 `Set-Content -Encoding UTF8`）。
6. Live DB untouched by tooling; the only runtime reader added is `OpenReadOnly` inside the app process.

## 5. Definition of done

两个提交（验收归档 + B0 实施）；门禁 1-6 全绿；报告含:决策记录、`PageTitle` 接线方式、publish 包体积、无桌面环境边界说明;最后一句「已暂停，等待设计方验收」。用户届时启动应用,在「系统」组看到「工作台·预览」,点开即世界 B 只读工作台(真数据)。B0 验收通过后我出 B1 单(服务桥接+交互接线+字体内嵌+替换旧工作台)。
