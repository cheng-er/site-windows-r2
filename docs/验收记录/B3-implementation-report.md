# B3 / R5 视觉与主题实施报告

## 交付结果

本批次将视觉颜色值从 `C2Theme.xaml` 拆分为可切换的浅色/深色语义色板，保留原有控制模板、字号、间距与圆角令牌；`ThemeService` 仅替换合并字典中的色板位置，不改变 App/Core 业务行为、schema、协议、Phase C 或复制激活路径。

## 改动路径

- `src/SiteWindows.App/Themes/ThemePalette.Light.xaml`：浅色语义颜色、画刷和品牌标记令牌（含 `GoodBgColor`/`GoodBgBrush`）。
- `src/SiteWindows.App/Themes/ThemePalette.Dark.xaml`：与浅色同键的深色语义令牌（含 `GoodBgColor`/`GoodBgBrush`）。
- `src/SiteWindows.App/Themes/C2Theme.xaml`：只保留样式、字体、间距、圆角、图标与转换器；主题画刷改为 `DynamicResource`，不再定义 palette 值。
- `src/SiteWindows.App/App.xaml`：确保 `ThemePalette.Light` 在 `C2Theme` 之前合并。
- `src/SiteWindows.App/Services/ThemeService.cs`：按 light/dark 替换合并 palette dictionary，并维持它在样式字典之前的位置。
- `src/SiteWindows.App/Services/AppSettingsService.cs`：以既有 App 注册表设置存取 `ThemeMode`。
- `src/SiteWindows.App/App.xaml.cs`：启动时应用已保存的主题。
- `src/SiteWindows.App/ViewModels/SettingsViewModel.cs` 与 `Views/SettingsPage.xaml`：设置页提供“深色主题”切换，保存成功后实时应用。
- `src/SiteWindows.App/MainWindow.xaml`：壳层、导航、顶栏、警示、抽屉与通知面板收敛为动态语义 token；原硬编码品牌/遮罩/警示色已移入 palette。
- `tests/SiteWindows.App.Tests/ThemeResourceContractTests.cs`、`WpfTestHost.cs`、`XamlRenderSmokeTests.cs`：主题资源契约、真实 live-resource 切换以及浅/深色 XAML 渲染冒烟。

## 逐页与令牌说明

- 应用壳层 `MainWindow`：页面底、侧栏、顶栏、警示、抽屉、toast、品牌标记全部随语义色板切换。
- 设置页 `SettingsPage`：新增主题外观卡片与 `IsDarkTheme` 双向绑定；沿用 `CardPanel`、`PillToggle`、`FontTopbar`、`MetaText`，保持现有 22/16 间距节奏和 token 圆角。
- 其他页与对话框：不改业务布局或非主题样式；全部语义画刷引用收敛为 `DynamicResource`（最终静态扫描 0），并在浅/深色均经过渲染冒烟验证。

## TDD 红绿记录

先建立资源键、palette 顺序、DynamicResource、主题开关、live `SetResourceReference` 和双主题渲染契约。首次 focused3 为 78 总/75 通过/3 失败，分别揭示 C2Theme 残留颜色值、设置页缺开关和多 Application 测试生命周期错误。锁定 live-resource 断言后，最终 focused12 为 **77/77 通过**：已附着对象及已创建的 SettingsPage 表面从 `#FBFBFA` 切到 `#181B21` 再切回浅色，浅/深两套资源都完成所有页面和对话框烟测且无绑定错误；全 App 非 palette XAML hex 色值契约为 0。

证据：`docs/测试输出/B3-visual-tests.txt`；TRX：`work/BATCH/b3/focused12/results/focused12-app.trx`。

## 门禁结果

- Fresh Debug solution build：0 warning / 0 error。
- Fresh Release solution build：0 warning / 0 error。
- Core 全量：537/537 通过。
- App 主题/渲染全量：Debug 77/77、Release 77/77 通过。
- `git diff --check`：通过。
- XAML 编译和资源解析：由 fresh App test 编译、资源契约与浅/深色渲染 smoke 覆盖。
- 所有 artifacts、TRX、TEMP/TMP 均定向到 `work/BATCH/b3/**`。
- 受保护文件最终 size、mtime UTC、SHA-256 均与批次基线完全相同；完整值见 `B3-visual-tests.txt`。

## 待装机走查清单

当前环境无法进行交互桌面验收，以下不计作失败：

1. 在 1440×900、1920×1080 及最小窗口尺寸下切换浅/深主题，检查侧栏、顶栏、抽屉和 toast 无裁切或闪烁。
2. 从设置页切换深色主题后，导航、当前页、已打开抽屉及键盘焦点环立即更新；重启后确认主题持久化。
3. 逐页检查 Workbench、TimeStream、Todo、Issues、Progress、Sync Conflict、Settings 及所有对话框的文本对比度、禁用态、hover/focus 和滚动区域。
4. 验证系统高 DPI（100%、125%、150%）下字号、按钮最小点击目标和圆角阴影表现。
5. 采集浅/深主题的壳层与设置页截图，作为人工视觉验收附件。

## 工作区状态说明

未执行 git add/commit/push/amend/reset/checkout/stash/clean。`docs/验收记录/BATCH-progress.md` 为 root 预存的 B2 进度行，本批次未编辑。发现两个早期 baseline 创建的空普通 `TestResults` 目录，因本批次禁止删除未处理；后续所有 B3 测试结果均写入 `work/BATCH/b3/**`。
