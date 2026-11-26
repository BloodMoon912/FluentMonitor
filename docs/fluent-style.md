# Fluent 樣式層 —— 照著 Salyts/Taskbar-Fluent-Media-Player 寫

本專案的每一個 WinUI 3 表面（設定視窗、詳情浮窗、右鍵選單）都只從
`src/UI/SystemUi/FluentStyle.cs` 取樣式，不自己寫顏色、圓角、字級或動效曲線。
這個檔照 [Salyts/Taskbar-Fluent-Media-Player](https://github.com/Salyts/Taskbar-Fluent-Media-Player)
（Windhawk mod，MIT，v1.7.1，單檔 `taskbar-fluent-media-player.wh.cpp`，29812 行）逐項搬過來；
每個值在註解裡都留了它的來源函式，可以一行一行對回去。

## 1. 為什麼要有這一層

參考實現在 `explorer.exe` 內用 Direct2D 自繪它的工作列卡片，只有設定視窗是 XAML Islands。
本專案相反：工作列覆蓋層是原生 D2D（`src/UI/TaskbarWindow.cs`，跟參考同樣的繪製方式），
三個 WinUI 3 表面則是真正的 WinUI 控制項。所以「照它的樣式」在本專案等於：

- **顏色**：參考的 `Fluent()` 九色表，一字不改。
- **度量**：參考建卡片／列／按鈕／輸入框時的圓角、內距、行高、字級、分隔線透明度。
- **機制**：參考自己載入 ControlTemplate 的做法（VisualStateManager 狀態、BottomEdge 漸層描邊、
  83 ms 背景過渡），而不是叫 WinUI 的預設樣式再調資源鍵。
- **動效**：參考的時長與曲線，且一律受系統「動畫效果」開關閘門（`SystemEffects.AnimationsEnabled`）。

## 2. 令牌對照表

| 參考（`taskbar-fluent-media-player.wh.cpp`） | 本專案 | 值 |
|---|---|---|
| `struct FluentColors` / `Fluent()`（24514–24533） | `FluentStyle.Palette`（`FluentPalette`） | 深色：stroke 白 0x12、strokeEdge 白 0x18、strongStroke 白 0x8B、fill 白 0x0F、fillHover 白 0x15、fillPressed 白 0x08、subtleHover 白 0x0F、subtlePressed 白 0x0A、inputFocus `#1F1F1F`；淺色：黑 0x0F／黑 0x29／黑 0x72／白 0xB3／`#F9F9F9` 0x80／`#F9F9F9` 0x4D／黑 0x09／黑 0x06／`#FFFFFF` |
| `MakeCard()`（28325） | `Card()` / `CardFill()` / `CardStroke()` | 圓角 8、1 px 邊框、`Padding(14,4,14,4)`、`Margin(0,0,0,4)`；Mica 上 fill = 淺 白 0xB3／深 白 0x0D，無 Mica 時 `#FBFBFB`／`#2B2B2B`；邊框 = 淺 黑 20／深 白 24 |
| `MakeRow()`（26101） | `Row()` / `AddRow()` | `MinHeight 44`、`Padding(4,6,4,6)`、兩欄各 `1*`、控制項垂直居中靠右（只有 Combo／Slider／非窄 Text 用 Stretch）；說明文字 12 px、`Opacity 0.6` |
| 卡片行分隔線（28435） | `Separator()` / `RowSeparator()` | 1 px，淺 黑 14／深 白 18 |
| 頁標題（28363–28366） | `PageTitle()` | 28 pt SemiBold、`Margin(0,4,0,14)` |
| 區段標題（28406–28410） | `SectionHeader()` | 14 pt SemiBold、`Margin(2,24,0,8)`；頁面主開關關閉時 `Opacity 0.45` |
| 頁面入場（28355 `EntranceTransitions(16)`） | `StaggerIn(panel, 24)` | `EntranceThemeTransition { IsStaggeringEnabled, FromVerticalOffset }` |
| `BottomEdgeBrush(edge, rest, edgePx)`（24542） | `BottomEdge(edge, rest, edgePx = 1.0)` | `LinearGradientBrush` + `MappingMode=Absolute` + `StartPoint(0,0)→EndPoint(0,edgePx)` + `ScaleY=-1, CenterY=0.5`，兩個 stop 都在 offset 1 |
| `StyleButton(b, look)`（24586） | `StyleButton()` / `TextButton()` | 圓角 4；Standard = fill 底 + `BottomEdge(strokeEdge, stroke, 1)` 1 px；Subtle = 透明無邊。模板內含 VisualStateManager：PointerOver→hover、Pressed→pressed + 描邊換 stroke + 內容 0.79、Disabled→內容 0.36 |
| `StyleAccentButton(b)`（24660） | `AccentButton(text)` | 強調色底、`Contrast()` 前景、圓角 4、`Padding(11,6,11,7)`、按壓縮放 0.97／100 ms，放開回 1.0／160 ms |
| `MakeIconButton(glyph, name)`（24722） | `IconButton(glyph, tooltip)` | `FontIcon` 14 px、Standard 樣式、`Height 32`、`Padding 0`、`HorizontalAlignment.Stretch`、ToolTip + AutomationProperties.Name |
| `StyleTextBox(tb, multiline)`（24613） | `StyleTextBox()` | `MinHeight 32`、`Padding(10, 0/6, 8, 0/6)`、圓角 4、fill 底、`BottomEdge(strongStroke, stroke, 1)`；hover→fillHover、取得焦點→inputFocus 底 + `BottomEdge(accent, stroke, 2)` + 邊框 `(1,1,1,2)` |
| `BrushFadeXaml()`（24142） | `BrushFadeXaml()` | `<Border.BackgroundTransition><BrushTransition Duration="0:0:0.083"/></Border.BackgroundTransition>`，動畫關閉時為空字串 |
| `SetButtonLabel`／`FlashCheckMark`／`FlashButtonLabel`（24697–24749） | 同名三個 helper | 文字換行居中；動作完成後換成 `\uE73E` 或結果字樣，1.5 s 後還原 |
| `MakeActionContextMenuItem()`（10234–10265）＋`ShowMediaContextMenu()`（10334–10556） | 列規格原樣照抄，表面改成島內原生 `MenuFlyout`（`SystemMenu` + `MenuHost`） | 列：12 px `FontIcon`（`g_settings.buttonIconSize` 預設值）、勾選在圖示槽顯示 `\uE73E`、子選單 chevron、分隔線；尺寸：32 DIP 列高、24 DIP 圖示槽、12 DIP 左右內距、4 DIP 面板內距、圓角 8 —— 全部照 `MenuFlyoutItem` 的度量和參考的列構造。**表面**是島內原生 `MenuFlyout`：島只是 1×1 錨點，flyout 必須 `ShouldConstrainToRootBounds = false` 才出得去（語言／字體大小兩個子選單要飛出島），代價是框架把選單的壓克力換成不透明 `FallbackColor`（[#9521](https://github.com/microsoft/microsoft-ui-xaml/issues/9521)）—— 本機反正不畫材質（§4），沒有損失 |
| 迷你播放器（1793、11554–12090） | `MiniRadius 6`／`MiniTitleSize 16`／`MiniArtistSize 13`／`MiniCaptionSize 11`／`MiniRowHeight 48` | 詳情浮窗用這一套語言 |
| `AccentBrush()`／`AccentForegroundBrush()`（23937–23941） | `Accent()`／`Contrast()` | 預設強調色 `#66CFFD`（參考 `accentColor = "102 207 253"`），前景黑或白由 WCAG 相對亮度決定 |

度量常數集中在 `FluentStyle` 前段：`PageMargin(28,16,28,28)`、側欄 `NavPaneWidth 240`／`NavStep 40`／
`NavItemHeight 36`／pill `3×16`、控制項高 32、卡片圓角 8、控制項圓角 4、字級 28/14/13/12/11。

## 3. 按鈕模板：為什麼是 XamlReader 而不是資源鍵

參考的 `StyleButton()` 把 ControlTemplate 字串載入後自己設定底色與狀態色，因為 Windows 內建的
Button 模板不管 `Background` 寫什麼，hover／press 一律刷成灰色。本專案照做：

1. 內建與參考同構的模板字串（透明 `Grid` 掛 `CommonStates`，`Border` 綁
   `Background/BorderBrush/BorderThickness/CornerRadius`，`ContentPresenter` 用
   `Margin="{TemplateBinding Padding}"`）。
2. 載入前把 `HOVER`／`PRESSED`／`PRESSEDEDGE`／`FADE` 換成本主題的 `#AARRGGBB`（等同參考的
   `XamlColor()` + `ReplaceAll()`），同一份字串在深色／淺色各載一次（鍵 = 主題 + look）。
3. 主題切換時清掉模板快取（參考也按 `[light][look]` 快取）。
4. 模板載入失敗才退回 WinUI 內建模板 + 輕量樣式資源鍵，並 `Logger.WarnOnce("fluent-button-template", …)`。
   `FluentStyle.Preflight()` 在 `WinUi.EnsureStarted()` 內跑一次，啟動時印一行
   `FluentStyle：按鈕模板預檢 標準=True 輕量=True 背景漸變FADE=True`，所以走哪條路不必開視窗猜。

## 4. 各表面用到什麼

- **設定視窗**（`WinUiWindow` + `SettingsUi`）：240 px 自建側欄 + `PageMargin(28,16,28,28)` 內容區；
  頁與頁之間淡出換頁、頁內卡片 `StaggerIn`；卡片／列／分隔線／Expander 全走本層令牌。
- **詳情浮窗**（`DetailWindowUi` + `DetailFlyoutHost` + `DetailKit` + `DetailPages`／`DetailPages2`）：
  迷你播放器語言（圓角 6 內嵌卡、16/13/11 三級字、48 行高），頁面樹只建一次，每 tick 只改 `Text` 與進度條。
  表面是**島內框架 flyout**，跟右鍵選單同源（同一支 `MenuHost` 開的島、同一組 flyout brush，深色就是 `#2C2C2C`），
  內容 `Background = null`，平板由 presenter 畫。**島放大成彈窗本身**（`constrain = true`）：浮窗沒有子選單，
  所以島可以等於版面，彈窗、TOPMOST、keep-out（`_detail.Hwnd` 就是島 HWND）都回到手上；light-dismiss 吃島的
  `WM_ACTIVATE`／`WA_INACTIVE`，釘選時由 `Closing` 取消掉。視窗不再掛 backdrop：本機任何視窗 backdrop 都不渲染
  （設定窗 Mica 取樣均勻 `#202020`，DWM 材質與 accent 都試過），那才是浮窗跟選單差一階的原因。
  代價：已釘選的浮窗不能再被滑鼠拖動（popup 的視窗不是我們的），位置一律由覆蓋層推算。
- **右鍵選單**（`SystemMenu` 內容模型 + `MenuHost` 島 + 框架 `MenuFlyout`）：列規格照參考（12 px 圖示、
  勾選在圖示槽、32 DIP 列高、子選單 chevron、分隔線）。表面是**島內原生 `MenuFlyout`**：`MenuHost` 開一個
  1×1 的 `HwndSource`（`WS_POPUP|WS_CLIPCHILDREN|WS_CLIPSIBLINGS`、`WS_EX_TOOLWINDOW`、`RootVisual = Brushes.Black`）
  承載 `DesktopWindowXamlSource`，`SystemMenu` 把 flyout `ShowAt` 到島裡那個 1×1 錨點。
  **flyout 必須 `ShouldConstrainToRootBounds = false`** —— 選單有兩個子選單（`App.xaml.cs:758` 語言、
  `:765` 字體大小），約束在島內會被切掉；島因此只是錨點，選單幾何交給 WinUI（別再用 presenter 量測去撐島，
  那條路走過：量得到 137x448 px，子選單還是出不去）。代價是那個模式框架把選單的壓克力換成不透明
  `FallbackColor`（[#9521](https://github.com/microsoft/microsoft-ui-xaml/issues/9521)）。
  本機（26H2 26300）反正拿不到材質：設定窗自己的 Mica 取樣是均勻 #202020、`DWMWA_SYSTEMBACKDROP_TYPE` 讀回 3、
  accent policy 回成功而畫面沒有模糊、`DWMWA_BORDER_COLOR(34)` 被回絕（`0x80070057`），所以「平面」不是選單的
  形狀問題（細節 gotchas §53.4）。light-dismiss 自己裝：Esc 立即關，以及全放開後的第一次按下落在島外就關
  （`GetAsyncKeyState` 邊緣偵測；`MenuHost.TryTakeFocus()` 走 `AttachThreadInput` 拿前景 —— 提權視窗的
  `SetForegroundWindow` 直接被拒，但島本身不必搶前景）。
- **設定視窗的標題列**（`WinUiWindow`）：參考讓材質一路到視窗頂端（`HideTitleBarText` 29078–29087
  ＋ `ApplyMica` 29136–29152），所以這裡把 `AppWindowTitleBar` 的填色全部設為透明、只留主題前景與
  hover／press 底色，Mica 就會穿過標題列；**不要**再把標題列填成 `windowColor`（243 243 243／32 32 32），
  那會變成一條不透明的實色橫條，使用者會直接看出「標題列不是 Mica」。
- **工作列覆蓋層**（`TaskbarWindow`）：原生 D2D 自繪，與參考實現同一種繪製方式；它的底色每個 tick
  從工作列採樣（`SampleTaskbarBackdropColor`），不是固定色塊，因此不屬於本樣式層。

## 5. 已知限制（別假裝已經對齊的部分）

1. **TextBox 與 ToggleSwitch 走輕量樣式資源鍵**，不是自載模板：值與參考一致（底 fill、hover
   fillHover、focus inputFocus、底邊 1 px→2 px 強調色、圓角 4），但 WinUI 的 TextBox 模板還綁著刪除鍵、
   選取握把等部件，硬換模板風險大於收益。
2. **空間蒙版、模糊封面、專輯封面 morph** 這類媒體播放器視覺在本專案沒有對應物（本專案畫硬體指標），
   因此沒有搬。
3. **WPF 表面不遷**：`HistoryWindow`、`ConsentDialog`、崩潰對話框、托盤菜單、`AlreadyRunningDialog`、
   `StartupGuideWindow` 仍是 WPF + iNKORE Fluent 2（AGENTS.md 的界線），參考實現裡也沒有對應視窗。
4. **觀感驗收靠人**：本層保證顏色／度量／狀態機制的來源；字重、對比、材質合成仍要人眼在實機確認
   （見 AGENTS.md「UI 測試是使用者的工作」）。
