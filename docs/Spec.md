# 專案規格書：SendAlerts - 硬體警報中繼站

## 專案定位

**SendAlerts** 是一款「硬體警報中繼站 (Hardware Alert Relay Station)」，專注於：

- **接收外部觸發** - 透過 Named Pipe 或 HTTP API 接收警報指令
- **多管道通知** - 執行 Discord Webhook、Telegram Bot、命令列等多種通知動作
- **群組管理** - 將多個 Action 組合為 Group，統一管理

主畫面的 GPU/CPU 監控資訊僅供參考，**不主動發送警報**。警報功能由 HWiNFO64 等專業外部工具觸發。

---

## 1. 核心架構

### 1.1 三層式警報架構 (Three-Tier Alert System)

```
┌─────────────────────────────────────────────────────────────────┐
│                    Interface Tier (接口層)                       │
│  Named Pipe: \\.\pipe\sendalerts-pipe                          │
│  HTTP API:   http://localhost:58080/api/send                   │
│  JSON Format: { "GroupName": "...", "CustomMessage": "..." }    │
└─────────────────────────────────────────────────────────────────┘
                              │
                              ▼
┌─────────────────────────────────────────────────────────────────┐
│                    Group Tier (群組層)                           │
│  AlertGroup: { Name, MessageTemplate, List<ActionInstanceIds> } │
│  Example: "Critical" → [Discord_Admin, Telegram_All]           │
└─────────────────────────────────────────────────────────────────┘
                              │
                              ▼
┌─────────────────────────────────────────────────────────────────┐
│                    Action Tier (動作層)                          │
│  IAlertAction implementations with unique InstanceId            │
│  Types: Discord, Telegram, CommandLine                         │
└─────────────────────────────────────────────────────────────────┘
```

### 1.2 專案結構

```
SendAlerts/               # 核心邏輯 (平台中立，由 Desktop / Cli / Watchdog / Tests 共用)
├── Interfaces/           # IAlertAction, IGpuProvider, ISensorDataProvider, IHwinfoProvider,
│                         # IStartupManager, IHttpUrlAclManager, IShellCommandProvider
├── Models/               # AlertActionConfig, AlertGroup, PipeMessage, ChartSlotConfig
├── Services/             # AlertService, AlertActionFactory, *AlertAction, HttpApiServer,
│                         # JsonSettingsService, SettingsMigrator, CredentialProtector,
│                         # LocalizationService
├── Implementations/      # DemoGpuProvider (無 GPU 時的模擬數據)
├── ViewModels/           # MainViewModel, AlertActionsViewModel, etc.
├── Views/                # AXAML UI 定義
├── Converters/           # UI 值轉換器
└── Resources/            # 多語系資源檔 (Strings.resx)

SendAlerts.Desktop/       # Windows 桌面端 (win-x64)
├── Implementations/      # NamedPipeServer, SingleInstanceManager, NvApi/Nvml/CpuNetwork providers,
│                         # LhmSensorProvider, HwinfoSharedMemoryReader, StartupManager, TrayIconManager,
│                         # WindowsHttpUrlAclManager, WindowsShellCommandProvider
└── Program.cs            # 程式進入點

SendAlerts.Cli/           # 命令列工具
└── Program.cs            # CLI 進入點

SendAlerts.Watchdog/      # Watchdog 監控程式 (偵測主程式異常退出並重啟)
SendAlerts.Tests/         # xUnit v3 單元測試
tools/NvI2CScanner/       # 獨立的 NVIDIA I2C 匯流排掃描工具 (掃描僅讀取；--dump 會先送出暫存器位址，並拒絕 GPIO 擴充器/VRM/I2C 多工器位址)
```

---

## 2. 功能規格

### 2.1 接口層 (Interface Tier)

#### Named Pipe Server
- **Pipe 名稱**: `\\.\pipe\sendalerts-pipe`
- **協定**: JSON 文字訊息
- **格式**:
  ```json
  {
    "GroupName": "Critical",
    "CustomMessage": "GPU 溫度 95°C"
  }
  ```
- **編碼**: UTF-8 (有無 BOM 皆可)，單一訊息上限 64 KB，讀到用戶端關閉連線為止；連續 5 秒沒有新資料時會停止等待，並處理已收到的內容
- **存取**: 僅允許目前登入的使用者

#### HTTP API Server
- **預設 Port**: 58080 (可設定)
- **認證**: X-API-Key Header
- **端點**:
  | Method | Path | Description |
  |--------|------|-------------|
  | POST | /api/send | 發送警報 |
  | GET | /api/health | 健康檢查 |
  | GET | /api/groups | 取得群組清單 (需認證) |
- **請求** (`POST /api/send`): `{ "groupName": "Critical", "message": "..." }`；`customMessage` 為 `message` 的別名，兩者都有時以 `message` 為準。上限 1 MB
- **回應**:
  | 狀態碼 | 說明 |
  |--------|------|
  | 200 | `success`, `groupName`, `executedActions` (數量), `skippedActions` (冷卻中而未發送的 Action), `message`。全部冷卻中或群組沒有啟用的 Action 時也會回應 200，此時 `executedActions` 為 0 |
  | 400 | JSON 錯誤、缺少 groupName、群組不存在或已停用、群組引用的 Action 不存在或設定無效、Action 執行失敗。執行階段的錯誤會包含 `success` (false), `error`, `failedActions`, `missingActions` |
  | 401 | API Key 錯誤或未提供 |
  | 405 | `GET /api/send` (不接受放在 URL 的 API Key) |
  | 413 | 內容過大 |
  | 429 | 同一 IP 每分鐘超過 30 次 (`/api/health` 不計) |
- API Key 無法解密時 (例如遺失 `.credentials.key`) 伺服器不會啟動，需在 Settings 按 **Generate** 重新產生 (無法手動輸入)。HTTP API 設定變更後需重新啟動程式才會生效

#### CLI 工具
```bash
# 發送警報 (-m 可省略；-t 為連線逾時毫秒數，預設 3000)
# 主程式未執行時會自動啟動同目錄的 SendAlerts.Desktop.exe 並等待最多 15 秒；仍無法連線則結束代碼為 1
# 顯示成功僅代表訊息已送達主程式，不代表 Action 執行成功
SendAlerts-cli send -g <GroupName> [-m <Message>] [-t <毫秒>]

# 列出群組
SendAlerts-cli list

# 發送測試訊息至 Default 群組
SendAlerts-cli test
```

### 2.2 群組層 (Group Tier)

#### AlertGroup 資料模型
```csharp
public class AlertGroup
{
    public string Name { get; set; }              // 唯一識別名稱 (CLI-safe)
    public string? Description { get; set; }       // 說明
    public bool IsEnabled { get; set; }           // 是否啟用
    public string MessageTemplate { get; set; }   // 訊息範本
    public List<string> ActionInstanceIds { get; set; }  // 關聯的 Action
}
```

#### 訊息範本變數
| 變數 | 說明 |
|------|------|
| `{message}` | CustomMessage；未提供時為空字串 |
| `{timestamp}` | 完整時間戳 |
| `{date}` | 日期 |
| `{time}` | 時間 |
| `{group_name}` | 群組名稱 |

#### 群組命名規則
- 只能包含：`a-zA-Z0-9_-`
- 必須以英文字母開頭
- 比對時不分大小寫，名稱不可重複

### 2.3 動作層 (Action Tier)

#### 支援的 Action 類型

| Type | 說明 | 必填欄位 |
|------|------|----------|
| **CommandLine** | 執行本地命令 | Command |
| **Telegram** | Telegram Bot API | BotToken, ChatId |
| **Discord** | Discord Webhook | WebhookUrl |
| **HttpWebhook** | 通用 HTTP Webhook (準備中) | Url, Method |
| **Email** | SMTP 郵件 (準備中) | SmtpHost, From, To |

#### IAlertAction 介面
```csharp
public interface IAlertAction
{
    string InstanceId { get; }                                   // 唯一識別碼
    AlertActionType ActionType { get; }                          // 動作類型
    string DisplayName { get; }                                  // 顯示名稱
    bool IsEnabled { get; set; }                                 // 是否啟用
    Task<AlertActionExecuteResult> ExecuteAsync(string message); // 執行動作
    AlertActionValidationResult Validate();                      // 驗證設定
}
```

#### 冷卻機制
- 每個 Action 獨立計算冷卻時間
- 預設 30 秒，可調整 5-300 秒
- 冷卻期間不重複執行，結果會標示為 skipped
- 發送失敗不佔用冷卻時間；但命令列只要已啟動，即使逾時或結束代碼不為 0 仍會進入冷卻

#### 各類型注意事項
- **Discord**: 僅接受 `https` 的 Discord Webhook 網址 (舊設定的 `http` 會自動升級)；內容超過 2000 字元會截斷；提及 (`@everyone` 等) 預設不通知，由 `discordAllowMentions` 開啟
- **Telegram**: 內容超過 4096 字元會截斷
- **CommandLine**: 變數只有 `{message}`、`{timestamp}`；訊息會先移除 shell 特殊字元與引號，`%` 改為 `％`，換行改為空白

---

## 3. 硬體監控 (Display Only)

### 3.1 概述

主畫面的 GPU/CPU 監控資訊**僅供顯示參考**，不主動觸發警報。

### 3.2 硬體提供者

| Provider | 說明 |
|----------|------|
| NvApiWindowsProvider | NVIDIA GPU，優先嘗試 |
| NvmlWindowsProvider | NVIDIA GPU，NvAPI 不可用時使用 (GPU provider 只保留第一個成功的) |
| CpuNetworkWindowsProvider | CPU / Network，與 GPU provider 並存 |
| DemoGpuProvider | 以上皆不可用時的保底 (模擬數據) |
| HwinfoSharedMemoryReader | HWiNFO64 Shared Memory 感測器 (供圖表的外部來源使用) |
| LhmSensorProvider | LibreHardwareMonitor 感測器 (供圖表的外部來源使用；不含記憶體類感測器，因讀取 SPD 會寫入 SMBus) |

### 3.3 顯示指標

主畫面有 4 個圖表欄位 (`ChartSlots`)，每個欄位可設定為：

- **Off** - 不顯示
- **內建預設**: GPU 使用率、GPU 溫度、GPU 功耗、CPU 使用率、記憶體使用率、Network I/O
- **外部感測器**: 從 HWiNFO64 Shared Memory 或 LibreHardwareMonitor 選擇任一感測器

設為 Off 的欄位會在工具列顯示 **+ Chart N** 按鈕以重新開啟。讀取失敗的數值顯示為 `--`，不會以 0 代替。

---

## 4. 設定系統

### 4.1 設定檔位置

- `%AppData%\SendAlerts\settings.json`，前一版保留為 `settings.json.bak`
- 讀取順序為 `settings.json` → `.bak` → 預設值；無法解析的檔案會先複製為 `settings.json.corrupt-<UTC 時間>`
- 檔案存在但無法讀取時不會被預設值覆寫
- 敏感欄位 (API Key、Bot Token、Webhook URL、密碼) 以 `.credentials.key` 加密，儲存為 `ENC:` 開頭的字串；無法解密時保留原值。長度不正確的金鑰檔會先複製為 `.credentials.key.invalid-<時間>`

### 4.2 主要設定項目

```json
{
  "settingsVersion": 4,
  "useAlertCenterMode": true,
  "samplingIntervalSeconds": 1,
  "httpApiEnabled": false,
  "httpApiPort": 58080,
  "httpApiKey": "...",
  "watchdogEnabled": false,
  "chartSlots": [...],
  "alertActions": [...],
  "alertGroups": [...]
}
```

---

## 5. 多語系支援

### 5.1 支援語系

| 代碼 | 語言 | 自動偵測 |
|------|------|----------|
| en | English | 預設 |
| zh-TW | 繁體中文 | OS: zh-TW, zh-Hant |
| ja | 日本語 | OS: ja-* |

### 5.2 實作方式

- 使用 .NET ResX 資源檔
- `LocalizationService` 單例管理
- 優先順序：使用者設定 > OS 語系 > 英文預設

---

## 6. 系統整合

### 6.1 單一實例

- 使用 Named Mutex 確保只有一個實例運行
- 第二實例啟動時透過 Named Pipe 通知主實例還原視窗，然後退出

### 6.2 系統匣

- 關閉視窗後縮小至系統匣
- 右鍵選單：顯示 / Alert Actions / Alert Groups / 開機自動啟動 / 結束
- 支援 `--minimized` 參數直接啟動至系統匣

### 6.3 開機自動啟動

- 透過 Windows 登錄檔設定
- 路徑：`HKCU\SOFTWARE\Microsoft\Windows\CurrentVersion\Run`

---

## 7. 技術堆疊

| 類別 | 技術 |
|------|------|
| **Framework** | .NET 10 / C# |
| **UI** | Avalonia UI 12 (MVVM) |
| **MVVM** | CommunityToolkit.Mvvm |
| **Hardware** | NVIDIA NVML / NvAPI, LibreHardwareMonitorLib, HWiNFO64 Shared Memory |
| **Charts** | ScottPlot.Avalonia |
| **Logging** | Serilog |
| **HTTP** | System.Net.HttpListener |
| **IPC** | System.IO.Pipes |

---

## 8. 開發規範

### 8.1 非同步處理

- 所有 I/O 操作必須非同步執行
- 不得阻塞 UI 執行緒

### 8.2 錯誤處理

- 所有 P/Invoke 呼叫必須包覆 try-catch
- 使用 Serilog 記錄詳細錯誤

### 8.3 命名慣例

- **PascalCase**: 類別、方法、屬性
- **_camelCase**: 私有欄位
- **Loc_**: 本地化字串屬性前綴

---

## 9. 外部整合

### 9.1 HWiNFO64 整合

透過 HWiNFO64 的「執行程式」功能，在觸發條件時執行 PowerShell 腳本發送 Named Pipe 訊息。

詳見 [`docs/HWiNFO-Setup.md`](HWiNFO-Setup.md)

### 9.2 自訂腳本整合

提供 PowerShell 和 Python 範例腳本：
- `scripts/send-alert.ps1`
- `scripts/send_alert.py`
