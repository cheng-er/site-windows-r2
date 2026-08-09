# UI 改造任务单：行内按钮形状化 + 页面层级收紧

> 执行对象：site-windows 前端 agent。本单是唯一执行依据，逐条照做，不要自由发挥。
> 编写依据：commit `d92308c`（[UI] 品牌图标 + 全站排版打磨）之后的代码现状。
> 设计决策已定：**方案 A —— 全站零裸文字按钮**。行内「打开 →」一并按钮化，不保留文字链接用法。

## 〇、边界（违反即返工）

- 只改 `src/SiteWindows.App`（本次实际只动 XAML：`Themes/C2Theme.xaml` + `Views/*.xaml`）。
- 不碰 Core、tests、sln、设计文档、ViewModel、.cs 代码。不改任何绑定、Command、行为逻辑。
- 视觉铁律不变：浅色为主；发丝描边 `#12141618`；强调色 `#5E6AD2` 只出现在 选中态/主按钮（BtnPrimary）/复选勾选，行内按钮一律中性描边。
- 逐文件 `git add`，严禁 `git add -A`；提交前缀 `[UI]`，单一提交。

## 一、背景问题

1. `Themes/C2Theme.xaml` 的 `BtnLink`（约 161 行）是透明底、无边框的纯文字按钮模板，全站 14 处行内操作（打开/推迟/完成/编辑/删除/忽略/切表格/升格/采纳 等）渲染成「两个文字」，没有按钮形状。
2. `SectionHeader`（约 419 行）字号 13（`FontBody`），与卡片正文加粗同级，区段标题（待补全/统计/未闭环问题墙/已完成/日期分组头）拉不开层级。
3. 设置页「同步」卡内 状态/最后成功/本轮计数 三组键值对用 `*`/`*`/`*` 均分整行，1920 宽下三组文字隔着数百像素，视线断裂。
4. 工作台/时间流/待办三页卡内文字排布：同卡行高不一（时间流①原文 20、②下一步 22，待办行下一步未设行高）；工作台待补全卡红字警示行与灰字建议行上距仅 6/3px 粘连，「规则建议」弱信息却用 SemiBold。

明确不改的两点（防执行者顺手改）：警示红长句整条红是 F1-R 定稿的警示语义，拆红需改 ViewModel，越出本单范围；卡片右侧留白来自 C2 正文限宽铁律（`TextMaxWidth` 680），是特性。

## 二、主题层改动（`src/SiteWindows.App/Themes/C2Theme.xaml`，全部在此文件内）

### 2.1 新增 `BtnSmall` 样式

位置：紧贴在 `BtnPrimary` 样式结束之后、`BtnLink` 注释之前。完整代码如下，原样插入：

```xml
    <!-- 行内次级操作小按钮（幽灵描边版 Btn；行高有限，36px 与批量条「应用」一致） -->
    <Style x:Key="BtnSmall" TargetType="Button" BasedOn="{StaticResource Btn}">
        <Setter Property="MinHeight" Value="36"/>
        <Setter Property="Padding" Value="12,0"/>
        <Setter Property="FontSize" Value="{StaticResource FontCaption}"/>
    </Style>
```

### 2.2 新增 `BtnToggleSmall` 样式（问题库「切表格」专用）

位置：紧跟 `BtnSmall` 之后。原样插入：

```xml
    <!-- 图表「切表格」开关：幽灵描边 ToggleButton，选中态浅强调底 -->
    <Style x:Key="BtnToggleSmall" TargetType="ToggleButton">
        <Setter Property="MinHeight" Value="30"/>
        <Setter Property="Padding" Value="10,0"/>
        <Setter Property="FontSize" Value="{StaticResource FontCaption}"/>
        <Setter Property="Foreground" Value="{StaticResource Ink2Brush}"/>
        <Setter Property="Cursor" Value="Hand"/>
        <Setter Property="Template">
            <Setter.Value>
                <ControlTemplate TargetType="ToggleButton">
                    <Border x:Name="Bd" Background="{StaticResource PanelBrush}"
                            BorderBrush="{StaticResource HairBrush}" BorderThickness="1"
                            CornerRadius="6" Padding="{TemplateBinding Padding}">
                        <ContentPresenter HorizontalAlignment="Center" VerticalAlignment="Center"/>
                    </Border>
                    <ControlTemplate.Triggers>
                        <Trigger Property="IsMouseOver" Value="True">
                            <Setter TargetName="Bd" Property="Background" Value="{StaticResource HoverBrush}"/>
                        </Trigger>
                        <Trigger Property="IsChecked" Value="True">
                            <Setter TargetName="Bd" Property="Background" Value="{StaticResource AccentSoftBrush}"/>
                            <Setter TargetName="Bd" Property="BorderBrush" Value="{StaticResource AccentBrush}"/>
                            <Setter Property="Foreground" Value="{StaticResource AccentBrush}"/>
                        </Trigger>
                    </ControlTemplate.Triggers>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
    </Style>
```

### 2.3 `SectionHeader` 字号升级

找到（文件末尾「节头」注释处）：

```xml
    <Style x:Key="SectionHeader" TargetType="TextBlock">
        <Setter Property="FontSize" Value="{StaticResource FontBody}"/>
        <Setter Property="FontWeight" Value="SemiBold"/>
    </Style>
```

把 `FontBody` 改为字面值 `15`：

```xml
    <Style x:Key="SectionHeader" TargetType="TextBlock">
        <Setter Property="FontSize" Value="15"/>
        <Setter Property="FontWeight" Value="SemiBold"/>
    </Style>
```

效果：区段头（待补全 / 未闭环问题墙 / 统计 / 已闭环档案 / 已完成 / 待办四分组头 / 时间流日期分组头）统一升到 15px SemiBold，与 13px 正文拉开一级。各引用点**不需要改**。

### 2.4 `BtnLink` 处理

保留 `BtnLink` 样式定义本身不动（防存量引用编译断裂），但本次替换后全站不得再有任何 `BtnLink` 使用点。验收时 `Grep "BtnLink" Views/` 应只剩主题定义行。

## 三、各页替换清单（14 处，按文件给锚点）

通用规则：把下列每处按钮的 `Style="{StaticResource BtnLink}"` 改为 `Style="{StaticResource BtnSmall}"`；除清单中注明保留的属性外，按钮上的 `Command`/`CommandParameter`/`Content`/`Margin`/`HorizontalAlignment`/`Visibility`/`Foreground`/`MinHeight` 等其它属性**原样保留**。按内容锚点搜索，不要依赖行号。

### 3.1 `Views/WorkbenchPage.xaml`（4 处 + 1 个清理）

1. 提醒栏条目「打开」：锚点 `Content="打开"` 且 `Command="{Binding OpenCommand}"` → 换 BtnSmall。
2. 提醒栏条目「推迟」「完成」：当前用本地样式 `BtnRow`（`Style="{StaticResource BtnRow}"`）→ 两个都改成 `Style="{StaticResource BtnSmall}"`，`Margin="6,0,0,0"` 改为 `Margin="8,0,0,0"`。
3. 清理：删除文件顶部整个 `<UserControl.Resources>` 块（第 9–16 行，`BtnRow` 样式定义——替换后无引用）。
4. 待补全横幅「今日忽略」：锚点 `Content="今日忽略"` → 换 BtnSmall，保留 `MinHeight="40"`。
5. 待补全队列行「打开 →」：锚点 `Content="打开 →"`（在 `确认入账` 主按钮旁）→ 换 BtnSmall，保留右侧 `Margin="10,0,0,0"` 的主按钮不动。

### 3.2 `Views/TodoPage.xaml`（3 处）

1. 批量条「清除选择」→ 换 BtnSmall，保留 `MinHeight="36"`。
2. 待办行尾「打开 →」（`Grid.Column="7"`）→ 换 BtnSmall，保留 `MinHeight="40"`。
3. 已完成折叠区行尾「打开 →」（`Grid.Column="3"`）→ 换 BtnSmall，保留 `MinHeight="40"`。

### 3.3 `Views/TimeStreamPage.xaml`（1 处）

随手记卡右缘「升格 →」：锚点 `Content="升格 →"` → 换 BtnSmall，保留 `HorizontalAlignment="Right"` 与 `Visibility` 绑定。

### 3.4 `Views/IssuesPage.xaml`（2 处按钮 + 4 处开关 + 1 个清理）

1. 复查超期行「打开 →」（`Margin="8,0,0,0"`，旁边有红色 `OverdueDaysText`）→ 换 BtnSmall。
2. 已闭环档案行「打开 →」（`Grid.Column="1"`，`VerticalAlignment="Top"`）→ 换 BtnSmall。
3. 四个图表卡头的「切表格」`ToggleButton`（锚点 `Content="切表格"`，共 4 处：本月各类问题/严重度分布/高频部位/近 6 月趋势）：`Style="{StaticResource BtnToggle}"` → `Style="{StaticResource BtnToggleSmall}"`，其余属性不动。
4. 清理：删除 `UserControl.Resources` 里的 `BtnToggle` 样式定义（文件开头，注释为「切表格」开关那段）——替换后无引用。

### 3.5 `Views/RecurrencePage.xaml`（3 处）

1. 建议条「忽略」→ 换 BtnSmall。
2. 表格行内「编辑」→ 换 BtnSmall。
3. 表格行内「删除」→ 换 BtnSmall，**保留 `Foreground="{StaticResource CritBrush}"`**（红色警示语义不动）。

### 3.6 `Views/DossierDrawer.xaml`（1 处）

补全面板头的展开/收起按钮：锚点 `Content="{Binding CompletionToggleText}"` → 换 BtnSmall，保留 `MinHeight="32"` 与 `HorizontalAlignment="Right"`。

### 3.7 `Views/MiniPanelWindow.xaml`（1 处）

约 23 行的 `BtnLink` 按钮 → 换 BtnSmall，其余属性原样。

### 3.8 `Views/Dialogs/NextStepsEditor.xaml`（1 处）

「+ 添加一条」→ 换 BtnSmall，保留 `MinHeight="40"` 与 `HorizontalAlignment="Left"`。

### 3.9 `Views/Dialogs/NewItemDialog.xaml`（1 处）

AI 建议条「采纳」（`Grid.Column="1"`）→ 换 BtnSmall，保留 `MinHeight="40"`。

## 四、排版层级改动（3 处）

### 4.1 设置页「同步」卡键值对收紧（`Views/SettingsPage.xaml`）

锚点：`<Grid Margin="0,20,0,0">` 内含「状态 / 最后成功 / 本轮计数」三个 StackPanel 的 Grid。把：

```xml
<Grid.ColumnDefinitions>
    <ColumnDefinition Width="*"/>
    <ColumnDefinition Width="*"/>
    <ColumnDefinition Width="*"/>
</Grid.ColumnDefinitions>
```

改为：

```xml
<Grid.ColumnDefinitions>
    <ColumnDefinition Width="200"/>
    <ColumnDefinition Width="240"/>
    <ColumnDefinition Width="*"/>
</Grid.ColumnDefinitions>
```

三组内容左对齐收紧，不再随窗宽均分散开。该 Grid 内其它元素不动。

### 4.2 时间流元信息行「待补全」chip 对齐（`Views/TimeStreamPage.xaml`）

锚点：`Text="待补全"` 文本外层 `Border`（`Background="{StaticResource CritBgBrush}" CornerRadius="4" Padding="6,1"`）。把 `Padding="6,1"` 改为 `Padding="7,1"`，与同行 `KindChip` 高度对齐。只此一处。

### 4.3 层级确认（无代码改动，目检项）

`SectionHeader` 升到 15px 后，以下区段头应明显大于卡内正文：工作台「待补全」、待办「已逾期/今天/未来/无时间」「已完成」、问题库「未闭环问题墙/统计/已闭环档案」、时间流日期分组头。如目检发现某处因此换行/错位，停下来上报，不要自行加样式压回去。

### 4.4 下一步行高统一（`Views/TimeStreamPage.xaml` + `Views/TodoPage.xaml`）

1. 时间流：锚点 `Text="{Binding NextActionText}"` 所在 TextBlock（Grid 双列、首列 `Text="下一步"`，卡内②号位），`LineHeight="22"` 改为 `LineHeight="20"`，与①原文行高一致。
2. 待办管理：锚点同上结构的 TextBlock（`Visibility="{Binding HasChecklist, Converter={StaticResource BoolToVisibilityInvert}}"` 的单条模式 Grid 内），该 TextBlock 当前**无** `LineHeight`，加上 `LineHeight="20"`。
CR-009 分条模式的徽标行不动。

### 4.5 工作台待补全卡行距与层级（`Views/WorkbenchPage.xaml`）

锚点：待补全队列卡片 DataTemplate 内（含 `Text="{Binding MissingText}"` 与 `Text="{Binding SuggestionSourceLabel}"`）：

1. 红字警示行 `TextBlock`（`Text="{Binding MissingText}"`，Foreground CritBrush）：`Margin="0,6,0,0"` 改为 `Margin="0,8,0,0"`。
2. 建议行 `StackPanel`（`Orientation="Horizontal" Margin="0,3,0,0"`，内含 `SuggestionSourceLabel`）：`Margin="0,3,0,0"` 改为 `Margin="0,5,0,0"`。
3. 「规则建议」前缀 `TextBlock`（`Text="{Binding SuggestionSourceLabel}"`）：**删除** `FontWeight="SemiBold"` 一个属性，其余（FontCaption、Ink3）保留——建议来源是弱信息，与标题同重会造成层级混乱。

### 4.6 不改项复核（无代码改动，防越界）

- 警示红长句整条红（「未填写 —— 写清由谁、在何时、完成什么」）：不改。
- 卡片正文 `MaxWidth="{StaticResource TextMaxWidth}"`：不改。
- 时间流元信息行 6 元素的字号差异（chip 11 / 元文本 12）：不改，仅 4.2 统一 chip 高度。

## 五、禁做事项

- 不改 `Btn` / `BtnPrimary` / `BtnIcon` / `NavItem` / `FilterCombo` / `FilterTextBox` 等既有样式。
- 不改任何页面布局结构（列宽、Grid 定义除 4.1 外、ItemsControl 模板结构）。
- 不给行内按钮加图标、不换强调色、不调卡片阴影圆角。
- 不顺手「优化」其它看着不顺眼的地方——本单以外的问题记录下来报回，不要顺手改。

## 六、验证（全部通过才算完）

1. `dotnet build`（site-windows 根目录）：0 警告 0 错误。
2. 静态自查：`Grep "BtnLink" src/SiteWindows.App/Views/` 结果应为 0 行；`Grep "BtnRow|BtnToggle" src/SiteWindows.App/Views/` 结果应为 0 行。
3. 截图目检（1440×900 与 1920×1080 两档，用副本库 `--db "D:\CCSwitch\claude\site-console\data\验收副本\console.db"`）：
   - 工作台（含提醒栏有数据状态）：打开/推迟/完成是三个描边小按钮，间距均匀；待补全卡红字警示行与灰字建议行间距分明，「规则建议」前缀不再加粗；
   - 待办管理：行尾「打开 →」有按钮形状，批量条「清除选择」有按钮形状；标题与下一步行距同时间流一致（均 20）；
   - 时间流：随手记卡「升格 →」有按钮形状，日期分组头明显大于卡片正文；①原文与②下一步行高一致；
   - 问题库：四个「切表格」是描边小开关，区段头拉开层级；
   - 周期规则：编辑/删除有按钮形状，删除仍为红字；
   - 设置与同步：状态/最后成功/本轮计数三组左对齐收紧，1920 下不再散开；
   - 两档宽度下无错位、无文字被截断。
   截图工具可用 `D:\CCSwitch\claude\site-console\tmp-capture.ps1`（注意：启动前确认无其它 SiteWindows 实例在跑，单实例 Mutex 会让新进程静默退出；页面 key：workbench/stream/todo/issues/calendar/recurrence/settings）。
4. 逐文件 `git add` 后单一提交，前缀 `[UI]`，提交信息写「行内按钮形状化 + 区段层级收紧」。

## 七、上报格式

完成后报回：改动文件清单、build 结果、静态自查 grep 结果、截图清单（文件路径）。遇本单未覆盖的歧义，停下来问，不要自行决定。
