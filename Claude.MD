# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## Build Commands
- **Build**: `dotnet build`
- **Run**: `dotnet run --project SendAlerts.Desktop`
- **Test**: `dotnet test` (xUnit v3, Core only; needs no GPU and no network)
- **Clean**: `dotnet clean`

## Project Overview

**硬體警報中繼站 (Hardware Alert Relay Station)**

本專案是「硬體警報中繼站」，以 HWiNFO64 等專業工具作為資料源：
- 核心功能：接收外部觸發並執行多管道警報 (Alert Center)
- UI 顯示：GPU 使用率、溫度與功耗，CPU、記憶體與網路，以及 HWiNFO / LibreHardwareMonitor 感測器，皆僅供參考，本程式不主動發送警訊（GPU/NVML 相關程式碼源自專案早期的 GPU 監控工具定位）
- 通訊方式：Single Instance 模式；外部指令經由 Named Pipe 或 HTTP API (`POST /api/send`, `X-API-Key`) 進入，統一交給 `AlertService` 處理

Built with Avalonia UI. Windows-only (win-x64, `Avalonia.Win32` backend); the Core project stays platform-neutral behind interfaces.

## Architecture

### Alert 多層級架構 (Three-Tier Alert System)

```
┌─────────────────────────────────────────────────────────────────┐
│                    Interface Tier (接口層)                       │
│  Named Pipe Server: \\.\pipe\sendalerts-pipe                   │
│  HTTP API:          POST http://localhost:58080/api/send       │
│  JSON Format: { "GroupName": "...", "CustomMessage": "..." }    │
└─────────────────────────────────────────────────────────────────┘
                              │
                              ▼
┌─────────────────────────────────────────────────────────────────┐
│                    Group Tier (群組層)                           │
│  AlertGroup: { Name, MessageTemplate, ActionInstanceIds }       │
│  Example: "Critical" → [Discord_Admin, Telegram_All, Email_IT]   │
└─────────────────────────────────────────────────────────────────┘
                              │
                              ▼
┌─────────────────────────────────────────────────────────────────┐
│                    Action Tier (動作層)                          │
│  IAlertAction implementations with unique InstanceId            │
│  Example: Discord_User1, Discord_Admin1, Telegram_All, Email_IT │
└─────────────────────────────────────────────────────────────────┘
```

### Solution Structure
```
SendAlerts/            (Core - platform-neutral logic, namespace: SendAlerts;
│                       referenced by Desktop, Cli, Watchdog, Tests)
├── Interfaces/        IAlertAction, IGpuProvider, ISensorDataProvider, IHwinfoProvider,
│                      IStartupManager, IHttpUrlAclManager, IShellCommandProvider
├── Models/            AlertActionConfig, AlertGroup, PipeMessage, chart/sensor models
├── Services/          AlertService, AlertActionFactory, *AlertAction, HttpApiServer,
│                      JsonSettingsService, SettingsMigrator, CredentialProtector, ServiceLocator,
│                      AlertCooldown, TextTruncator, PipeMessageReader, RestartBackoff
├── Implementations/   DemoGpuProvider (mock provider for running without a GPU)
├── ViewModels/        MainViewModel, AlertActionsViewModel, AlertGroupsViewModel, dialog VMs
├── Views/             MainView (4 ScottPlot charts), AlertActionsWindow, AlertGroupsWindow, dialogs
└── Converters/        UI value converters

SendAlerts.Desktop/    (Windows platform head, namespace: SendAlerts.Desktop)
├── Implementations/   NamedPipeServer, SingleInstanceManager, Nvml/NvApi/CpuNetwork providers,
│                      LhmSensorProvider, HwinfoSharedMemoryReader, StartupManager,
│                      TrayIconManager, WindowsHttpUrlAclManager, WindowsShellCommandProvider
└── Program.cs         Single instance mutex + Named Pipe init + BuildAvaloniaApp()

SendAlerts.Cli/        SendAlerts-cli.exe: send / list / test
SendAlerts.Watchdog/   Separate process that watches the main app (own mutex, pipe, tray icon)
SendAlerts.Tests/      xUnit v3 tests for Core
tools/NvI2CScanner/    Standalone NVIDIA I2C bus scanner (scan only reads; --dump sends a register pointer, --diag does so to the EDID EEPROM only)
```

**Note**: Namespace is `SendAlerts` (previously was `_16pin_vmon` with underscores)

### Key Abstractions
- **`IAlertAction`**: Alert action interface with `InstanceId` for multi-instance support
- **`AlertGroup`**: Groups multiple actions with shared message template
- **`NamedPipeServer`**: Listens for external JSON commands
- **`AlertService`**: Orchestrates action execution by group
- **`IGpuProvider`**: Hardware abstraction for GPU data (display only)

### Data Flow
```
External Tool (HWiNFO64)
        │
        ▼ Named Pipe JSON: {"GroupName":"Critical","CustomMessage":"GPU過熱!"}
┌───────────────────┐
│ NamedPipeServer   │
└───────────────────┘
        │
        ▼ Parse & Dispatch
┌───────────────────┐
│   AlertService    │ → Find Group by Name
└───────────────────┘
        │
        ▼ Execute All Actions in Group
┌───────────────────────────────────────────┐
│ Discord, Telegram, CommandLine actions     │
└───────────────────────────────────────────┘
```

### HWiNFO64 Integration Example
```
; HWiNFO64 Alert Configuration
; Action: Run Program
; Program: powershell.exe
; Arguments: see docs/HWiNFO-Setup.md (NamedPipeClientStream one-liner, or SendAlerts-cli-silent.vbs)
; Do not use `Out-File \\.\pipe\...`: Windows PowerShell 5.1 cannot open \\.\ paths.
```

## Coding Standards

### Critical Rules
- **Single Instance**: Use Mutex to ensure only one instance runs
- **Named Pipe Security**: Validate JSON schema before processing
- **Async everywhere**: All I/O (pipe, HTTP, file) and alert actions must be async
- **Hardware is read-only** - 本工具僅讀取硬體數據: never call an API that changes hardware state (clocks, power limits, voltages, fan curves, I2C/SMBus writes), because this tool runs beside high-load hardware and a bad write can damage it. Ordinary app writes — settings, logs, the startup registry key, the HTTP URL ACL — are fine.
- **Platform Abstraction**: Any system/OS-dependent call (P/Invoke, Registry, OS commands) goes through an interface in `SendAlerts/Interfaces/`, with the implementation in `SendAlerts.Desktop/Implementations/`. The Core project (`SendAlerts/`) contains no platform-specific code, because Cli, Watchdog and Tests reference it too.

- **External text is untrusted**: alert messages come from other programs. Shell commands go through `CommandLineAlertAction.SanitizeShellInput`, Discord mentions are off unless the action opts in, and logs and diagnostics never contain keys, tokens or webhook URLs.
- **Never lose user settings**: `JsonSettingsService` must not overwrite a file it could not read, and a credential that cannot be decrypted is kept as is.

### Tests
- `SendAlerts.Tests` references Core only. Put logic worth testing in Core, behind an interface where it needs the platform.
- Tests that touch process-wide state (`ServiceLocator`, `CredentialProtector`, `Log.Logger`, UI language) belong to `[Collection(GlobalStateCollection.Name)]`. Shared fakes are in `TestSupport.cs`.

### Patterns
- **MVVM**: Use `CommunityToolkit.Mvvm` with `[ObservableProperty]` and `partial` classes
- **Naming**: `PascalCase` for classes/methods, `_camelCase` for private fields
- **Log messages**: New `Log.*()` messages, and any you edit, are English only (no Chinese/Japanese/other non-ASCII text); use structured logging parameters for variable data. Many existing messages are still Chinese — leave lines you aren't otherwise changing as they are.

## Known Constraints

### Avalonia 12 + ScottPlot.Avalonia 5.1.59
- `Directory.Packages.props` pins all Avalonia.* packages to `[12.2.2, 13.0.0)` (the range keeps
  the NuGet GUI from offering 13.x) and `ScottPlot.Avalonia 5.1.59`. Do not downgrade either:
  5.1.59 requires Avalonia >= 12, and ScottPlot 5.1.58 and earlier throw `TypeLoadException` in
  `AvaPlot` rendering under Avalonia 12 (fully transparent/black window).
- `BuildAvaloniaApp()` in **both** `SendAlerts.Desktop` and `SendAlerts.Watchdog` must keep
  `.UseHarfBuzz()`. Without it `AppBuilder.Setup()` throws `No text shaping system configured` at
  startup — the build succeeds, and the process dies before any window or tray icon appears.
- After any Avalonia or ScottPlot bump, run the app, not just the build: smoke-test all 4 `AvaPlot`
  charts + the custom `GradientFillPlottable` + the crosshair/tooltip layer.
- The full 11 → 12 migration record (Diagnostics → DiagnosticsSupport, XAML renames) is in commit
  `ec27b9e` and the comments in `Directory.Packages.props`.

### Packages that are held back on purpose
The reasons are comments in `Directory.Packages.props`; `.github/dependabot.yml` ignores the same updates.
- `BlackSharp.Core` 1.0.8: newer versions removed types and members that LibreHardwareMonitorLib 0.9.6,
  DiskInfoToolkit 1.1.2 or RAMSPDToolkit-NDD use. The build still succeeds, the failure is at run time.
- `DiskInfoToolkit` 1.1.2: must match the version LibreHardwareMonitorLib 0.9.6 targets; 2.x throws
  `TypeLoadException` at run time and silently disables the LHM sensor provider.
- `SkiaSharp*` 3.119.x and `HarfBuzzSharp*` 8.3.1.x: the major versions Avalonia 12 and ScottPlot 5.1 are built against.
- `System.*` 10.x and `System.CommandLine` 2.0.x: same servicing band as the .NET 10 target.
- `xunit.v3.mtp-off` instead of `xunit.v3`: with the plain 4.x package `dotnet test` fails on the .NET 10 SDK.

### LibreHardwareMonitor memory support is disabled
`LhmSensorProvider` keeps `IsMemoryEnabled = false`: reading DIMM sensors selects an SPD page, which is an
SMBus write and breaks the read-only rule. System memory usage comes from `CpuNetworkWindowsProvider`.

### Native AOT is not supported (ship JIT + single-file)
Desktop ships `PublishSingleFile` + JIT; Cli and Watchdog ship `PublishTrimmed` with
`TrimMode=partial`. No project sets `PublishAot=true`, and none should: reflection-based JSON is
enabled on purpose, LibreHardwareMonitorLib and DiskInfoToolkit are not AOT-annotated, and
ScottPlot's AOT compatibility is unverified.
The blocker and gap list for a future AOT attempt is in `docs/native-aot.md`.

## Python 環境規範
- 本機系統全域 Python 已移除，所有 Python 環境統一由 `uv` 管理（預設 Python 3.12，由 `.python-version` 固定）。
- 執行腳本一律使用 `uv run python <script.py>`；需要臨時依賴時用 `uv run --with <pkg> python <script.py>`。
- 專案依賴使用 `uv add <package>` 或 `uv sync` 管理。
- 禁止直接呼叫全域 `python`、`python3` 或 `pip`。
- 目前唯一的 Python 檔是範例 `scripts/send_alert.py`（`uv run --with pywin32 python scripts/send_alert.py ...`），因此沒有 `pyproject.toml` 或 `.venv`；build 不依賴 Python。

## Tech Stack
- .NET 10 / C#, win-x64
- Avalonia UI 12 (MVVM) + CommunityToolkit.Mvvm
- ScottPlot.Avalonia (charts)
- LibreHardwareMonitorLib, NVML / NvAPI (P/Invoke), HWiNFO shared memory (sensor data)
- System.IO.Pipes (Named Pipe IPC), HttpListener (HTTP API)
- System.CommandLine (CLI)
- Serilog (logging)
- xUnit v3 (tests)

## Development TODO

Task tracking — phases, open items, and the completion log — lives in `docs/TODO.md`; code
comments reference its task IDs (e.g. `TA2-6`). This project is developed on several PCs, so
update that file when you finish a tracked item.
