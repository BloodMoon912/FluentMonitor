## v26.12.26

### 最佳化

 1. **全面降低常駐 CPU、GPU 與工作管理員「電源用量」（從「非常高」降至「非常低／低」）**：
    - **桌面音樂條硬體加速＋半解析度光暈**：將 60 FPS 桌面音樂條改回優先使用硬體 D3D11（失敗才回退無執行緒池 WARP），霓虹光暈改為 1/2 解析度離屏目標搭配 `D2D1_GAUSSIANBLUR_OPTIMIZATION_SPEED` 與 `D2D1_BORDER_MODE_HARD`（像素工作量降為 1/4、前景維持原生銳利度），並於無圓角 LED 時直接呼叫 `FillRectangle` 與快取筆刷色值；`PacerThreadLoop` 改為事件喚醒消除靜音 20 ms 空轉。
    - **低頻工作列覆蓋層零 WARP 執行緒池**：`TaskbarWindow` 與 `MediaTaskbarWindow` 建立 WARP 裝置時加入 `D3D11_CREATE_DEVICE_PREVENT_INTERNAL_THREADING_OPTIMIZATIONS`，直接省去 32 條常駐軟體光柵化執行緒，並將低頻計時器改為 `SetCoalescableTimer` 合併喚醒。
    - **工作列媒體／歌詞跑馬燈離屏快取**：於切歌上傳封面時一次性預烘焙抗鋸齒圓角（移除每幀 `CreateRoundedRectangleGeometry`＋`PushLayer`）；超寬歌名與歌詞採離屏 `ID2D1Bitmap1`（`CachedTextStrip`）快取、常態 30 FPS 整數像素步進與單槽異動重繪（懸停／換句過渡維持 60 FPS、靜止 0 FPS）。
    - **事件驅動 WASAPI 擷取＋幀對齊 SIMD FFT＋MusicBee 二進位橋接（`mb_FluentMonitorBridge.dll` v1.5.0）**：Device 與 Process Loopback 優先啟用官方 `AUDCLNT_STREAMFLAGS_EVENTCALLBACK`（靜音 0% CPU）；FFT 依目標幀率對齊並以 `Vector<float>` 向量化；MusicBee 僅在獨佔模式（Loopback 連續無聲 ≥ 600 ms）時按需切換零配置二進位 PCM 訊框（`spectrum=2`，完整向下相容 v1.4.0 JSON），非獨佔模式零 Pipe PCM 流量。
    - **詳情專屬採樣按需閘門＋選擇性 LHM 更新＋執行緒級 EcoQoS**：工作列待機態僅保留總覽指標、60 秒歷史曲線與 24 小時紀錄，跳過 NTQSI 進程遍歷（並釋放 1–2 MiB 複用緩衝）、SCM、PDH `\GPU Engine(*)`、記憶體細節、ICMP Ping、Clash HTTP 與 LHM 主機板 SuperIO／硬碟 SMART（並關閉無用之 `IsMemoryEnabled`）；點開或釘選詳情窗時即時喚醒 Prime 並於 ~350 ms 補齊速率；背景採樣與網路執行緒套用 Windows 11 執行緒級 EcoQoS（`SetThreadInformation(ThreadPowerThrottling)`）。

### 新增

 1. **桌面音樂條精準矩形遮蔽暫停與鎖屏暫停**：新增「設定 → 桌面音樂條 → 效能與省電 → 視窗遮擋時暫停」（`audioVisualizer.pauseWhenOccluded`，預設開啟），仿 Lively Wallpaper 9 道頂層視窗過濾管線（含 `DWMWA_CLOAKED` 排除其他虛擬桌面、`DWMWA_EXTENDED_FRAME_BOUNDS` 扣除陰影與 64-bit 16×4 網格並集覆蓋）搭配 `SessionSwitch` 鎖屏事件，桌面音樂條被不透明視窗完全覆蓋時自動同步暫停渲染、WASAPI 擷取與 MusicBee 推流，露出後即時恢復（含三語本地化字串）。

### 修復

 1. **修復按需採樣下詳情浮窗（尤以 GPU／網路頁）高佔用程序列遭裁切的問題**：將 `DetailWindowUi.FitToContent` 由一次性 `_fitChecked` 改為動態自適應——內容增高永遠即時展開、縮矮需待開窗後收到新快照滿 1.2 秒並連續 2 tick 確認（保護短螢幕分節模式不被誤縮），並為 `DetailWindowHost` 新增 `ResizeInPlace` 使釘選浮窗原位調整高度不跳回工作列。
 2. **修復 `SystemSummarySampler` 關閉時未釋放 PDH Query 句柄之洩漏**。

## v26.12.25

### 新增

 1. **MusicBee 獨佔模式（WASAPI Exclusive / ASIO）桌面音樂條直連支援（`mb_FluentMonitorBridge.dll` v1.4.0）**：
    - 新增 `BassAudioTap` 直接從 MusicBee 內部 BASS 混音器擷取原始 32-bit 浮點 PCM（含 WASAPI/ASIO 輸出佇列延遲補償），透過既有 Named Pipe 按需推送至 `AudioCaptureEngine`，匯入與非獨佔 WASAPI Loopback 完全相同的 2048 點 FFT、雙層 AGC 與示波器管線，徹底解決獨佔模式無聲與官方頻譜 API 左右頻段嚴重失衡問題。
    - 若目標環境無法綁定 BASS 混音器，自動無縫回退 `NowPlaying_GetSpectrumData(float[2048])` 備援路徑。

### 修復

 1. **修復 .NET 8 CoreCLR `0x80131506`（`ReversePInvokeBadTransition`）閃退**：停用 `CrashTrace` 以託管委派註冊 `AddVectoredExceptionHandler(1, ...)`，避免執行緒在 Cooperative GC 模式下觸發例外時觸發 CoreCLR Reverse P/Invoke 狀態檢查強制終止行程；保留執行緒步驟／訊息軌跡與 `AppDomain.UnhandledException` 託管崩潰回報。
 2. **修復 `AudioVizInterop` 共享 RCW 提早釋放風險**：將 `TryActivateAudioClient`、`TryGetSessionPeak`、`ActivationCompletionHandler` 與 `GetDeviceFriendlyName` 統一改用 `Marshal.GetUniqueObjectForIUnknown` 建立獨立 RCW。
 3. **修復詳情與媒體浮窗於工作列／Alt+Tab 閃現與系統轉場疊影**：強制設定 `WS_EX_TOOLWINDOW` 與 `DWMWA_TRANSITIONS_FORCEDISABLED`，並微調開始選單風格滑出曲線。

### 最佳化

 1. **降低桌面音樂條與媒體浮窗常駐記憶體**：桌面音樂條優先採用 WARP D3D11 並於靜音時釋放離屏光暈目標、僅在專輯配色模式時解碼取色；媒體浮窗隱藏時即時釋放高清封面位圖與播放清單節點，並縮減歌詞記憶體快取上限。

## v26.12.24

### 新增

 1. **工作列時鐘自訂（Taskbar Clock Customization）**：
    - 共用單一官方 Windows 11 XAML Diagnostics TAP v7（管道 `\\.\pipe\FluentMonitor.TaskbarTap.v7`），零 Windhawk、零 PDB 下載、零二進位 Hook；預設關閉（零常駐開銷），不啟動計時器亦不注入 TAP。
    - 支援純本機日期／時間／星期／週數／多時區格式語法（`%time%`/`%timeN%`、`%date%`/`%dateN%`、`dateLocale`、`%weekday%`/`%weekday_num%`、`%weeknum%`/`%weeknum_iso%`、`%dayofyear%`、`%timezone%`、`%time_tzN%`/`%date_tzN%`/`%weekday_tzN%`、`%newline%`/`%n%`、`showSeconds` 與工具提示 `Append`/`Replace`），無任何對外網路請求。
    - 支援上下兩行獨立樣式（隱藏、文字色彩、對齊、字型、大小、字重、斜體、寬度、字元間距、行高）與 `StackPanel` 最大寬度／行距；透過 `RegisterPropertyChangedCallback` 與重入防護穩定攔截系統刷新，關閉或管線斷線時即時完整還原。
    - 新增 WinUI 3 設定分頁「工作列時鐘」，提供即時格式預覽與語法速查。
 2. **工作列圖示分隔線（Taskbar Icon Separators）**：
    - 經由統一 TAP v7 在 `explorer.exe` 行程內呼叫 `IPinManagerInterop3` 自動釘選／取消釘選窄版分隔線捷徑（惰性 `systray.exe` 捷徑搭配含 `.FMSEP8F3.` 擁有權標記的 `PKEY_AppUserModel_ID`，刪除前嚴格核驗絕不誤刪其他釘選）。
    - 支援 4 幀多尺寸 DIB `.ico` 自動生成或自訂 `.ico`、寬度、旋轉角度、亮度、不透明度（設定頁滑桿帶 350 ms 節流防閃爍）、直立工作列自動 90° 旋轉、置中對齊與隱藏 hover 背景／Tooltip。
    - 新增 WinUI 3 設定分頁「圖示分隔線」，開啟時亦於右鍵選單提供快速「新增／移除最後一條」；工作列分隔線本體右鍵改顯示單一「移除分隔線」。正常退出保留已釘選順序，關閉總開關或移除全部時才自動取消釘選並清檔。
 3. **桌面音樂條手動重啟覆蓋層**：
    - 「設定 → 桌面音樂條」新增「重啟音樂條覆蓋層」按鈕，跨螢幕／DPI 變更或畫面異常時可於 60 ms 內單獨重建覆蓋層視窗，不動主程式亦不中斷音訊擷取。

### 修復

 1. **修復桌面音樂條調整設定時出現不透明純黑背景矩形**：嵌入 `WorkerW` 視窗改採 `WS_EX_NOREDIRECTIONBITMAP`（取代 `WS_EX_LAYERED` + `LWA_ALPHA=255`），徹底避免縮放時 USER/DWM 重配 GDI 重定向表面造成 DirectComposition 後方疊出黑底。
 2. **最佳化桌面音樂條霓虹發光顯存管理**：將離屏光暈資源預備與釋放移至 `BeginDraw()` 之前（`PrepareFrameResources`），關閉發光效果時即時釋放離屏位圖與高斯模糊特效。

### 變更

 1. **統一 TAP v7 多檔建置與打包**：`tools/TaskbarTap/build.ps1` 改為 WRL/ABI（`TaskbarTap.cpp`）與純 C++/WinRT（`TapClock.cpp`、`TapSeparators.cpp`）分檔編譯；`tools/pack.ps1` 自動掃描 `tools/TaskbarTap` 全部 `.cpp`/`.h`/`.def` 時間戳決定重編。
 2. 完整補齊工作列時鐘與圖示分隔線之 `zh-TW`／`zh-CN`／`en` 三語本地化字串（各新增 131 行），並同步更新 `AGENTS.md` 與 `docs/`。

## v26.12.23

### 新增

 1. **桌面音樂條（Desktop Audio Visualizer）**：
    - 以獨立 STA 與高精準渲染節拍執行緒直接嵌入桌面 `WorkerW` 圖層（位於圖示後方，相容 Windows 10／Windows 11 24H2–26H2 與 Wallpaper Engine），採 D3D11 + Direct2D + DirectComposition `Present(0, 0)` 低延遲呈現、滑鼠穿透、全螢幕雙次防抖自動隱藏、Explorer 重啟自癒與 `DeviceLost` 原地重建。
    - 預設關閉（零常駐開銷），可透過右鍵選單或「設定 → 桌面音樂條」一鍵開啟，背景面板預設**全透明**。
 2. **指定應用程式音效觸發**：
    - 支援「全部音訊」、「白名單」、「黑名單」與「跟隨目前播放軟體」四種過濾模式。
    - Windows 11 原生採用 `VIRTUAL_AUDIO_DEVICE_PROCESS_LOOPBACK`（多行程混音與單一黑名單 `EXCLUDE` 模式，含行程樹去重與 `IAgileObject` 非同步啟用回呼）；不支援之系統自動無縫回退 `IAudioSessionManager2` + `IAudioMeterInformation` 工作階段閘門。
 3. **13 種視覺風格與 9 種色彩模式**：
    - 內建 13 種音樂條風格（經典長條、鏡像、對稱、點陣、波形、階梯、峰值帽、分段 LED、平滑面積、倒影、放射環、膠囊、示波器）。
    - 內建 9 種色彩模式（含垂直漸層、彩虹，並直接串接 `MediaController` 專輯封面取色），支援選用之 Direct2D 高斯霓虹發光效果。
 4. **雙層自動增益（AGC）與無聲平滑淡出**：
    - 採 2048 點 Radix-2 FFT（32 對數頻段、Hann 窗函數）、雜訊閘門、Soft-Knee `tanh` 壓縮與 Spectral Flux 瞬態鼓點增強；支援「關閉／柔和／動態／強勁」四檔 AGC 模式與目標高度調整，大音量不易爆頂、小音量亦能保持靈動。
    - 支援無聲時平滑淡出（預設）或維持待機微幅長條。
 5. **專屬 WinUI 3 設定頁面與三語本地化**：
    - 新增「設定 → 桌面音樂條」分頁，提供即時播放中音訊工作階段清單（含 Playing 標示與手動 `.exe` 加入）、WinUI 3 `ColorPicker` 與雙向 Hex 色碼輸入，並完整補齊 `zh-TW`／`zh-CN`／`en` 三語字串（各 122 鍵）。

## v26.12.22-FixUI

### 變更

 1. **詳情與媒體浮窗全面升級為 Windows 11 開始選單風格**：
    - 新增 `AcrylicSurface`（`DesktopAcrylicController` + `DesktopAcrylicKind.Base`），保留系統原生深／淺色配方並恆持 `IsInputActive = true`（失焦與釘選皆保持通透毛玻璃；關閉透明效果或 Win10 自動退回樹內不透明系統表面）；徹底移除原本疊在 Mica 上導致偏平灰的 `LayerOnMicaBaseAlt` 蓋層。
    - 統一工作列間距為 `12 DIP`（與開始選單及 Phone Link 面板齊平），進出動效依工作列四方位（下／上／左／右）自適應滑動，並於頂層繪製 `1 px` 中性柔亮圓角內邊框。
    - 5 個系統監控詳情頁（CPU／記憶體／磁碟／GPU／網路）的圖表、裝置／指標、高佔用程序改以微透明圓角分區卡片呈現；行程列新增柔和圓角 hover 回饋與 `Tabular` 等寬數字對齊，並精煉圖表高度與列距維持無捲軸自適應。
    - 音樂／歌詞浮窗移除遮擋專輯封面右上角的黑底釘選膠囊，將同步歌詞與播放清單整合進圓角分區卡片。
    - 兩類浮窗底部共用 `44 DIP` 開始選單微暗頁尾操作列：詳情浮窗左放狀態／取樣週期（極矮螢幕自動切換為內嵌分節翻頁），右放「釘選 / 開啟工作管理員 / 開啟設定 / 釘選時關閉」；音樂浮窗左放「播放來源切換」，右放「釘選 / 開啟媒體設定 / 釘選時關閉」；釘選態不再於頂部長出 `32 DIP` 標題帶，改支援從頁首／頁尾空白處原生拖曳視窗。

### 修復

 1. 修復浮窗內子彈層（如頁尾播放來源選單、高佔用程序右鍵結束選單）點擊時誤觸外部點擊關閉的問題（放行本行程 `PopupWindowSiteBridge`）。
 2. 修復詳情浮窗切換指標頁面時未重置分節翻頁暫存狀態的問題。
 3. 補齊頁尾快捷操作三語本地化字串（`detail.window.taskmgr.tooltip`、`detail.window.settings.tooltip`），並修正 `en.yaml` 中 `detail.window.close.tooltip` 誤植為 `"Off"` 之處。

## v26.12.22

### 修復

 1. **修復全螢幕退出與開啟開始功能表後音樂／歌詞消失的問題**：移除具黏滯性的 `SHQueryUserNotificationState(QUNS_BUSY)` 隱藏判定，改以 `Shell_TrayWnd` 可見性與螢幕交集判斷工作列是否隱藏；並於 `MediaTaskbarWindow` 加入子視窗可見性與 Win11 兄弟視窗（`DesktopWindowContentBridge` 等）Z-order 自癒機制及歌詞父視窗不變量檢查，確保進出全螢幕或切換開始功能表後穩定恢復顯示。
 2. **修復 MusicBee 橋接外掛「正在播放」清單順序不同步（v1.2.1）**：改為優先透過 `NowPlayingList_GetListFileUrl` 讀取與 `NowPlayingList_GetCurrentIndex()` 完全一致的即時佇列順序，並於點擊清單跳播（`playIndex`）後立即推送最新狀態。

### 變更

 1. 清理工作列歌詞條停用左鍵點開浮窗後殘留的無用懸停狀態程式碼，消除建置警告。
 2. `tools/pack.ps1` 打包發佈前自動建置原生 `FluentMonitor.TaskbarTap.dll`，確保 GitHub Release 壓縮包完整附帶「開始按鈕右側」原生讓位支援。

## v26.12.21

### 新增

 1. **工作列媒體與同步歌詞條**：以 WARP Direct2D + DirectWrite + DirectComposition 獨立繪製並與效能監控列自動協調保留寬度（支援 6 種區塊自由排序），優先透過 Named Pipe 連線 MusicBee 橋接外掛（附帶一鍵安裝／更新）並自動無縫回退 Windows SMTC。
 2. **獨立 WinUI 3 媒體浮窗（Mini Player）**：統一採用 `MicaSurface` 材質，提供封面、進度列跳轉、播放控制、右上角釘選、多來源切換與可展開之同步／雙語歌詞與 MusicBee 播放清單抽屜；支援本機 `.lrc`／FLAC／MP3 內嵌歌詞、LRCLIB 線上後備與磁碟快取。
 3. **歌名／歌手捲動模式切換**：支援長歌名與播放者獨立捲動，並可於「設定 → 媒體與歌詞」切換「循環捲動（Loop）」與「來回捲動（Bounce）」。
 4. **無歌詞顏文字待機動畫**：歌詞區為空、純音樂或暫停超過 5 秒後自動平滑淡入低耗電顏文字賣萌待機動畫（區分播放中與暫停兩種狀態，跟隨系統動效與避讓規則）。
 5. **全浮窗開始選單式動效**：系統監控詳情窗與媒體浮窗統一採用整窗向上滑入展開、向下滑出收起的動效。

### 變更

 1. **工作列媒體懸停與漸變透明最佳化**：收緊懸停播放控制鈕尺寸並於按鈕左側套用精準的目標座標系漸變遮罩，減少遮擋範圍並自然淡出歌名與歌手。
 2. **歌詞與顏文字字級與捲動節奏調整**：適度放大工作列單行／雙語歌詞與顏文字字級以提升可讀性，並加快超寬歌詞的起動與捲動速度，避免單句唱完仍未捲完。
 3. 新增工作列原生空間協調（`TaskbarTap` / `TaskbarLayoutCoordinator`）與「媒體與歌詞」設定分頁及右鍵子選單（三語完整對齊）。

### 修復

 1. 修復點擊已開啟浮窗對應的工作列按鈕時，因輕觸關閉與點擊切換競態而重新播放開啟懸停動畫的問題，現在再次點擊會直接平滑收起。
 2. 修復工作列長歌名因計時器被每幀重置而無法捲動，以及 Direct2D `OpacityBrush` 遮罩偏移導致覆蓋範圍過大的問題。
 3. 修復 MusicBee 進度封包清空播放佇列、純文字歌詞未顯示及快速切歌封面競態等問題。

## v26.12.1

### 新增

 1. **應用程式內自動更新**：直連 GitHub Releases（`BloodMoon912/FluentMonitor`），支援啟動約 15 秒後單次背景自動檢查（可於「設定 → 一般」開關，檢查後立即釋放連線，無常駐記憶體開銷）。
 2. 右鍵選單與「設定 → 關於」提供新版通知、即時下載進度條、可取消下載與更新說明（Release Notes）檢視；下載後強制校驗 `.zip.sha256` 與主程式雜湊並做 Zip Slip 防護，交由 `--apply-update` 安全覆寫、保留 `settings.yaml`／`logs/`／`history/` 且支援失敗回滾與直接重啟提權。

### 變更

 1. 工作列覆蓋層改用 WARP 軟體 D3D11 裝置（失敗才回退硬體），不常駐 GPU 驅動 DLL 與驅動執行緒池；WPF 設為 `SoftwareOnly` 軟體渲染。
 2. iNKORE WPF 主題資源（`WpfThemeLoader`）與 WinUI 3 核心改為按需初始化，詳情浮窗隱藏時複用視窗殼並即時釋放材質，大幅降低閒置與重複開合後的常駐記憶體。

### 修復

 1. 修復工作列覆蓋層重建時 `DCompositionCreateDevice` 參考計數未釋放與 `deviceContext` 未關閉導致的 COM 物件／執行緒永久洩漏。
 2. 修復 `MicaSurface.ThemeSource` 在隱藏／釋放時未解除事件訂閱導致的記憶體洩漏。
 3. 定期清理各行程採樣器已結束 PID 的路徑快取，並於退出時完整釋放 PDH／NVML／LHM 等原生資源。

## v26.11.2

### 變更

 1. 記憶體優先的 GC 設定：非並行 GC（`ConcurrentGarbageCollection=false`）＋ `System.GC.ConserveMemory=5`。
    同機 `settle` 劇本量測，閒置 private WS 由 191 MB 級降到 133 MB 級；兩項都沒有讓
    `% Time in GC` 漲超過 2 個百分點、也沒有讓 UI 最大停頓漲超過 20 ms。
 2. 啟動預熱只保留 WinUI 核心與控制項樣式，五個頁面樹不再於啟動時建立：閒置少 4.8 MB，
    第一次點開詳情浮窗多約 18 ms（302.8 → 321.2 ms 中位數）；預熱本身由 108.8 ms 降到約 45 ms。
 3. 詳情浮窗關閉時銷毀 WinUI 視窗（原本只是隱藏）：每次開合殘留由 2–3 MB 降到約 0.6 MB。
 4. 行程圖示快取加上限並在關窗時清空；Mica 控制器在浮窗隱藏時釋放。
 5. 記憶體量測改由旗標檔驅動（`memory-bench.flag`），正式使用時完全不啟用。

### 新增

 1. 詳情浮窗跟隨系統深／淺色**即時**切換：原本只在建立時讀一次登錄檔，現在收到系統色彩
    變更就重讀主題並換材質與畫刷（含 `UISettings.ColorValuesChanged` 監聽）。
 2. Mica 材質之上的原生內容層改在視覺樹內繪製，深色下與系統原生設定窗並排只差 1 級、
    淺色差 2 級（同機同秒截圖實測，方法與數據見 `docs/gotchas.md` §64）。
 3. 內建記憶體基準與量測工具：`tools/memory-bench.ps1`（閒置／首次點開／長跑劇本）與
    `tools/restore-personalization.ps1`（量測後還原主題與透明效果）。

### 修復

 1. 詳情窗關閉後殘留的 WinUI 合成資源：關窗即 `Dispose()`，不再留一扇隱藏視窗。
 2. Mica 控制器的主題改取自視窗**實際**主題，不再只跟 app 級開關，避免材質與頁面主題不一致。
 3. 行程圖示與 Mica 控制器在視窗關閉／隱藏時一併釋放，長時間使用不再單向累積。

## v26.11.1

### 變更

 1. 專案自 TaskMonitor 獨立，改名 **FluentMonitor**：命名空間、組件名、視窗類名、mutex、
    日誌前綴、排程工作名與三份語言檔全部同步。
 2. 版本改為 26.11.1（csproj 的 `<Version>` 仍是四段數字 26.11.1.0）。
 3. 圖示換新：`assets/logo.ico` 由 `tools/make-icon.py` 從 `assets/logo.png` 產生 16–256 px 多尺寸。
 4. README 重寫為正體中文與 English 兩份（`README.md` / `README.en.md`），圖片取自實機截圖。
 5. 只保留免安裝版：不再發佈安裝程式與解除安裝程式，專案內的 `installer/` 一併移除，
    README 與發版說明改成「解壓即用」。
 6. 發佈改為**框架相依版**（`--self-contained false` + `WindowsAppSDKSelfContained=false`）：
    執行時交給系統的 .NET 8 Desktop Runtime 與 Windows App Runtime 1.8，程式資料夾從 753 個檔案
    （283 MiB）降到 **17 個檔案（22 MiB）**，zip 從 129.7 MiB 降到 **約 21 MiB**。
 7. 專案移到位於 `D:\Workspace\FluentMonitor` 的正式目錄，並以獨立 repo 發佈。

### 新增

 1. 詳情浮窗改為真正的 WinUI 3 視窗 + 原生 Mica 材質（`MicaSurface` + 材質之上的
    `LayerFillColorDefault` 原生層），與系統原生視窗同一色調。

### 修復

 1. 詳情窗比系統原生窗暗約 11 級（材質之上缺原生層；補上後差距降到 1.5% 以內）。
 2. 去邊框會連帶刪掉 DWM 圓角、1 px 高光邊與陰影，且 client 尺寸少算 31 px 標題列高度；
    改為保留邊框並用 ClientToScreen 反推視窗位置。
 3. 開著的詳情窗換頁時整窗消失（COMException 0x800F1000：釘選按鈕跨頁重用）。
 4. 右鍵選單快速連按會重複 ShowAt，且舊選單的 Closed 回呼會把新選單關掉。
 5. 詳情窗內容被裁切：密度迭代只走兩檔就宣告成功、最後仍夾到可用高度；改為走到最後一檔、
    真的不足時分節呈現，換頁後再量一次。
 6. 右鍵選單在詳情窗（TOPMOST）覆蓋的區域被判定成外部點擊，連帶誤關或誤判命中。
 7. 發佈版（`dotnet publish`）沒有帶上 `FluentMonitor.pri`，WinUI 找不到
    `ms-appx:///Microsoft.UI.Xaml/Themes/themeresources.xaml`，所有 WinUI 控制項退化成無樣式方塊
    （右鍵選單因此變成純文字方塊）。建置流程改成把 PRI 一併複製到發佈目錄。
 8. 首次啟動的語言：`settings.yaml` 還寫著 `uiLanguage` 之前一律退回簡體，全新解壓的資料夾在繁中
    系統上引導窗與提權詢問都是簡體。改為用系統 UI 語言判定（`Loc.SystemCode()`）。
 9. 網路詳情頁「連線」顯示簡體「有线」：`NetInfoSampler` 直接寫死字面值、繞過 `Loc`；改用
    `Loc.T("detail.net.connection.wired")`。設定頁 Clash「測試連接」的六種結果字串同樣改走語言檔。
10. 啟動引導窗每次開啟都在日誌留下三筆「缺少本地化 id」警告：XAML 的 `{loc:Tr}` 已解析過，
    建構子又對已翻譯的字串呼叫一次 `Loc.T`；移除重複翻譯。

## v2027.11.18.BM

### 新增

 1. 多語言：簡體中文 / 繁體中文 / English，語言檔獨立為 `lang/*.yaml`，程式以 id 取字串。
 2. 監控歷史：CPU、記憶體、磁碟、GPU、網路等指標每分鐘聚合，可查 1 / 6 / 24 小時與 7 天。
 3. CPU 溫度與風扇轉速（LibreHardwareMonitor 感測包，按需載入，不拖慢啟動）。
 4. GPU 功耗、核心頻率、風扇轉速與顯存佔用（NVML）。
 5. 磁碟顯示已用／總容量，同一行只用一種單位。
 6. 詳情頁字體大小（小 / 標準 / 大 / 特大）。

### 改進

 1. 任務列排列改為量測文字決定欄寬（不再用手工常數），預留最寬值避免每秒重設視窗。
 2. 同一裝置的使用率與溫度合併成一個「圖磚」：一個標題、兩列數值、整欄一個可按區、整欄高亮。
 3. 項目順序改到設定頁，六張卡片一張一個圖磚，一次拖動帶兩列。
 4. 分割線預設關閉，圖磚與獨格內部不再畫中線。
 5. 五個詳情頁的統計區統一為兩欄版式，放大字體不再互撞。

### 變更

 1. 版本號改為 `2027.11.18.BM`（csproj 的 `<Version>` 仍為 `2027.11.18`，Win32 檔案版本必須是四段數字）。
 2. 移除啟動時檢查更新、更新源設定與更新提示對話框。
 3. 「關於」頁的倉庫與致謝連結改指向本 fork（BloodMoon912/FluentMonitor）。
 4. 釋出改用 `tools/pack.ps1` 打包，附 SHA-256 校驗檔與可選的 Authenticode 簽名。

### 修復

 1. 主機板 SuperIO 的 CPU 風扇與溫度完全讀不到（感測器群組沒有收 `HardwareType.SuperIO`）。
 2. SSD 溫度顯示 94°C 之類的假值（`Warning`/`Critical` 門檻被當成量測值）。
 3. 磁碟分頁切換後選中項目跳回第一塊。
 4. 記憶體分頁集區／非分頁集區在 360 DIP 寬度被裁切。
 5. 右鍵選單、設定頁、關於頁與冷啟動指南仍有未在地化的簡體字串。
# 更新日志

## v2026.11.7.1

### 新增

 1. 适配 Windows 11 26H2 垂直任务栏。
 2. 增加结束进程功能。
 3. 支持在任务栏/悬浮窗口直接显示 GPU 温度。
 4. 优化设置界面显示效果。
 5. 支持在多个屏幕上显示，支持同时适配不同屏幕的 DPI。
 6. 新增第一次启动时的引导页。
 7. 支持调整任务栏/悬浮窗口元素展示顺序。
 8. 支持关闭任务栏/悬浮窗口的分割线。
 9. 支持在第二次启动时提示软件已启动，并指出窗口位置。
 10. 新增紧凑模式，在垂直任务栏上尤其适用。

### 修复

 1. 修复嵌入任务栏偶发失败。
 2. 修复可能导致系统 SRUM API 崩溃的问题。
 3. 修复设置窗口和右键菜单偶现冻结的问题。

## v2026.9.30.1

- chore: 发布 v2026.9.30.1
- chore: 删除软件中Win10兼容性问题的表述
- chore: 更新readme
- feat: 更新检查失败重试一次
- feat: 支持windows11垂直任务栏
- refactor: 使用AI优化整体代码
- chore: 优化一处设置文案
- feat: 兼容Win10
- feat: 悬浮模式
- chore: README.md的refs.中加入DirectN
- fix: 显卡设备变动导致程序崩溃 close #5
- fix: 未开启小组件时偶现仍预留小组件 close #3
- chore: 优化AGENTS.md和代码注释
- chore: update taskbar window

## v2026.8.2.1

- chore: convert header picture to WebP
- feat: first commit.
