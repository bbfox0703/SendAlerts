using System.Diagnostics;

namespace SendAlerts.Interfaces;

/// <summary>
/// Shell 命令啟動介面 (平台相依)
/// </summary>
public interface IShellCommandProvider
{
    /// <summary>
    /// 建立透過系統 shell 執行指定命令的啟動資訊
    /// </summary>
    ProcessStartInfo CreateStartInfo(string command);
}
