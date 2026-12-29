# HWiNFO64 Integration Guide

本文件說明如何將 HWiNFO64 與 SendAlerts Alert Center 整合，實現硬體警報自動觸發。

## 概述

SendAlerts 作為「硬體警報中繼站」，透過 Named Pipe 接收外部工具（如 HWiNFO64）的警報觸發訊息，並執行預設的警報動作（Telegram、Discord 等）。

```
HWiNFO64 (監控硬體)
    │
    ▼ Named Pipe: \\.\pipe\sendalerts-pipe
    │
SendAlerts Alert Center
    │
    ▼ 執行警報動作
[Telegram] [Discord] [Command Line]...
```

## 前置需求

1. **SendAlerts** 已安裝並運行
2. **HWiNFO64** v7.0 或更高版本（支援 Actions 功能）
3. 已在 SendAlerts 中設定至少一個 Alert Group

## HWiNFO64 設定步驟

### 步驟 1：啟用 Alerts 功能

1. 開啟 HWiNFO64 的感測器視窗
2. 開啟 **感測器設定**，切換到 **警報** 頁籤

### 步驟 2：新增感測器警報

1. 在清單中選取要監控的感測器（例如：GPU 溫度）
2. 勾選 **啟用警報**
3. 設定觸發條件：
   - **如果值 <** / **如果值 >=**：勾選並填入門檻值（例如：`>=` 85）
   - **觸發警報的樣本數**：連續達到門檻幾次才觸發（建議大於 1 以避免誤觸）
   - **通知間隔**：重複通知的間隔秒數

### 步驟 3：設定 Action (執行程式)

在同一個 **警報** 頁籤中：

1. 勾選 **執行程式**
2. 程式選擇 `powershell.exe`（通常位於 `C:\Windows\System32\WindowsPowerShell\v1.0\`）
3. **參數** (複製以下內容):

```powershell
-NoProfile -Command "$msg = '{\"GroupName\":\"Critical\",\"CustomMessage\":\"%s: %v\"}'; $pipe = New-Object System.IO.Pipes.NamedPipeClientStream('.', 'sendalerts-pipe', 'Out'); $pipe.Connect(1000); $writer = New-Object System.IO.StreamWriter($pipe); $writer.Write($msg); $writer.Flush(); $pipe.Close()"
```

也可參考 SendAlerts 群組設定中 **CLI** 按鈕顯示的範例：在 HWiNFO64 中請使用「SendAlerts CLI (Silent / HWiNFO)」那一段（`wscript.exe` 填入程式，其餘填入參數）。該視窗的 PowerShell 範例是供 PowerShell 視窗直接執行，若要放進 `-Command "..."`，其中的 `"` 必須改寫為 `\"`。

#### 參數說明

| 變數 | 說明 |
|------|------|
| `GroupName` | SendAlerts 中的 Alert Group 名稱 |
| `CustomMessage` | 自訂訊息，可包含 HWiNFO64 變數 |
| `%s` | HWiNFO64 變數：感測器名稱 |
| `%v` | HWiNFO64 變數：感測器目前的值 |

#### 範例 (非上述設定)

<div style="display: flex; flex-wrap: wrap; gap: 10px;">
  <img src="./ScreenShots/HWiNFO_Alerts.png" style="width: 75%; height: auto;">
</div>

### 步驟 4：測試警報

1. 確認 SendAlerts 已啟動（狀態列顯示綠燈）
2. 在 HWiNFO64 中手動觸發警報（調整門檻值測試）
3. 檢查 SendAlerts 是否收到警報並執行動作

## 常用 Alert Group 範例

### Critical (嚴重警報)
用於需要立即處理的情況：
- GPU/CPU 溫度過高
- 風扇停轉
- 電壓異常

```json
{"GroupName":"Critical","CustomMessage":"[CRITICAL] GPU 溫度過高: %v"}
```

### Warning (警告)
用於需要注意但不緊急的情況：
- 溫度接近門檻
- 使用率持續偏高

```json
{"GroupName":"Warning","CustomMessage":"[WARNING] CPU 使用率: %v"}
```

### Info (資訊)
用於記錄性質的通知：
- 系統狀態變更
- 定期報告

```json
{"GroupName":"Info","CustomMessage":"%s: %v"}
```

## HWiNFO64 常用變數

| 變數 | 說明 |
|------|------|
| `%s` | 觸發警報的感測器名稱 |
| `%v` | 觸發警報的感測器目前的值 |

> **提示**: 這兩個變數只代表觸發該警報的感測器；可用變數以 HWiNFO64 警報頁籤的「注意」說明為準。

## 疑難排解

### 問題：警報未觸發

1. 確認 SendAlerts 狀態列顯示綠燈
2. 檢查 HWiNFO64 Alert 設定是否正確
3. 查看 SendAlerts 日誌檔 (`%AppData%\SendAlerts\logs\`)

### 問題：收到 "找不到群組" 錯誤

確認 `GroupName` 與 SendAlerts 中設定的群組名稱一致（不分大小寫），且該群組為啟用狀態。

### 問題：PowerShell 執行錯誤

1. 確認 PowerShell 執行政策允許執行腳本
2. 嘗試在命令提示字元中手動執行測試

## 進階：使用 SendAlerts-cli（推薦）

使用 CLI 工具比 PowerShell 更簡潔，但直接呼叫 `SendAlerts-cli.exe` 會閃現主控台視窗。
請使用提供的 VBS wrapper 以無視窗模式執行：

1. 勾選 **執行程式**
2. 程式選擇 `wscript.exe`（位於 `C:\Windows\System32\`）
3. **參數**:
   ```
   "C:\path\to\SendAlerts-cli-silent.vbs" send -g Critical -m "%s: %v"
   ```

> 請使用程式資料夾（發行 zip 解壓縮後）內、與 `SendAlerts-cli.exe` 同目錄的 `SendAlerts-cli-silent.vbs`；它只會在自己所在的目錄尋找 `SendAlerts-cli.exe`，從原始碼的 `scripts/` 目錄直接執行會出現找不到檔案的錯誤。它會以隱藏視窗模式呼叫 CLI，不會閃現主控台視窗。若 SendAlerts 尚未執行，CLI 會嘗試自動啟動同目錄的 `SendAlerts.Desktop.exe` 後再發送。

## 進階：使用腳本檔案

若 Arguments 欄位長度限制，可將 PowerShell 腳本存為檔案：

1. 建立 `send-alert.ps1`（參考 `scripts/send-alert.ps1`）
2. HWiNFO64 Arguments 設定為：
   ```
   -ExecutionPolicy Bypass -File "C:\path\to\send-alert.ps1" -GroupName "Critical" -Message "%s: %v"
   ```

## 為何 SendAlerts 不直接內建 12VHPWR Per-Pin 監測？

常見問題：「既然這支程式是為了監控 12VHPWR / 12V-2x6 而生，為何不自己讀
per-pin 電流，反而要外掛 HWiNFO64？」

**短答**：截至 2026 年 5 月，**標準 GPU API 拿不到 per-pin 資料**，只有極少數
AIB 卡（ASUS ROG Astral RTX 5090/5080）在 PCB 上額外焊了監測晶片（ITE
IT8915FN），且資料必須透過 I2C bus 直接讀取——這是 HWiNFO 多年逆向工程的
成果，不適合在本專案重做。

### 技術限制（為何 NVAPI / NVML 不夠）

| API | 是否提供 per-pin | 說明 |
|-----|------------------|------|
| NVML | ❌ | 僅有整卡 `nvmlDeviceGetPowerUsage` |
| NVAPI | ❌ | 同上，無 per-pin sensor |
| LibreHardwareMonitor | ❌ | Astral 支援為 [open issue #1830](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor/issues/1830)，尚未實作 |
| HWiNFO64 | ✅（僅 Astral） | 自 v8.23 起讀取 ITE IT8915FN（I2C），其他卡仍無資料源 |

NVIDIA 沒有規劃在公開 API 中加入 per-pin 資料；MSI、Gigabyte、其他非 Astral
的 ASUS 卡甚至**沒有量測硬體**，軟體層再強也讀不出不存在的訊號。

### 即使做出來也只能涵蓋一張卡

自行實作 I2C 讀取 Astral 的代價：

- 需要 driver 級 SMBus 存取（涉及驅動簽章、跨 chipset 相容性）
- 需要逆向 ITE IT8915FN 的 register layout（HWiNFO 已花數月做完，且持續維護）
- **僅單一 SKU 受益**——對絕大多數 12VHPWR 使用者毫無幫助

### 真正的解法在硬體層

對「主動」防止熔毀的需求，硬體解才是治本之道：

- **Thermal Grizzly WireView Pro II** — 外接量測，逐 pin 電流/電壓
- **Aqua Computer AMPINEL** — 量測 + 即時負載再分配（>7.5A 介入）
- **MSI 新世代 PSU** — PSU 內建逐線監測 + 立即斷電保護
- **ASUS BTF 主機板 GC-HPWR** — 量測點搬到主機板側

### SendAlerts 的定位

本程式不取代上述任何方案，而是當你已經有 HWiNFO64（或其他能輸出 per-pin
資料的工具）時，提供一條**統一的警報出口**：把 HWiNFO 的觸發轉成 Telegram /
Discord / 自訂命令列等動作（Email、通用 webhook、關機仍在規劃中）。這也是專案名稱從 GPU
監控工具轉為「Alert Center / 警報中繼站」的原因。

> 若未來 NVIDIA 在 NVAPI 公開 per-pin sensor，或 LibreHardwareMonitor
> #1830 落地，再評估直接內建。在那之前，HWiNFO 中繼是 CP 值最高的路徑。

## 相關資源

- [SendAlerts GitHub](https://github.com/bbfox0703/SendAlerts)
- [HWiNFO64 官網](https://www.hwinfo.com/)
- [範例腳本](../scripts/)
- 延伸閱讀：
  - [HWiNFO Forum — Monitoring Individual 12VHPWR Pins (1-6)](https://www.hwinfo.com/forum/threads/monitoring-individual-12vpwr-pins-1-6-via-sensors-%E2%80%93-possible-implementation.10374/)
  - [LACT issue #906 — Astral I2C 協定逆向](https://github.com/ilya-zlobintsev/LACT/issues/906)
  - [LibreHardwareMonitor issue #1830](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor/issues/1830)
  - [ASUS ROG — GPU Tweak III Power Detector+](https://rog.asus.com/articles/guides/how-gpu-tweaks-power-detector-alerts-you-to-abnormal-current-on-your-rog-astral-graphics-card/)
