# FluentMonitor

**繁體中文** ｜ [English](README.en.md)

工作列常駐的即時效能監控。覆蓋層直接貼進 Windows 工作列，點任一圖磚就展開五頁原生 Mica 詳情窗；
資料同時覆蓋「裝置」與「行程」兩個層面，從 CPU 到各行程的即時網速都在同一個畫面裡。

<p align="center">
  <img src="assets/header.png" alt="FluentMonitor 26.11.1">
</p>

- **版本**：26.11.1
- **平台**：Windows 10 1809 以上 / Windows 11（x64）
- **介面語言**：繁體中文、简体中文、English

## 下載與安裝

只提供**免安裝版**。下載 `FluentMonitor-26.11.1-win-x64.zip`，解壓到任意資料夾（例如 `D:\Apps\FluentMonitor`），
直接執行 `FluentMonitor.exe`。

- 壓縮檔約 **21 MiB**，解壓後約 **22 MiB**（**17 個檔案**）。
- 這是**框架相依版**：不含 .NET 與 Windows App SDK 執行時，需要電腦上先有
  [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0)（x64）與
  [Windows App Runtime 1.8](https://learn.microsoft.com/windows/apps/windows-app-sdk/downloads)
  （下載 `windowsappruntimeinstall-x64.exe` 安裝即可）。兩者都缺時程式不會啟動。
- 程式執行時會自行提權（行程網路資料來自 SRUM、磁碟讀寫來自效能計數器，都需要管理員權限）：
  第一次啟動會詢問一次，同意後記在程式資料夾的 `settings.yaml`。
- 要移除程式：結束它，然後刪掉整個資料夾即可，登錄檔不留東西。

> **為什麼只有 17 個檔案？** 執行時交給系統：.NET 8 與 Windows App SDK 由上面兩個執行時提供，
> 程式資料夾只放 `FluentMonitor.exe`／`FluentMonitor.dll`（第三方套件如 LibreHardwareMonitor、
> WebView2 已用 Costura 內嵌進 dll）、`FluentMonitor.pri` 與幾個 bootstrap／loader。
> 若你的環境不能安裝執行時，可自行改成自帶版：`dotnet publish -r win-x64 --self-contained true`
> 再加 `-p:WindowsAppSDKSelfContained=true`，代價是 241 MiB、399 個檔案。

## 畫面

<p align="center">
  <img src="docs/images/overlay.png" alt="工作列覆蓋層">
</p>

**工作列覆蓋層**：每個圖磚是一張卡片，同一裝置的「使用率 + 溫度」共用一個標題、上下兩列數值，
整欄只有一個可按區。欄寬由量測文字決定，數字從 9% 變 10% 不會讓覆蓋層抖動。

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

**詳情窗**是真正的 WinUI 3 視窗：原生 Mica 材質（桌布色透過材質上屏）、圓角與 1 px 高光邊、
標題列按鈕、頁內零捲軸——內容一律壓進可用高度，高度真的不足時改成「分節」呈現，
而不是把資料藏進捲軸。Mica 不可用時自動退回不透明的 Fluent 表面，不會用半透明或桌布截圖冒充。

<p align="center">
  <img src="docs/images/menu.png" alt="右鍵選單" width="220">
</p>

**右鍵選單**是系統原生 MenuFlyout：浮動模式、置頂顯示、貼邊隱藏、全螢幕時隱藏、精簡模式、
語言、字體大小、監控歷史、設定、結束。子選單（語言 / 字體大小）可正常飛出，
點其他程式視窗會自動收合。

## 使用

- **左鍵點圖磚** → 開啟該項目的詳情窗（趨勢圖 + 高佔用行程）。
- **右鍵** → 系統選單。
- **拖動覆蓋層** → 換位置；設定 → 外觀 可切到「懸浮模式」（不嵌入工作列的自由卡片）。
- **全域快捷鍵**：`Ctrl+Alt+Shift+S` 開啟設定、`Ctrl+Alt+Shift+F` 切換懸浮模式。
- 程式只允許一個實例；第二次啟動會把要求轉給執行中的實例（`--show-settings` / `--quit` /
  `--reset-floating`）。

## 功能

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
- **其他**：深色 / 淺色主題、三種語言、四段字體大小、取樣間隔、合併相同程式、結束行程、
  開機自動啟動。

## 系統需求與限制

- Windows 10 1809 以上或 Windows 11，x64。
- **.NET 8 Desktop Runtime（x64）** 與 **Windows App Runtime 1.8**：Windows 本身不附帶這兩者
  （Windows 只自帶 .NET Framework 4.8.1；Windows App Runtime 只在裝過 WinUI 3 應用、或較新的
  Windows 組建以 CBS 形式內建時才有）。缺其中一個，程式在啟動前就會失敗。
- 程式**一律以管理員權限執行**：行程網路資料來自 SRUM、磁碟讀寫來自效能計數器，都需要提權。
  免安裝版解壓即可使用，安裝與否與權限無關。
- 原生 Mica 材質需要 Windows 11 22H2 以上；較舊系統或材質不可用時自動退回不透明的 Fluent 表面。
- CPU 溫度 / 風扇來自 LibreHardwareMonitor 感測包（首次使用時按需載入，經 PawnIO 讀取）；
  感測包沒載入時溫度顯示 `--`，其餘功能不受影響。
- 部分資料來自未文件化的 API，Windows 更新後可能需要調整。
- 公網 IP / 延遲會向第三方服務發請求，可在設定關閉（關閉後不再有任何對外請求）。
- 釋出檔目前**沒有數位簽章**，Windows SmartScreen 會顯示「不明的發行者」——這是預期行為。

## 專案結構

```
src/
  App.xaml(.cs)          進入點：提權閘門、單實例 mutex、右鍵選單、設定寫回
  AppSettings.cs         settings.yaml 的模型
  Logger.cs              日誌（logs/FluentMonitor-<date>.log，保留 7 天）
  VersionInfo.cs         對外版本字串（讀 AssemblyInformationalVersion）
  StartupTask.cs         開機自動啟動（登錄 Run 項）
  Localization/          Loc（id → 字串）、lang/*.yaml 載入、XAML 擴充與視覺樹翻譯
  Sampling/              SystemSampler 與各 Sampler；Sensors/ 是按需載入的感測包
  History/               每分鐘聚合與 CSV 落地
  Interop/               P/Invoke（視窗、DWM、SRUM、NVML、磁碟效能計數器）與崩潰追蹤
  UI/                    TaskbarOverlayManager / TaskbarWindow（覆蓋層）、
                         SystemUi/（WinUI 3 詳情窗、設定窗、MicaSurface、右鍵選單）
lang/                    zh-CN.yaml、zh-TW.yaml、en.yaml（三檔 key 集合必須一致）
docs/                    gotchas / architecture / fluent-style / settings-plumbing / scroll-stack
tools/                   pack.ps1（打包）、sign.ps1（簽名）、make-icon.py（圖示）、
                         new-dev-cert.ps1、provision-local.ps1、check-loc-coverage.ps1
assets/                  logo 與 README 圖片
```

## 建置與開發

只需要 .NET SDK（8.0 或更新），不需要 Visual Studio 的 MSBuild：

```powershell
dotnet build -c Debug
bin\Debug\net8.0-windows10.0.19041.0\win-x64\FluentMonitor.exe
```

程式執行中會鎖住輸出檔，`dotnet build` 會在建置複製步驟失敗（`MSB3021` / `MSB3027`）——那不是編譯錯誤。
先讓程式自己結束（程式每秒輪詢 sentinel 檔，看到就優雅退出）：

```powershell
New-Item bin\Debug\net8.0-windows10.0.19041.0\win-x64\shutdown.sentinel -ItemType File -Force
```

建置有時會回報成功卻完全沒重編譯（增量判定），確認方式：看輸出 `FluentMonitor.dll` 的時間戳、
或在 dll 內搜尋只存在於新程式碼的字串；不確定就一律加 `-t:Rebuild`。

### 打包

```powershell
dotnet publish FluentMonitor.csproj -c Release -r win-x64 --self-contained false -o dist\publish
```

輸出 17 個檔案（約 22 MiB），把整個 `dist\publish` 壓成
`FluentMonitor-26.11.1-win-x64.zip`（上層資料夾為 `FluentMonitor/`）即可發佈。

圖示由 `tools/make-icon.py` 從 `assets/logo.png` 產生 `assets/logo.ico`（16–256 px 多尺寸）。

## 發版流程

1. 改 `FluentMonitor.csproj` 的 `<Version>`（四段，例如 `26.11.1.0`）與
   `<InformationalVersion>`（對外字串，例如 `26.11.1`）。
2. 在 `CHANGELOG.md` 最上方寫 `## v<InformationalVersion>` 段落。
3. `tools/pack.ps1` 產出 `dist/FluentMonitor-<version>-x64\` 與 zip；`tools/sign.ps1` 簽名。

## 參考 / 致謝

- [TrafficMonitor](https://github.com/zhongyang219/TrafficMonitor)（工作列監控的經典實作）
- [LiteMonitor](https://github.com/Diorser/LiteMonitor)（本分支的欄寬量測與圖磚排列參考了它的做法）
- Windows 工作管理員（取樣方式與計算邏輯對齊）
- [iNKORE.UI.WPF.Modern](https://github.com/iNKORE-NET/UI.WPF.Modern)（Fluent 控制項）
- [YamlDotNet](https://github.com/aaubry/YamlDotNet)（`lang/*.yaml` 解析）
- [LibreHardwareMonitor](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor)（MPL-2.0，感測包）
- [PawnIO](https://pawnio.eu/)（感測包的底層存取）

## 授權與版權

本專案由 [原 TaskMonitor](https://github.com/linesoft2/TaskMonitor) 分支獨立而來，改名 FluentMonitor。

原版 Copyright © 2026 双霖 (LineSoft)。本分支的修改 Copyright © 2026 BloodMoon912。

依 [Apache License 2.0](LICENSE) 授權使用；依該授權要求，原作者的著作權聲明與 `LICENSE` 一併保留。
