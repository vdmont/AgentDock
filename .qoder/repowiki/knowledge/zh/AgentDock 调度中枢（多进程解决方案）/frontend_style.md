## 1. 使用的系统与方法

AgentDock 的前端是一个 **WinUI 3 (Windows App SDK) C#/.NET 11** 桌面应用（`src/AgentDock.App/`）。它**不使用任何 CSS、SCSS、Tailwind 或 Web 前端工具链**——仓库中不存在 `*.css` / `*.scss` / `tailwind.config.*` 等文件，样式完全由 XAML 与 WinApp SDK 原生的资源字典（ResourceDictionary / ThemeResource）驱动。

因此，对 `frontend_style` 这一类别来说，本仓库的“样式”即：XAML 标记语言 + WinUI 3 控件 + 系统主题资源引用。

## 2. 关键文件

| 文件 | 作用 |
|---|---|
| `src/AgentDock.App/App.xaml` | 应用级 `Application.Resources.ResourceDictionary`，仅合并了 `Microsoft.UI.Xaml.Controls` 的 `XamlControlsResources`，未注册自定义主题色或全局样式。 |
| `src/AgentDock.App/MainPage.xaml` | 主窗口 UI，定义了两栏布局（Agent 列表 + 活动流），大量使用 `ThemeResource` 引用系统配色。 |
| `src/AgentDock.App/TrayStatusControl.xaml` | 托盘弹出面板；显式设置 `<ElementTheme>Dark</ElementTheme>`，固定宽度 360 DIP，通过 `ms-appx:///Assets/AppIcon.ico` 获取图标。 |
| `src/AgentDock.App/MainWindow.xaml(.cs)` | 顶层宿主窗口，承载亚克力（acrylic）背景与 DWM 圆角。 |
| `src/AgentDock.App/SettingsPage.xaml(.cs)` | 设置页（含自动启动、自启动选项等开关）。 |
| `src/AgentDock.App/TracePage.xaml(.cs)` | 拓扑追踪页。 |
| `src/AgentDock.App/app.manifest` | 应用清单与视觉样式入口。 |

## 3. 架构与约定

- **XAML-first、零 CSS**：所有视觉布局与配色都在 XAML 中声明。`MainPage.xaml`、`TrayStatusControl.xaml`、`MainWindow.xaml`、`SettingsPage.xaml`、`TracePage.xaml` 分别对应独立的窗口/用户控件，构成应用的完整视图层级。
- **配色来自系统主题资源**：几乎不写硬编码颜色，而是使用 `{ThemeResource ...}` 与 `{StaticResource ...}` 访问 WinApp SDK 提供Brush，例如：
  - 填充：`AccentFillColorDefaultBrush`、`LayerFillColorDefaultBrush`、`CardStrokeColorDefaultBrush`
  - 文本：`TextFillColorSecondaryBrush`
  - 这些资源在 `App.xaml` 中被 `XamlControlsResources` 注入，无需自行声明。
- **深色模式为默认基调**：`TrayStatusControl.xaml` 通过 `<ElementTheme>Dark</ElementTheme>` 强制托盘弹窗为深色；其他页面未显式指定则跟随系统。
- **卡片化布局**：内容区统一用 `Border CornerRadius="18"` + `Background={ThemeResource LayerFillColorDefaultBrush}` + `BorderBrush=CardStrokeColorDefaultBrush` + `Padding` 组合成圆角卡片风格。
- **字号与字重有明确档位**：标题常用 `FontSize=22, SemiBold`，副标题/标签使用 `FontSize=12~17`，正文多为 15。间距集中在 `RowSpacing`、`ColumnSpacing`、`Spacing` 上（常见值 6/8/12/14/16/24）。
- **图标与资源路径**：图标走 WinApp SDK 打包资源协议 `ms-appx:///Assets/AppIcon.ico`（`Assets` 目录目前为空，实际图标由构建/发布流程或 MSIX manifest 注入）。
- **托盘弹窗与主窗口的材质区分**：`TrayStatusControl.xaml` 注释明确指出：宽度由外层无边框窗口决定（360 DIP）、高度随内容自适应；材质与圆角由窗口本身的系统亚克力 + DWM 圆角提供，内部不再绘制多余边框以避免“卡片套卡片”。这是该模块最明确的样式设计约定。
- **响应式策略**：未使用媒体查询或适配层，而是采用 XAML `Grid` + `ColumnDefinition` + `Auto/*` 尺寸（如 `MainPage.xaml` 右侧列宽固定 `330`，左侧 `*` 撑满），依赖 WinUI 3 原生的 DPI 缩放能力；窗口大小由宿主窗口与 `RequestedTheme` 控制。

## 4. 已观察到的规则与约束

以下规则可从现有源码直接观察到其实现方式，属于被实际执行的约定：

1. **样式只允许写在 XAML 中**，不允许引入 `.css` / `.scss` / Tailwind——仓库中确实没有任何此类文件，全部视觉定义集中在 XAML。
2. **调色必须通过 `{ThemeResource ...}` 访问 WinApp SDK Brush**（如 `LayerFillColorDefaultBrush`、`CardStrokeColorDefaultBrush`、`TextFillColorSecondaryBrush`），而非直接使用十六进制色。代码中出现的极少数硬编码色仅限功能性用途：连接状态点 `#94A3B8` 与按钮前景 `White`。
3. **托盘弹出层强制浅色背景 + 暗色字体环境**：`TrayStatusControl` 显式设置 `ElementTheme.Dark`，并依赖外部无边框窗口提供亚克力+DWM 圆角。
4. **卡片区域统一圆角 18**：`MainPage.xaml` 左右两栏均使用 `CornerRadius="18"` 的 `Border` 包裹。
5. **`App.xaml` 中的 `ResourceDictionary.MergedDictionaries` 仅保留 `XamlControlsResources` 一个条目**，没有自定义主题词典（源码中仍留有 `<!-- Other merged dictionaries here -->` 占位注释，但未被使用）。

由于该项目是纯 WinUI 3 桌面应用，`frontend_style` 的实际范畴非常窄——本质上就是“XAML + WinApp SDK 原生主题资源”，不存在跨前端框架的公共样式约定可供汇总。