using System.Reflection;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Threading;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SiteWindows.App;
using SiteWindows.App.ViewModels;
using SiteWindows.Core.Models;

namespace SiteWindows.App.Tests;

[TestClass]
public sealed class ThemeResourceContractTests
{
    private static readonly string[] RequiredPaletteKeys =
    [
        "CanvasColor", "PanelColor", "SideColor", "InkColor", "Ink2Color", "Ink3Color", "Ink4Color",
        "HairColor", "Hair2Color", "HoverColor", "AccentColor", "AccentSoftColor", "CritColor",
        "CritBgColor", "WarnColor", "WarnBgColor", "GoodColor", "GoodBgColor", "NeutralColor", "TrackColor",
        "CanvasBrush", "PanelBrush", "SideBrush", "InkBrush", "Ink2Brush", "Ink3Brush", "Ink4Brush",
        "HairBrush", "Hair2Brush", "HoverBrush", "AccentBrush", "AccentSoftBrush", "CritBrush",
        "CritBgBrush", "CritBorderBrush", "WarnBrush", "WarnBgBrush", "WarnBorderBrush", "GoodBrush", "GoodBgBrush", "NeutralBrush", "TrackBrush",
        "PageBgBrush", "TopbarBrush", "OnAccentBrush", "AccentHoverBrush", "ControlFillBrush",
        "ControlHoverBrush", "DrawerScrimBrush", "FocusRingBrush", "InfoBrush", "InfoBgBrush",
        "InfoSoftBrush", "ChoiceBorderBrush", "AccentShade2Brush", "AccentShade3Brush", "AccentShade4Brush",
        "SelectionOutlineBrush", "ShadowColor", "BrandStartColor", "BrandEndColor",
        "BrandMarkBrush", "BrandMarkAccentBrush", "SwitchThumbBrush", "CoordinationBrush",
        "AccentPrimaryBrush", "AccentPrimaryHoverBrush", "AccentPrimaryPressedBrush", "AccentEdgeBrush", "AccentTopGlossBrush",
        "AccentSoftHoverBrush", "ScrollThumbBrush", "ScrollThumbHoverBrush",
    ];

    [TestMethod]
    public void AppResources_DeclareDefaultLightPaletteBeforeBaseStyles()
    {
        var appXaml = File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "SiteWindows.App", "App.xaml"));
        var lightIndex = appXaml.IndexOf("ThemePalette.Light.xaml", StringComparison.Ordinal);
        var baseIndex = appXaml.IndexOf("Themes/C2Theme.xaml", StringComparison.Ordinal);

        Assert.IsTrue(lightIndex >= 0, "App.xaml must merge the light semantic palette.");
        Assert.IsTrue(baseIndex > lightIndex,
            "The active light palette must precede base styles that consume semantic resources.");
    }

    [TestMethod]
    public void LightAndDarkPalettes_ExposeTheSameSemanticTokenContract()
    {
        var themeDirectory = Path.Combine(RepositoryRoot(), "src", "SiteWindows.App", "Themes");
        var lightPath = Path.Combine(themeDirectory, "ThemePalette.Light.xaml");
        var darkPath = Path.Combine(themeDirectory, "ThemePalette.Dark.xaml");

        Assert.IsTrue(File.Exists(lightPath), "Light semantic palette is missing.");
        Assert.IsTrue(File.Exists(darkPath), "Dark semantic palette is missing.");

        var light = File.ReadAllText(lightPath);
        var dark = File.ReadAllText(darkPath);
        foreach (var key in RequiredPaletteKeys)
        {
            StringAssert.Contains(light, $"x:Key=\"{key}\"", $"Light palette is missing {key}.");
            StringAssert.Contains(dark, $"x:Key=\"{key}\"", $"Dark palette is missing {key}.");
        }

        var keyPattern = new Regex("x:Key=\\\"([^\\\"]+)\\\"", RegexOptions.CultureInvariant);
        var lightKeys = keyPattern.Matches(light).Select(match => match.Groups[1].Value).Order().ToArray();
        var darkKeys = keyPattern.Matches(dark).Select(match => match.Groups[1].Value).Order().ToArray();
        CollectionAssert.AreEqual(lightKeys, darkKeys, "Light and dark palettes must expose identical key sets.");

        foreach (var key in new[] { "AccentShade2Brush", "AccentShade3Brush", "AccentShade4Brush" })
        {
            var solidToken = new Regex($"<SolidColorBrush\\s+x:Key=\\\"{key}\\\"\\s+Color=\\\"#[0-9A-Fa-f]{{6}}\\\"\\s*/>",
                RegexOptions.CultureInvariant);
            Assert.IsTrue(solidToken.IsMatch(light), $"Light {key} must be an opaque solid-color token.");
            Assert.IsTrue(solidToken.IsMatch(dark), $"Dark {key} must be an opaque solid-color token.");
        }
    }

    [TestMethod]
    public void SidebarPalettes_ExposeTheSameTokenContract()
    {
        var themeDirectory = Path.Combine(RepositoryRoot(), "src", "SiteWindows.App", "Themes");
        var darkPath = Path.Combine(themeDirectory, "SidebarPalette.Dark.xaml");
        var lightPath = Path.Combine(themeDirectory, "SidebarPalette.Light.xaml");

        Assert.IsTrue(File.Exists(darkPath), "Dark sidebar palette is missing.");
        Assert.IsTrue(File.Exists(lightPath), "Light sidebar palette is missing.");

        var dark = File.ReadAllText(darkPath);
        var light = File.ReadAllText(lightPath);
        var keyPattern = new Regex("x:Key=\\\"([^\\\"]+)\\\"", RegexOptions.CultureInvariant);
        var darkKeys = keyPattern.Matches(dark).Select(match => match.Groups[1].Value).Order().ToArray();
        var lightKeys = keyPattern.Matches(light).Select(match => match.Groups[1].Value).Order().ToArray();
        CollectionAssert.AreEqual(darkKeys, lightKeys,
            "Light and dark sidebar palettes must expose identical key sets.");

        Assert.IsTrue(darkKeys.Length > 0, "Sidebar palettes must declare Nav* tokens.");
        foreach (var key in darkKeys)
            StringAssert.StartsWith(key, "Nav",
                "Sidebar palettes may only declare Nav* tokens; content-area keys belong in ThemePalette.");
    }

    [TestMethod]
    public void ViewsAndMainWindow_BanCharacterGlyphIcons()
    {
        // R6 文字字形禁令：UI 字符串里不许出现 → / 📄 等字符式图标，图形一律用矢量 Path/StreamGeometry。
        var appDirectory = Path.Combine(RepositoryRoot(), "src", "SiteWindows.App");
        var glyph = new Regex("[\u2192\U0001F4C4]", RegexOptions.CultureInvariant);
        var violations = new List<string>();
        foreach (var path in Directory.EnumerateFiles(Path.Combine(appDirectory, "Views"), "*.xaml", SearchOption.AllDirectories)
                     .Append(Path.Combine(appDirectory, "MainWindow.xaml")))
        {
            var relative = Path.GetRelativePath(appDirectory, path);
            var lines = File.ReadAllLines(path);
            for (var index = 0; index < lines.Length; index++)
            {
                if (glyph.IsMatch(lines[index]))
                    violations.Add($"{relative}:{index + 1}");
            }
        }
        Assert.IsTrue(violations.Count == 0,
            "R6 文字字形禁令：UI 字符串中不得出现 → / 📄 等字符式图标（图形一律用矢量 Path/StreamGeometry）：\n" +
            string.Join("\n", violations));
    }

    [TestMethod]
    public void ViewsAndTheme_BanOversizedCornerRadiiAndKeepTheTierSystem()
    {
        // R5 四档容器圆角体系：8（按钮/输入）/ 12（卡片）/ 16（弹窗抽屉）。
        // CR-064：WPF Border 不会像 CSS 那样把超大圆角收敛为半高；999 会生成尖头透镜，必须硬禁。
        // 显式豁免（pill / circle / bar 的具体几何，不能机械归入容器四档）：
        //   "14" 28px 日历圆点与 BtnPill（半高）
        //   "11" 节头计数签（恢复已验证的 pre-CR-063 值）
        //   "9"  18px 完成圈、滑块圆、导航数量签与 30px 品牌方块
        //   "5"  状态签与 mark chip（恢复已验证的 pre-CR-063 值）
        //   "4"  横道图 ScheduleBar 与同步/待补全小签（条形或已验证基线）
        //   "3"  6px 高统计/进度轨道（半高）
        //   "3,3,0,0"  柱状图柱顶圆弧
        //   "2"  MiniPanel 行首 4px 强调条
        //   "10" NavItem 圆角（V1-e 明确指令 8→10，四档之外的唯一例外）
        //   "16,0,0,16" 主窗抽屉左侧两角 16
        //   "3.5" R6 全局细滚动条 7px 圆头滑块（半高）
        //   "7"  R6 主按钮内层 1px 顶高光 Border（外层 8 减描边 1 后的内缩半径）
        var allowed = new HashSet<string>(StringComparer.Ordinal)
        {
            "8", "12", "16", "14", "11", "10", "9", "5", "4", "3", "3,3,0,0", "2", "16,0,0,16", "3.5", "7",
        };

        var appDirectory = Path.Combine(RepositoryRoot(), "src", "SiteWindows.App");
        var files = Directory.EnumerateFiles(Path.Combine(appDirectory, "Views"), "*.xaml", SearchOption.AllDirectories)
            .Append(Path.Combine(appDirectory, "Themes", "C2Theme.xaml"))
            .ToList();

        var cornerRadius = new Regex(
            @"(?:CornerRadius=""(?<value>[^""]+)""|Property=""CornerRadius""\s+Value=""(?<value>[^""]+)"")",
            RegexOptions.CultureInvariant);
        var violations = new List<string>();
        foreach (var path in files)
        {
            var relative = Path.GetRelativePath(appDirectory, path);
            var lines = File.ReadAllLines(path);
            for (var index = 0; index < lines.Length; index++)
            {
                foreach (Match match in cornerRadius.Matches(lines[index]))
                {
                    var value = match.Groups["value"].Value;
                    if (string.Equals(value, "999", StringComparison.Ordinal))
                    {
                        violations.Add(
                            $"{relative}:{index + 1} uses banned CornerRadius=\"999\"; WPF does not CSS-clamp oversized radii and renders a pointed lens.");
                        continue;
                    }

                    if (!value.Contains(',', StringComparison.Ordinal)
                        && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var scalar)
                        && scalar > 20)
                    {
                        violations.Add(
                            $"{relative}:{index + 1} uses single-value CornerRadius=\"{value}\" above the hard maximum 20.");
                        continue;
                    }

                    if (!allowed.Contains(value))
                    {
                        violations.Add($"{relative}:{index + 1} uses CornerRadius=\"{value}\" outside the tier system and concrete geometry exemptions.");
                    }
                }
            }
        }

        Assert.IsTrue(violations.Count == 0,
            "CornerRadius literals must avoid oversized WPF geometry and use sm=8 / md=12 / lg=16 or a concrete geometry exemption:\n" +
            string.Join("\n", violations));
    }

    [TestMethod]
    public void PageViewModels_NeverUseMachineLocalToday()
    {
        // R4：今天性由站点 +08 决定（AppEnvironment.TimeText.SiteNow），页面 VM 一律不得用 DateTime.Today。
        var viewModels = Path.Combine(RepositoryRoot(), "src", "SiteWindows.App", "ViewModels");
        foreach (var path in Directory.EnumerateFiles(viewModels, "*.cs", SearchOption.AllDirectories))
        {
            var source = File.ReadAllText(path);
            Assert.IsFalse(
                source.Contains("DateTime.Today", StringComparison.Ordinal),
                $"{Path.GetRelativePath(RepositoryRoot(), path)} 使用机器时区今天；页面 VM 必须用 DateOnly.FromDateTime(TimeText.SiteNow().DateTime)。");
        }
    }

    [TestMethod]
    public void ViewModels_HaveNoDirectViewCoupling()
    {
        // R6：桌面交互唯一接缝是 IAppInteraction；页面 VM 不得引用 Views 命名空间或静态 MessageBox。
        var viewModels = Path.Combine(RepositoryRoot(), "src", "SiteWindows.App", "ViewModels");
        foreach (var path in Directory.EnumerateFiles(viewModels, "*.cs", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(RepositoryRoot(), path);
            var source = File.ReadAllText(path);
            Assert.IsFalse(source.Contains("MessageBox.Show", StringComparison.Ordinal),
                $"{relative} 直接调用 MessageBox；确认/告警必须经 IAppInteraction。");
            Assert.IsFalse(source.Contains("using SiteWindows.App.Views", StringComparison.Ordinal),
                $"{relative} 引用 Views 命名空间；对话框调用必须经 IAppInteraction。");
        }
    }

    [TestMethod]
    public void ThemeDependentXaml_UsesDynamicSemanticBrushesWithoutPageColorLiterals()
    {
        var appDirectory = Path.Combine(RepositoryRoot(), "src", "SiteWindows.App");
        var staticSemanticBrush = new Regex(
            @"\{StaticResource\s+(?:CanvasBrush|PanelBrush|SideBrush|Ink(?:2|3|4)?Brush|Hair2?Brush|HoverBrush|Accent(?:Soft|Shade[234])?Brush|Crit(?:Bg|Border)?Brush|Warn(?:Bg|Border)?Brush|Good(?:Bg)?Brush|NeutralBrush|TrackBrush|PageBgBrush|TopbarBrush|OnAccentBrush|AccentHoverBrush|Control(?:Fill|Hover)Brush|DrawerScrimBrush|FocusRingBrush|SelectionOutlineBrush|Info(?:Bg|Soft)?Brush|ChoiceBorderBrush)\}",
            RegexOptions.CultureInvariant);
        var hexColor = new Regex(@"#[0-9A-Fa-f]{3,8}\b", RegexOptions.CultureInvariant);
        var namedColor = new Regex(
            "(?:Value|Color|Foreground|Background|BorderBrush|Fill|Stroke)\\s*=\\s*\"(?:White|Black|Red|Green|Blue|Gray|Grey|Yellow|Orange|Purple)\"",
            RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

        foreach (var path in Directory.EnumerateFiles(appDirectory, "*.xaml", SearchOption.AllDirectories)
                     .Where(path =>
                         !Path.GetFileName(path).StartsWith("ThemePalette.", StringComparison.Ordinal) &&
                         !Path.GetFileName(path).StartsWith("SidebarPalette.", StringComparison.Ordinal)))
        {
            var relative = Path.GetRelativePath(appDirectory, path);
            var source = File.ReadAllText(path);
            Assert.IsFalse(staticSemanticBrush.IsMatch(source), $"{relative} pins a theme brush with StaticResource.");
            Assert.IsFalse(hexColor.IsMatch(source), $"{relative} contains a palette value outside ThemePalette.Light/Dark and SidebarPalette.Light/Dark.");
            Assert.IsFalse(namedColor.IsMatch(source), $"{relative} contains a named palette color outside ThemePalette.Light/Dark and SidebarPalette.Light/Dark.");
        }
    }

    [TestMethod]
    public void ThemeDependentCode_DoesNotFreezePaletteHexOrHardCodeDialogScrim()
    {
        var appDirectory = Path.Combine(RepositoryRoot(), "src", "SiteWindows.App");
        var frozenHex = new Regex("(?:Frozen|Make)\\s*\\(\\s*\"#[0-9A-Fa-f]{3,8}\"",
            RegexOptions.CultureInvariant);

        foreach (var path in Directory.EnumerateFiles(appDirectory, "*.cs", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(appDirectory, path);
            var source = File.ReadAllText(path);
            Assert.IsFalse(frozenHex.IsMatch(source), $"{relative} freezes a light-palette hex brush in code.");
        }

        foreach (var relative in new[]
                 {
                     Path.Combine("ViewModels", "MainViewModel.cs"),
                     Path.Combine("ViewModels", "ChartPalette.cs"),
                     Path.Combine("ViewModels", "TodoViewModel.cs"),
                     Path.Combine("ViewModels", "ItemCardViewModel.cs"),
                 })
        {
            var source = File.ReadAllText(Path.Combine(appDirectory, relative));
            StringAssert.Contains(source, "ThemeService.ResolveBrush",
                $"{relative} must resolve newly rendered brushes from the active semantic palette.");
        }

        // B5：TimeStreamPage 已拆除。选中日描边改走 Blazor RecordLive 令牌，
        // WPF 侧只保留色板键 SelectionOutlineBrush（RequiredPaletteKeys 已覆盖）。
    }

    [TestMethod]
    public void FreezableShadows_ResolveActiveThemeColorsInBothPalettes()
    {
        // L-10：Freezable 内的 DynamicResource（CardShadow 与 TimeStream 段选 hover/选中投影）
        // 必须在两个主题下各自解析到本主题的 ShadowColor —— 渲染态断言补齐冒烟覆盖。
        WpfTestHost.Run(() =>
        {
            var application = Application.Current;
            Assert.IsNotNull(application);
            try
            {
                ClearThemeResources(application);
                application.Resources.MergedDictionaries.Add(new ResourceDictionary
                {
                    Source = new Uri("pack://application:,,,/SiteWindows.App;component/Themes/ThemePalette.Light.xaml"),
                });
                application.Resources.MergedDictionaries.Add(new ResourceDictionary
                {
                    Source = new Uri("pack://application:,,,/SiteWindows.App;component/Themes/C2Theme.xaml"),
                });

                var lightCardShadow = (DropShadowEffect)application.TryFindResource("CardShadow")!;
                Assert.IsNotNull(lightCardShadow);
                Assert.AreEqual(Color.FromRgb(0x1F, 0x29, 0x37), lightCardShadow.Color,
                    "浅色主题下 CardShadow 必须解析浅色 ShadowColor。");

                var service = typeof(App).Assembly.GetType("SiteWindows.App.Services.ThemeService")!;
                service.GetMethod("Apply", BindingFlags.Public | BindingFlags.Static, [typeof(string)])!
                    .Invoke(null, ["dark"]);
                application.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);

                var darkCardShadow = (DropShadowEffect)application.TryFindResource("CardShadow")!;
                Assert.IsNotNull(darkCardShadow);
                Assert.AreEqual(Color.FromRgb(0, 0, 0), darkCardShadow.Color,
                    "深色主题下 CardShadow 必须解析深色 ShadowColor。");
            }
            finally
            {
                ClearThemeResources(application);
            }
        });
    }

    [TestMethod]
    public void WindowXamlRoots_DeclareDisplayClearTypeAndLayoutRounding()
    {
        var appDirectory = Path.Combine(RepositoryRoot(), "src", "SiteWindows.App");
        var violations = new List<string>();
        foreach (var path in Directory.EnumerateFiles(appDirectory, "*.xaml", SearchOption.AllDirectories))
        {
            var text = File.ReadAllText(path);
            var trimmed = Regex.Replace(text, @"^\s*<!--.*?-->\s*", string.Empty, RegexOptions.Singleline);
            if (!Regex.IsMatch(trimmed, @"^<Window\b"))
                continue;

            var relative = Path.GetRelativePath(appDirectory, path);
            if (!text.Contains("TextOptions.TextFormattingMode=\"Display\"", StringComparison.Ordinal))
                violations.Add($"{relative}: missing TextFormattingMode=Display");
            if (!text.Contains("TextOptions.TextRenderingMode=\"ClearType\"", StringComparison.Ordinal))
                violations.Add($"{relative}: missing TextRenderingMode=ClearType");
            if (!text.Contains("UseLayoutRounding=\"True\"", StringComparison.Ordinal))
                violations.Add($"{relative}: missing UseLayoutRounding=True");
        }

        Assert.IsTrue(violations.Count == 0,
            "Every Window-class XAML root must declare Display / ClearType / UseLayoutRounding:\n" +
            string.Join("\n", violations));
    }

    [TestMethod]
    public void LegacyWpfDialogs_AreFullyRemoved()
    {
        // CR-097：旧 WPF 弹窗已拆除，弹窗一律经 Blazor 承载。防回潮契约——
        // Views\Dialogs 目录不得存在；src\SiteWindows.App 下 *.cs/*.xaml 全文不得出现该标识符。
        // 查找串用拼接构造，避免测试自身源码命中 V1 引用清零 grep。
        var appDirectory = Path.Combine(RepositoryRoot(), "src", "SiteWindows.App");
        var dialogsDirectory = Path.Combine(appDirectory, "Views", "Dialogs");
        var needle = "Dialog" + "Window";
        Assert.IsFalse(
            Directory.Exists(dialogsDirectory),
            $"CR-097 已拆除旧 WPF 弹窗，不得回潮：{Path.GetRelativePath(appDirectory, dialogsDirectory)} 目录不得存在。");

        var offenders = new List<string>();
        foreach (var pattern in new[] { "*.cs", "*.xaml" })
        {
            foreach (var path in Directory.EnumerateFiles(appDirectory, pattern, SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(appDirectory, path);
                // 只扫源码：obj\ 与 bin\ 是构建生成物，旧版本残留（如 *.g.cs）会让本契约随机假失败。
                if (relative.StartsWith("obj" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                    relative.StartsWith("bin" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (File.ReadAllText(path).Contains(needle, StringComparison.Ordinal))
                    offenders.Add(relative);
            }
        }
        Assert.IsTrue(
            offenders.Count == 0,
            "CR-097 已拆除旧 WPF 弹窗，不得回潮：以下文件仍含 \"" + needle + "\" 标识符：\n" +
            string.Join("\n", offenders));
    }

    [TestMethod]
    public void EffectAttributes_OnlyOnShadowLayerElements()
    {
        var appDirectory = Path.Combine(RepositoryRoot(), "src", "SiteWindows.App");
        var tagWithEffect = new Regex(@"<[^>]*\bEffect\s*=[^>]*>", RegexOptions.Singleline | RegexOptions.CultureInvariant);
        var violations = new List<string>();
        foreach (var path in Directory.EnumerateFiles(appDirectory, "*.xaml", SearchOption.AllDirectories))
        {
            var text = File.ReadAllText(path);
            var relative = Path.GetRelativePath(appDirectory, path);
            foreach (Match match in tagWithEffect.Matches(text))
            {
                if (!Regex.IsMatch(match.Value, @"x:Name\s*=\s*""ShadowLayer"))
                    violations.Add($"{relative}: {CollapseWhitespace(match.Value)}");
            }
        }

        Assert.IsTrue(violations.Count == 0,
            "Effect= may only appear on elements named ShadowLayer*:\n" +
            string.Join("\n", violations));
    }

    [TestMethod]
    public void SettingsThemeToggle_SwitchesTheConcreteApplicationPalette()
    {
        var settingsLive = File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "SiteWindows.App", "Ui", "SettingsLive.razor"));
        StringAssert.Contains(settingsLive, "IsDarkTheme");
        var isDarkTheme = typeof(SettingsViewModel).GetProperty("IsDarkTheme");
        Assert.IsNotNull(isDarkTheme, "Settings view model must expose the persisted dark-theme switch.");
        Assert.AreEqual(typeof(bool), isDarkTheme.PropertyType);

        WpfTestHost.Run(() =>
        {
            var application = Application.Current;
            Assert.IsNotNull(application, "The shared WPF test host must create Application.Current.");
            try
            {
                ClearThemeResources(application);
                application.Resources.MergedDictionaries.Add(new ResourceDictionary
                {
                    Source = new Uri("pack://application:,,,/SiteWindows.App;component/Themes/ThemePalette.Light.xaml"),
                });
                application.Resources.MergedDictionaries.Add(new ResourceDictionary
                {
                    Source = new Uri("pack://application:,,,/SiteWindows.App;component/Themes/C2Theme.xaml"),
                });
                var service = typeof(App).Assembly.GetType("SiteWindows.App.Services.ThemeService");
                Assert.IsNotNull(service, "ThemeService must own palette replacement.");
                var apply = service.GetMethod("Apply", BindingFlags.Public | BindingFlags.Static, [typeof(string)]);
                Assert.IsNotNull(apply, "ThemeService.Apply(string) is the theme-switch contract.");

                var target = new Border();
                var host = new Window { Content = target };
                host.Show();
                target.SetResourceReference(Border.BackgroundProperty, "CanvasBrush");
                var lightCanvas = (SolidColorBrush)target.Background;
                Assert.AreEqual(Color.FromRgb(0xF3, 0xF6, 0xFB), lightCanvas.Color, "The live target did not resolve the initial light palette.");

                apply.Invoke(null, ["dark"]);
                application.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                var darkCanvas = (SolidColorBrush)target.Background;
                Assert.AreEqual(Color.FromRgb(0x15, 0x18, 0x1D), darkCanvas.Color, "Dark palette did not update the live resource reference.");
                var darkGood = (SolidColorBrush)application.TryFindResource("GoodBrush");
                Assert.AreSame(darkGood, ChartPalette.Good,
                    "New chart visuals did not resolve GoodBrush from the active dark palette.");
                var darkCard = new ItemCardViewModel(new SiteItem { Status = "已闭环" });
                Assert.AreSame(darkGood, darkCard.StatusDot,
                    "New item cards did not resolve their status dot from the active dark palette.");
                var expectedShadeKeys = new[] { "AccentBrush", "AccentShade2Brush", "AccentShade3Brush", "AccentShade4Brush" };
                var darkShades = ChartPalette.CategoryAccentShades;
                Assert.AreEqual(expectedShadeKeys.Length, darkShades.Length);
                for (var index = 0; index < expectedShadeKeys.Length; index++)
                    Assert.AreSame(application.TryFindResource(expectedShadeKeys[index]), darkShades[index]);
                Assert.AreSame(
                    application.TryFindResource("CoordinationBrush"),
                    ChartPalette.Coordination,
                    "Coordination must use its own distinct hue token, not the palest accent ramp step.");

                apply.Invoke(null, ["light"]);
                lightCanvas = (SolidColorBrush)target.Background;
                Assert.AreEqual(Color.FromRgb(0xF3, 0xF6, 0xFB), lightCanvas.Color, "Light palette was not restored.");
                host.Close();
            }
            finally
            {
                ClearThemeResources(application);
            }
        });
    }

    private static string CollapseWhitespace(string value)
    {
        return Regex.Replace(value, @"\s+", " ").Trim();
    }

    private static string RepositoryRoot()
    {
        // L-16：优先取构建期固化的程序集元数据（产物路径重定向到树外也有效）。
        foreach (var attribute in typeof(ThemeResourceContractTests).Assembly
                     .GetCustomAttributes<AssemblyMetadataAttribute>())
        {
            if (string.Equals(attribute.Key, "RepositoryRoot", StringComparison.Ordinal)
                && !string.IsNullOrWhiteSpace(attribute.Value)
                && File.Exists(Path.Combine(attribute.Value, "src", "SiteWindows.App", "App.xaml")))
            {
                return attribute.Value;
            }
        }

        foreach (var origin in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            for (var directory = new DirectoryInfo(origin); directory is not null; directory = directory.Parent)
            {
                if (File.Exists(Path.Combine(directory.FullName, "src", "SiteWindows.App", "App.xaml")))
                    return directory.FullName;
            }
        }

        throw new DirectoryNotFoundException("Unable to locate the SiteWindows repository root.");
    }

    /// <summary>
    /// 2026-08-17 目验：「新建事项」在蓝底上画出黑字。根因是 BtnPrimary 内容里**显式写的**
    /// <c>&lt;TextBlock&gt;</c> 按逻辑树查资源，够不到模板 <c>ContentPresenter.Resources</c> 的覆盖样式，
    /// 于是命中全局隐式 TextBlock 样式（Foreground=Ink）。样式层修不了（Style 的 Setter 不能设
    /// Resources），只能在使用点显式给前景——这条扫描防止以后再漏。
    /// </summary>
    [TestMethod]
    public void PrimaryButtons_ExplicitTextBlocks_DeclareOnAccentForeground()
    {
        var appDirectory = Path.Combine(RepositoryRoot(), "src", "SiteWindows.App");
        var offenders = new List<string>();

        foreach (var path in Directory.EnumerateFiles(appDirectory, "*.xaml", SearchOption.AllDirectories))
        {
            if (Path.GetFileName(path).StartsWith("C2Theme", StringComparison.OrdinalIgnoreCase)) continue;
            var xaml = File.ReadAllText(path);
            var relative = Path.GetRelativePath(appDirectory, path);

            // 逐个 BtnPrimary 按钮：取到该 Button 元素的闭合标签为止，检查其中每个显式 TextBlock。
            foreach (var match in Regex.Matches(xaml, "<Button\\b[^>]*BtnPrimary[^>]*>", RegexOptions.CultureInvariant).Cast<Match>())
            {
                var end = xaml.IndexOf("</Button>", match.Index, StringComparison.Ordinal);
                if (end < 0) continue;
                var body = xaml[match.Index..end];
                foreach (var tb in Regex.Matches(body, "<TextBlock\\b[^>]*>", RegexOptions.CultureInvariant).Cast<Match>())
                {
                    if (!tb.Value.Contains("Foreground", StringComparison.Ordinal))
                        offenders.Add($"{relative}: {tb.Value.Trim()}");
                }
            }
        }

        Assert.AreEqual(
            0,
            offenders.Count,
            "BtnPrimary 内容里显式写的 TextBlock 必须自带 Foreground（否则蓝底黑字）：" + string.Join(" | ", offenders));
    }

    private static void ClearThemeResources(Application application)
    {
        for (var index = application.Resources.MergedDictionaries.Count - 1; index >= 0; index--)
        {
            if (application.Resources.MergedDictionaries[index].Source?.OriginalString.Contains("ThemePalette.", StringComparison.OrdinalIgnoreCase) == true ||
                application.Resources.MergedDictionaries[index].Source?.OriginalString.Contains("SidebarPalette.", StringComparison.OrdinalIgnoreCase) == true ||
                application.Resources.MergedDictionaries[index].Source?.OriginalString.Contains("C2Theme.xaml", StringComparison.OrdinalIgnoreCase) == true)
                application.Resources.MergedDictionaries.RemoveAt(index);
        }
    }

}
