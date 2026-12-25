# FluentMonitor

**繁體中文** ｜ [English](README.en.md)

常駐 Windows 工作列的即時效能監控工具。覆蓋層嵌入工作列，點擊項目開啟詳情窗，
顯示裝置與各行程的即時資料。

<p align="center">
  <img src="assets/header.png" alt="FluentMonitor 26.12.26">
</p>

- **版本**：26.12.26
- **平台**：Windows 10 1809 以上 / Windows 11（x64）
- **介面語言**：繁體中文、简体中文、English

## 下載

免安裝版：下載 `FluentMonitor-26.12.26-x64.zip`，解壓到任意資料夾（例如 `D:\Apps\FluentMonitor`），
執行 `FluentMonitor.exe`。

- 壓縮檔約 21 MiB，解壓後約 22 MiB。
- 需先安裝 [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0)（x64）與
  [Windows App Runtime 1.8](https://learn.microsoft.com/windows/apps/windows-app-sdk/downloads)。
- 程式以管理員權限執行，第一次啟動會詢問一次，同意後記在程式資料夾的 `settings.yaml`。
- 移除方式：結束程式，刪除整個資料夾。

## 畫面

<p align="center">
  <img src="docs/images/overlay.png" alt="工作列覆蓋層">
</p>

工作列覆蓋層顯示 CPU、GPU、記憶體、磁碟與網路；點擊任一欄開啟對應的詳情窗。

<table>
  <tr>
    <td align="center"><img src="docs/images/detail-cpu.png" alt="CPU 詳情" width="250"><br><b>CPU</b></td>
    <td align="center"><img src="docs/images/detail-memory.png" alt="記憶體詳情" width="250"><br><b>記憶體</b></td>
    <td align="center"><img src="docs/images/detail-disk.png" alt="磁碟詳情" width="250"><br><b>磁碟</b></td>
  </tr>
  <tr>
    <td align="center"><img src="docs/images/detail-gpu.png" alt="GPU 詳情" width="250"><br><b>GPU</b></td>
    <td align="center"><img src="docs/images/detail-network.png" alt="網路詳情" width="250"><br><b>網路</b></td>
    <td align="center"><img src="docs/images/settings.png" alt="設定" width="250"><br><b>設定</b></td>
  </tr>
</table>

詳情窗共五頁，每頁包含趨勢圖與高佔用行程，且不使用捲軸。詳情與媒體浮窗採 Windows 11 開始選單風格壓克力材質（`DesktopAcrylicKind.Base`）與分區卡片（媒體浮窗展開歌詞／佇列抽屜時支援捲動），設定視窗則使用系統 Mica 材質。

<p align="center">
  <img src="docs/images/menu.png" alt="右鍵選單" width="220">
</p>

右鍵選單：浮動模式（開啟時顯示「浮動選項」子選單：置頂顯示、貼邊隱藏、全螢幕時隱藏）、精簡模式、圖示化精簡標籤、顯示媒體條、顯示歌詞條、桌面音樂條、圖示分隔線（啟用時顯示新增／移除項目）、監控歷史、設定、有可用更新（偵測到新版本時顯示）、結束。

## 使用

- **左鍵點圖磚** → 開啟該項目的詳情窗（趨勢圖 + 高佔用行程）；點擊工作列媒體區開啟獨立媒體浮窗。
- **右鍵** → 選單。
- **拖動覆蓋層** → 換位置；設定 → 外觀 可切換到懸浮模式。
- **全域快捷鍵**：`Ctrl+Alt+Shift+S` 開啟設定、`Ctrl+Alt+Shift+F` 切換懸浮模式。
- 只允許一個實例；第二次啟動會把要求轉給執行中的實例（`--show-settings` / `--quit` /
  `--reset-floating`）。

## 功能

### 系統效能監控
- **CPU**：使用率、目前頻率、行程數、執行緒數、控制代碼數、執行時間、封裝功耗、核心電壓、
  風扇轉速、溫度，以及各行程 CPU 佔用。
- **記憶體**：使用中（已壓縮）、可用、已提交 / 上限、已快取、分頁集區、非分頁集區，
  以及各行程記憶體佔用。
- **磁碟**：依實體磁碟分開採集——名稱、類型（SSD / HDD / NVMe）、使用率、讀寫速度、
  平均回應時間、溫度、已用 / 總容量，以及各行程讀寫速度。
- **GPU**：多 GPU 分別採集——使用率、溫度、功耗、風扇轉速、負載類型、專用 / 共用記憶體，
  以及各行程的 GPU 使用率與負載類型。
- **網路**：依網卡分開採集——即時上 / 下傳速率、連線類型、協商速率、本機與公網 IPv4/IPv6、
  本機與公網延遲，以及各行程即時網速。
- **監控歷史**：每分鐘聚合成一筆（平均 / 最高 / 最低），可查 1 小時 / 6 小時 / 24 小時 / 7 天，
  明細寫入 `history\yyyy-MM-dd.csv`，保留 30 天。

### 工作列媒體與同步歌詞（預設整合，可獨立開關）
- **雙來源自動切換**：優先透過 Named Pipe 連線 MusicBee 橋接外掛（內建一鍵安裝／更新，提供高解析封面與即時「正在播放」佇列），未開啟時無縫回退 Windows SMTC。
- **固定寬度零跳動歌詞條**：支援同目錄 `.lrc`、FLAC / MP3 內嵌歌詞優先讀取與 LRCLIB 線上後備（含磁碟快取）、雙語雙行顯示、歌名／歌手／歌詞 `Loop` / `Bounce` 跑馬燈捲動，以及無歌詞或暫停 5 秒後的低耗電顏文字待機動畫。
- **獨立媒體浮窗（Mini Player）**：Windows 11 開始選單風格壓克力表面，提供專輯封面、可拖曳進度條、播放控制、多來源切換、釘選拖曳與可展開之同步歌詞／MusicBee 播放清單抽屜。
- **自由擺放與原生讓位**：監控／媒體／歌詞支援 6 種區塊排序，並在 Windows 11 置中工作列透過官方 XAML Diagnostics TAP 支援「開始按鈕右側」原生讓位。

### 桌面音樂條（Desktop Audio Visualizer，預設關閉零常駐）
- **桌面背景層嵌入**：以獨立 STA 透過 `WS_EX_NOREDIRECTIONBITMAP` + D3D11 + Direct2D + DirectComposition `Present(0, 0)` 嵌入 `WorkerW`（位於桌面圖示後方），完全滑鼠穿透、相容 Wallpaper Engine、全螢幕雙次防抖自動隱藏，並支援 60 ms 單獨重啟覆蓋層、D3D11 WARP 優先渲染與待機釋放發光緩衝。
- **指定應用程式音訊觸發**：支援「全部音訊」、「白名單」、「黑名單」與「跟隨目前播放軟體」四種過濾模式；Windows 11 原生採 `VIRTUAL_AUDIO_DEVICE_PROCESS_LOOPBACK` 行程樹真隔離擷取，舊版系統自動回退工作階段峰值門控；使用 MusicBee WASAPI Exclusive / ASIO 模式時，亦可透過外掛直接擷取 BASS PCM 音訊（並保留頻譜回退）。
- **13 種視覺風格與 9 種色彩模式**：內建 13 種頻譜風格（經典長條、山脈、鏡像、波形、呼吸、點陣、峰值帽、分段 LED、平滑面積、倒影、放射環、膠囊、示波器）與 9 種色彩模式（含垂直漸層、彩虹光譜與專輯封面即時取色），支援選用 Direct2D 高斯霓虹發光。
- **雙層自動增益（AGC）與無聲淡出**：2048 點 Radix-2 FFT（32 對數頻段）、Soft-Knee `tanh` 壓縮與 Spectral Flux 瞬態鼓點增強，提供「關閉／柔和／動態／強勁」四檔 AGC 與無聲平滑淡出／待機模式。

### 工作列美化增強（Windows 11 統一 TAP v7，預設關閉零常駐）
- **工作列時鐘自訂**：零 Windhawk、零 PDB 下載，直接驅動全螢幕系統工作列時鐘；支援純本機日期／時間／秒數／星期／週數／多時區格式語法、工具提示附加或取代，以及上下兩行獨立字型、字級、字重、色彩、對齊、間距與行高，關閉或斷線即時完整還原。
- **工作列圖示分隔線**：透過 `explorer.exe` 內 `IPinManagerInterop3` 一鍵釘選窄版圖示分隔線；支援寬度、旋轉角度、亮度、不透明度與自訂 `.ico`、直立工作列自動 90° 旋轉、隱藏 hover 背景與 Tooltip，並以 `.FMSEP8F3.` 擁有權標記確保清理時絕不誤刪其他釘選。

### 其他
- 深色 / 淺色主題、圖示化精簡標籤（以小圖示取代 CPU／RAM／GPU／磁碟文字標籤，縮減監控寬度約 35%）、三種語言（繁體中文／简体中文／English）、四段字體大小、自訂取樣間隔、合併相同程式、結束行程、開機自動啟動，以及直連 GitHub Releases 的應用程式內自動更新（強制 `.zip.sha256` 校驗與保留設定檔）。

## 系統需求與限制

- Windows 10 1809 以上或 Windows 11，x64（工作列開始按鈕右側讓位、時鐘自訂、圖示分隔線與 Process Loopback 需 Windows 11）。
- 需安裝 .NET 8 Desktop Runtime（x64）與 Windows App Runtime 1.8；兩者都不隨 Windows 提供，
  缺少其一時程式無法啟動。
- 程式一律以管理員權限執行（行程網路資料來自 SRUM，磁碟讀寫來自效能計數器）。
- Mica / Desktop Acrylic 材質需要 Windows 11 22H2 以上；不可用時自動退回不透明的 Fluent 表面。
- CPU 溫度與風扇轉速來自 LibreHardwareMonitor 感測包（按需載入，經 PawnIO 存取）；
  未載入時溫度顯示 `--`，其餘功能不受影響。
- 部分資料來自未文件化的 API，Windows 更新後可能需要調整。
- 公網 IP 與延遲、線上歌詞（LRCLIB）與自動更新檢查可各自於設定關閉（關閉後不發起對應對外請求）。
- 釋出檔沒有數位簽章，SmartScreen 會顯示「不明的發行者」。

## 專案結構

```
src/
  App.xaml(.cs)          進入點：提權閘門、單實例 mutex、右鍵選單、設定寫回
  AppSettings.cs         settings.yaml 的模型
  Logger.cs              日誌（logs/FluentMonitor-<date>.log，保留 7 天）
  VersionInfo.cs         對外版本字串（讀 AssemblyInformationalVersion）
  StartupTask.cs         開機自動啟動（工作排程器）
  Localization/          Loc（id → 字串）、lang/*.yaml 載入、XAML 擴充與視覺樹翻譯
  Sampling/              SystemSampler 與各 Sampler；Sensors/ 是按需載入的感測包
  History/               每分鐘聚合與 CSV 落地
  Update/                GitHub Releases 應用程式內自動更新與 SHA-256 校驗
  Media/                 MusicBee Named Pipe 橋接、SMTC、本機／LRCLIB 歌詞引擎
  AudioViz/              桌面音樂條（WASAPI Process Loopback、FFT/AGC、WorkerW D2D/DComp）
  TaskbarTweaks/         工作列時鐘格式化／控制器、工作列圖示分隔線產生器／控制器
  Interop/               P/Invoke（視窗、DWM、SRUM、NVML、磁碟效能計數器、WASAPI）與崩潰追蹤
  UI/                    TaskbarOverlayManager / TaskbarWindow / MediaTaskbarWindow / TaskbarSpacerClient、
                         SystemUi/（WinUI 3 詳情窗、媒體浮窗、設定窗、MicaSurface / AcrylicSurface、右鍵選單）
  Bench/                 記憶體量測基準工具
lang/                    zh-CN.yaml、zh-TW.yaml、en.yaml（三檔 key 集合必須一致）
docs/                    gotchas / architecture / fluent-style / settings-plumbing / scroll-stack / memory-measurement / release
tools/                   pack.ps1、sign.ps1、TaskbarTap/（Win11 XAML TAP v7 C++ DLL）、
                         MusicBeeBridge/（MusicBee 外掛）、make-icon.py 等
assets/                  logo 與 README 圖片
```

## 建置

需要 .NET SDK（8.0 或更新）：

```powershell
dotnet build -c Debug
bin\Debug\net8.0-windows10.0.19041.0\win-x64\FluentMonitor.exe
```

程式執行中會鎖住輸出檔，建置前先讓它結束（程式每秒檢查 `shutdown.sentinel`）：

```powershell
New-Item bin\Debug\net8.0-windows10.0.19041.0\win-x64\shutdown.sentinel -ItemType File -Force
```

建置若回報成功但 `FluentMonitor.dll` 的時間戳沒變，代表增量判定跳過編譯，改用 `-t:Rebuild`。

### 打包

```powershell
pwsh -File tools\pack.ps1
```

`tools/pack.ps1` 會先自動建置原生 `FluentMonitor.TaskbarTap.dll`，再執行 Release 發佈並產出 `dist/FluentMonitor-<version>-x64.zip` 與 `.sha256` 校驗檔。
圖示由 `tools/make-icon.py` 從 `assets/logo.png` 產生 `assets/logo.ico`（16–256 px）。

## 發版流程

1. 改 `FluentMonitor.csproj` 的 `<Version>`（四段，例如 `26.12.26.0`）與
   `<InformationalVersion>`（例如 `26.12.26`）。
2. 在 `CHANGELOG.md` 最上方寫 `## v<InformationalVersion>` 段落。
3. 推送 `v<InformationalVersion>` tag，由 GitHub Actions 自動打包並建立 Release。

## 參考與致謝

感謝以下開源專案、社群模組與服務在架構設計、介面語言與功能實作上提供的啟發與參考：

### 核心監控與介面基礎
- [原 TaskMonitor](https://github.com/linesoft2/TaskMonitor)（双霖 / LineSoft）— 本專案原始上游分支
- [TrafficMonitor](https://github.com/zhongyang219/TrafficMonitor) — 工作列效能監控互動參考
- [LiteMonitor](https://github.com/Diorser/LiteMonitor) — 精簡監控介面與感測參考
- Windows 工作管理員 — 系統資源取樣與計算方式
- [iNKORE.UI.WPF.Modern](https://github.com/iNKORE-NET/UI.WPF.Modern) — WPF Fluent 現代控制項與主題
- [YamlDotNet](https://github.com/aaubry/YamlDotNet) — `settings.yaml` 與多語系檔案序列化
- [LibreHardwareMonitor](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor)（MPL-2.0）— 按需載入之硬體溫度與感測包
- [PawnIO](https://pawnio.eu/) — 硬體感測核心驅動存取介面

### 媒體歌詞、桌面音樂條與工作列增強功能參考
- [Taskbar-Fluent-Media-Player](https://github.com/Salyts/Taskbar-Fluent-Media-Player)（Salyts，MIT）— 工作列媒體與同步歌詞條、獨立 Mini Player 浮窗與 Fluent 2 視覺樣式設計參考
- **Desktop Audio Visualizer**（Salyts，[Windhawk Mods](https://github.com/ramensoftware/windhawk-mods)）— 桌面音樂條基礎視覺風格、專輯封面飽和度色彩萃取與 `WorkerW`／Wallpaper Engine 相容呈現參考
- [TranslucentTB](https://github.com/TranslucentTB/TranslucentTB)（`ExplorerTAP`）— Windows 11 官方 XAML Diagnostics TAP 注入、執行緒模型與生命週期管理參考
- [Taskbar Clock Customization](https://github.com/ramensoftware/windhawk-mods/blob/main/mods/taskbar-clock-customization.wh.cpp)（m417z，[Windhawk Mods](https://github.com/ramensoftware/windhawk-mods)）— 工作列時鐘格式佔位符、多時區與樣式自訂設計參考
- **Taskbar Icon Separators**（Meteoni，[Windhawk Mods](https://github.com/ramensoftware/windhawk-mods)）— 工作列圖示分隔線捷徑釘選與窄寬視覺樣式設計參考
- **Windows 11 Taskbar Styler / Taskbar Margin**（[Windhawk Mods](https://github.com/ramensoftware/windhawk-mods)）— Windows 11 工作列 XAML 視覺樹結構與原生讓位參考
- [LRCLIB](https://lrclib.net/) — 線上同步歌詞查詢 API
- [MusicBee](https://getmusicbee.com/) — MusicBee 外掛介面（`MusicBeeInterface`）

## 授權

本專案由 [原 TaskMonitor](https://github.com/linesoft2/TaskMonitor) 分支獨立而來，改名 FluentMonitor。

原版 Copyright © 2026 双霖 (LineSoft)。本分支的修改 Copyright © 2026 BloodMoon912。

依 [Apache License 2.0](LICENSE) 授權使用。
