# 49 · CR-B2 — Record page (记录) in Blazor + single-exe packaging fix (B1-F1) + photo serving

> Designer: Fable ｜ 2026-08-14 ｜ Base: `master` @ `d2d2851` (B1 accepted) ｜ Master plan: `设计\47` §1
> **First cloud CR.** You work on GitHub (`cheng-er/site-windows-r2`, private): branch `b2/record-page` off `master`, implementation commits on the branch, **one PR to master, never push master directly**. Your report goes to `docs\验收记录\B2-实施报告.md` (in the branch) AND the PR description. CI (`.github/workflows/ci.yml`, already on master) must be green on the PR. Packaging v2.13 is done by the designer locally at acceptance — **not in this PR** (`发布\` is untracked).
> Visual authority: `设计\R7-定稿-世界B.html` **§④ 记录** (now in this repo — open it, that page section is the target). Method authority: B1's `WorkbenchLive.razor` / `BlazorWorkbenchPage` pattern — B2 clones the same architecture for the `stream` nav key.

## 0. Execution model

Same as B1: transcribe where code is given; "locate and adapt" = find the real member, adapt minimally, record. Stop only on named-symbol mismatch with no obvious adaptation, or a missing ruling. Live DB is not on GitHub and not your concern; **never** add any database, credential, or `发布\` binary to the repo.

**Binding-parity rule (this CR's spine):** the current `Views\TimeStreamPage.xaml` is the source of truth for every member you bind. Step 1 of implementation = enumerate its bindings (filters, seg switch, sections, card fields, calendar cells, commands) into your report; the Razor page mirrors those members exactly. Invent nothing; if a member the R7 design needs is missing from the VM, render that fragment statically-degraded and record it (do not extend the VM in this CR).

## 1. Verified facts

- B1 pattern files to clone from: `Ui\WorkbenchLive.razor`（INPC/CollectionChanged→`InvokeAsync(StateHasChanged)`、`Dispose` 退订、`@onclick:stopPropagation`）、`Views\BlazorWorkbenchPage.xaml(.cs)`（`Wire()` on DataContextChanged → ServiceCollection → `WebView.Services` → `RootComponents.Add(new RootComponent { Selector = "#app", ComponentType = … })`）、`MainViewModel` 页壳替换（B1 在 `:587` 的做法）。
- `TimeStreamViewModel` surface (from the XAML, re-verify per parity rule): `IsCalendarMode`/`IsListMode`（TwoWay）、`SummaryText`、`ErrorText`、filters `TypeOptions/TypeFilter`、`CategoryOptions/CategoryFilter`、`AreaOptions/AreaFilter`、`TagOptions/TagFilter`、`SearchText`（PropertyChanged 即时）、`Sections`（节：`Header/CountText/HasDailyLog/IsDailyLogExpanded/DailyLogText/Items`）、`ToggleDailyLogCommand`（参数=节）、`Calendar`（`MonthTitle/Cells/PrevMonthCommand/TodayCommand/NextMonthCommand`；格：`DayNumberText/IsInMonth/IsToday/IsSelected/MarksText/SelectCommand`）、`ScrollTargetRequested` 事件 + `ScrollTargetDay`。
- Card items are `ItemCardViewModel`: `Text/NextActionText/NextActionIsWarning/Photos/HasPhotos/TypeLabel/IsSiteIssue/CategoryText/RemindText/StatusText(+dot)/NeedsCompletion/SourceText/IsNote/PromoteCommand/RingCommand/IsClosable/IsClosed/OpenCommand`（以现行 XAML 与源码为准）。
- Photos: `PhotoViewModel(string storedPath)` → `FullPath = AppEnvironment.ResolvePhotoPath(storedPath)`、`Exists`（`ItemCardViewModel.cs:12-54`）。缩略 240 宽由 WPF 解码——Blazor 侧改由浏览器渲染原文件，见 §3。
- CI already on master; `dotnet build -warnaserror` both configs + full tests on `windows-latest`.

## 2. B1-F1 — try to fold `wwwroot` into the single exe（先做,独立提交）

In `SiteWindows.App.csproj` PropertyGroup add:

```xml
    <IncludeAllContentForSelfExtract>true</IncludeAllContentForSelfExtract>
```

Then run the publish smoke (same parameters as B1). **Success test:** publish output directory contains **no loose `wwwroot\`** AND the exe grows to ≥ 228 MB（三枚字体+资源进包）。If static web assets still land beside the exe（Razor SDK 的 StaticWebAssets 可能不算 content）: revert the property, keep the two-piece layout, and write the fallback conclusion in the report——「exe+wwwroot 双件交付固化,入 A5 安装口径」。Either outcome is acceptable; silent middle states are not. Final双击验证由用户在验收时做。

## 3. Photo serving — designer ruling: WebView2 virtual host mapping

Blazor `<img>` cannot load `file://` paths. Ruling: map the photo root to a virtual host once per page host.

1. In `BlazorRecordPage.xaml.cs`（clone of B1 Wire pattern），hook the BlazorWebView initialized event（10.0.90 exposes `BlazorWebViewInitialized`; adapt to the actual event name）and call:

```csharp
args.WebView.CoreWebView2.SetVirtualHostNameToFolderMapping(
    "photos.app", photoRoot, CoreWebView2HostResourceAccessKind.Allow);
```

2. `photoRoot`: read `AppEnvironment.ResolvePhotoPath` first. If all photos resolve under one root directory, map that root and compute each img's relative URL (`https://photos.app/<relative>`). If storedPath resolves to multiple roots, fallback: map nothing and emit thumbnails as base64 data URIs via a small context service that reads the file and caps decode work（无 System.Drawing 依赖：直接 `Convert.ToBase64String(File.ReadAllBytes(path))`，photos 原图较大时只对 `Exists` 的前 N 张内联并记录）。Record which path was taken and why.
3. `Exists == false` → render the same 「照片缺失」 placeholder box as the XAML does.

## 4. The page

New files, cloning B1's architecture 1:1（namespaces/patterns identical）:

- `Ui\RecordLive.razor` — renders per `设计\R7-定稿-世界B.html` §④: seg 月历/列表 toggle、filter row（`selectbox` 样式,前缀标签内置;`<select>` 双向绑定到现有 filter 属性,`SearchText` 用 `@bind:event="oninput"`）、共 N 条计数、日节头（`Header` + `CountText` + `当天日报` 按钮当 `HasDailyLog`）、展开的日报原文块、记录卡（`rcard`：正文/下一步或缺下一步琥珀签/照片行/元数据行含类型色点+状态签+来源+`升格` quiet 按钮当 `IsNote`）、完成圈（`IsClosable` 时,点击 `RingCommand`,`stopPropagation`）、卡点击 `OpenCommand`、月历视图（7 列网格,格内 `DayNumberText/今天描边/选中填充/MarksText`,点击 `SelectCommand`）、空态。R7 §④ 已给出全部 CSS 类与结构——照抄它的 class 名,把需要的样式段从 R7 文件搬进 `app.css`（`rcard/nxline/photos/seg/dayhead/fsearch/selectbox/empty` 等,含月历格样式;R7 里 mockup-only 的 `.shell/.side/.topbar` 不搬）。
- `Ui\BlazorRecordContext.cs` — 同 B1 Context,载 `TimeStreamViewModel`。
- `Views\BlazorRecordPage.xaml(.cs)` — B1 页壳同款 + §3 的 initialized 钩子。
- `MainViewModel`：`stream` 导航键路由到 `new BlazorRecordViewModel { Stream = Stream }`（locate and adapt,B1 同法）；`ShowPage` 标题加 `BlazorRecordViewModel => "记录"`；`BlazorRecordViewModel` 类与 `BlazorWorkbenchViewModel` 同址同型。`MainWindow.xaml` 加 DataTemplate;旧 `TimeStreamViewModel → TimeStreamPage` 模板保留（B5 拆）。
- 滚动定位：`ScrollTargetRequested` 触发时,组件用 `IJSRuntime` 执行 `document.getElementById('day-' + yyyyMMdd)?.scrollIntoView()`（日节根元素带该 id）。事件在 WPF 线程,`InvokeAsync` 包住。
- 冒烟：`XamlRenderSmokeTests` 加 `BlazorRecordPage` 构造冒烟（B1 同款,空 DataContext,SITE_WINDOWS_DB 指空路径）。

## 5. Gates

1. CI green on the PR（build×2 `-warnaserror` + full suites,windows-latest）。
2. 本地等效门禁你无法跑真机——不要伪造;CI 即你的门禁。若某测试仅在 CI 红而按理与你的改动无关:不许改测试让它闭嘴,记录进 PR 描述,设计方裁定。
3. PR 描述 = 实施报告全文（绑定清单、B1-F1 结论、照片方案走了哪条路、决策与偏差、CI run 链接）。
4. Definition of done: PR open + CI green + 报告齐 + 最后一句「已暂停，等待设计方验收（PR #N）」。**不合并、不 push master、不出包。**
