using System.Diagnostics;
using SendAlerts.Interfaces;

namespace SendAlerts.Desktop.Implementations;

/// <summary>
/// Windows 平台的 Shell 指令啟動設定 (cmd.exe)
/// </summary>
public class WindowsShellCommandProvider : IShellCommandProvider
{
    // Raw Arguments on purpose: ArgumentList would escape the quotes with backslashes, which cmd.exe
    // does not understand. /s strips only the outer quote pair; /d skips AutoRun commands.
    public ProcessStartInfo CreateStartInfo(string command) => new()
    {
        FileName = "cmd.exe",
        Arguments = $"/d /s /c \"{command}\"",
        UseShellExecute = false
    };
}
