using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using SendAlerts.Core.Interfaces;
using SendAlerts.Interfaces;

namespace SendAlerts.Services;

/// <summary>
/// T1-1: 簡易服務定位器，用於跨專案依賴注入
/// 在應用程式啟動時由 Platform Head (Desktop) 設定具體實作
/// </summary>
public static class ServiceLocator
{
    /// <summary>
    /// GPU 資料提供者（由 Desktop 專案根據平台設定）
    /// </summary>
    public static IGpuProvider? GpuProvider { get; set; }

    /// <summary>
    /// 所有可用的硬體監控 Provider（啟動時偵測）
    /// </summary>
    public static List<IGpuProvider> AvailableProviders { get; set; } = new();

    /// <summary>
    /// Per-mode provider lookup (each HardwareMode maps to its first available provider).
    /// Populated at startup by Program.cs.
    /// </summary>
    public static Dictionary<HardwareMode, IGpuProvider> ProvidersByMode { get; set; } = new();

    /// <summary>
    /// 設定服務
    /// </summary>
    public static ISettingsService? SettingsService { get; set; }

    /// <summary>
    /// TA3-2: 警報服務 (Alert Center 核心)
    /// </summary>
    public static AlertService? AlertService { get; set; }

    /// <summary>
    /// HTTP API 伺服器
    /// </summary>
    public static HttpApiServer? HttpApiServer { get; set; }

    /// <summary>
    /// 開機自動啟動管理器
    /// </summary>
    public static IStartupManager? StartupManager { get; set; }

    /// <summary>
    /// HTTP URL ACL 管理器
    /// </summary>
    public static IHttpUrlAclManager? HttpUrlAclManager { get; set; }

    /// <summary>
    /// Shell 命令提供者（命令列警報動作使用）
    /// </summary>
    public static IShellCommandProvider? ShellCommandProvider { get; set; }

    /// <summary>
    /// HWiNFO Shared Memory 資料提供者
    /// </summary>
    public static IHwinfoProvider? HwinfoProvider { get; set; }

    /// <summary>
    /// LibreHardwareMonitor 感測器資料提供者
    /// </summary>
    public static ISensorDataProvider? LhmSensorProvider { get; set; }

    #region TD2: 系統整合

    /// <summary>
    /// TD2-2: 系統匣是否已初始化且可用
    /// </summary>
    public static bool IsTrayAvailable { get; set; }

    /// <summary>
    /// TD2-2: 最小化到系統匣的委派
    /// </summary>
    public static Action? MinimizeToTray { get; set; }

    /// <summary>
    /// TD2-2: 從系統匣還原視窗的委派
    /// </summary>
    public static Action? RestoreFromTray { get; set; }

    /// <summary>
    /// TD2-1: 是否以最小化模式啟動
    /// </summary>
    public static bool StartMinimized { get; set; }

    /// <summary>
    /// OS 關機 / SessionEnding 旗標。設定後 MainWindow 不再攔截關閉事件。
    /// </summary>
    public static volatile bool IsSessionEnding;

    #endregion

    #region TB3-2: Named Pipe 狀態

    private static bool _isPipeServerRunning;

    /// <summary>
    /// Named Pipe Server 是否正在運行
    /// </summary>
    public static bool IsPipeServerRunning
    {
        get => _isPipeServerRunning;
        set
        {
            if (_isPipeServerRunning != value)
            {
                _isPipeServerRunning = value;
                PipeStatusChanged?.Invoke(null, EventArgs.Empty);
            }
        }
    }

    /// <summary>
    /// Pipe 狀態變更事件
    /// </summary>
    public static event EventHandler? PipeStatusChanged;

    #endregion

    #region TB3-3: 最近警報歷史

    private static readonly List<AlertHistoryItem> _alertHistory = new();
    private static readonly object _historyLock = new();
    private const int MaxHistoryCount = 10;

    /// <summary>
    /// 取得最近的警報歷史紀錄（唯讀）
    /// </summary>
    public static IReadOnlyList<AlertHistoryItem> AlertHistory
    {
        get
        {
            lock (_historyLock)
            {
                return _alertHistory.ToArray();
            }
        }
    }

    /// <summary>
    /// 新增警報歷史紀錄
    /// </summary>
    public static void AddAlertHistory(string groupName, string message, bool success)
    {
        lock (_historyLock)
        {
            var item = new AlertHistoryItem(groupName, message, success);
            _alertHistory.Insert(0, item);

            // 保留最近 10 筆
            while (_alertHistory.Count > MaxHistoryCount)
            {
                _alertHistory.RemoveAt(_alertHistory.Count - 1);
            }
        }

        AlertHistoryChanged?.Invoke(null, EventArgs.Empty);
    }

    /// <summary>
    /// 警報歷史變更事件
    /// </summary>
    public static event EventHandler? AlertHistoryChanged;

    #endregion
}

/// <summary>
/// TB3-3: 警報歷史紀錄項目
/// </summary>
public class AlertHistoryItem
{
    /// <summary>觸發時間</summary>
    public DateTime Timestamp { get; }

    /// <summary>群組名稱</summary>
    public string GroupName { get; }

    /// <summary>訊息內容</summary>
    public string Message { get; }

    /// <summary>是否執行成功</summary>
    public bool Success { get; }

    /// <summary>格式化的時間字串</summary>
    public string TimeString => Timestamp.ToString("HH:mm:ss");

    /// <summary>顯示文字</summary>
    public string DisplayText => $"[{TimeString}] {GroupName}: {ShortMessage}";

    // Never cut a surrogate pair (e.g. an emoji) in half
    private string ShortMessage => Message.Length > 30
        ? Message[..(char.IsHighSurrogate(Message[29]) ? 29 : 30)] + "..."
        : Message;

    public AlertHistoryItem(string groupName, string message, bool success)
    {
        Timestamp = DateTime.Now;
        GroupName = groupName;
        Message = message;
        Success = success;
    }
}
