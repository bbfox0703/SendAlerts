using System;
using System.Diagnostics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SendAlerts.Core.Interfaces;
using SendAlerts.Interfaces;
using Serilog;

namespace SendAlerts.Services;

/// <summary>
/// T4-1/TA2-1: 命令列警報動作 - 警報觸發時執行本機命令
/// 支援變數替換: {message}, {timestamp}
/// </summary>
public class CommandLineAlertAction : IAlertAction
{
    private static readonly TimeSpan OutputDrainTimeout = TimeSpan.FromSeconds(2);
    private readonly IShellCommandProvider? _shellCommandProvider;
    private readonly AlertCooldown _cooldown = new();

    // TA2-1: 新增介面成員
    public string InstanceId { get; set; } = "CommandLine_Default";
    public AlertActionType ActionType => AlertActionType.CommandLine;
    public string DisplayName => string.IsNullOrWhiteSpace(InstanceId) ? "Command Line" : InstanceId;
    public bool IsEnabled { get; set; }

    /// <summary>
    /// 要執行的命令（支援變數替換）
    /// </summary>
    public string Command { get; set; } = string.Empty;

    /// <summary>
    /// 命令執行冷卻時間（秒），避免重複執行
    /// </summary>
    public int CooldownSeconds { get; set; } = AppConstants.DefaultCooldownSeconds;

    /// <summary>
    /// Debug 模式：僅記錄不執行
    /// </summary>
    public bool DebugMode { get; set; } = false;

    /// <summary>
    /// 建構子 - 直接指定參數 (多實例支援)
    /// </summary>
    public CommandLineAlertAction(string instanceId, string command, int cooldownSeconds = AppConstants.DefaultCooldownSeconds, bool debugMode = false, IShellCommandProvider? shellCommandProvider = null)
    {
        _shellCommandProvider = shellCommandProvider;
        InstanceId = instanceId;
        Command = command;
        CooldownSeconds = cooldownSeconds;
        DebugMode = debugMode;
        IsEnabled = true;
    }

    /// <summary>
    /// TA2-1: 驗證設定是否有效
    /// </summary>
    public AlertActionValidationResult Validate()
    {
        if (string.IsNullOrWhiteSpace(Command))
            return AlertActionValidationResult.Invalid("命令不可為空");

        return AlertActionValidationResult.Valid();
    }

    public async Task<AlertActionExecuteResult> ExecuteAsync(string message)
    {
        if (!IsEnabled || string.IsNullOrWhiteSpace(Command))
            return AlertActionExecuteResult.Skipped("動作已停用或命令為空");

        // 冷卻檢查
        if (!_cooldown.TryEnter(CooldownSeconds, out var remaining, out var reservation))
        {
            var msg = $"冷卻中，跳過執行 (剩餘 {remaining.TotalSeconds:F0} 秒)";
            Log.Debug("[CommandLineAlertAction] {Message}", msg);
            return AlertActionExecuteResult.Skipped(msg);
        }

        // Debug 模式：僅記錄
        if (DebugMode)
        {
            Log.Information("[CommandLineAlertAction][DEBUG MODE] 將執行命令: {Command}", Command);
            return AlertActionExecuteResult.Ok("[DEBUG] 模擬執行成功");
        }

        var shell = _shellCommandProvider ?? ServiceLocator.ShellCommandProvider;
        if (shell == null)
        {
            _cooldown.Release(reservation);
            Log.Error("[CommandLineAlertAction] No shell command provider is registered, cannot run the command");
            return AlertActionExecuteResult.Fail("此平台不支援執行命令 (未設定 Shell 提供者)");
        }

        var started = false;
        try
        {
            // Sanitize external message before substituting into shell command
            var sanitizedMessage = SanitizeShellInput(message);
            var finalCommand = Command
                .Replace("{timestamp}", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"))
                .Replace("{message}", sanitizedMessage);

            Log.Information("[CommandLineAlertAction] Executing alert command: {Command}", finalCommand);

            var processStartInfo = shell.CreateStartInfo(finalCommand);
            processStartInfo.UseShellExecute = false;
            processStartInfo.CreateNoWindow = true;
            processStartInfo.RedirectStandardOutput = true;
            processStartInfo.RedirectStandardError = true;

            using var process = new Process { StartInfo = processStartInfo };
            process.Start();
            started = true;

            // Read stdout/stderr concurrently with WaitForExit to avoid the 4KB OS pipe
            // buffer deadlock: a child that writes >4KB would block on write while we
            // block on WaitForExit if reads were sequential.
            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();

            using var timeoutCts = new CancellationTokenSource(AppConstants.CommandExecuteTimeoutMs);
            try
            {
                await process.WaitForExitAsync(timeoutCts.Token);
            }
            catch (OperationCanceledException)
            {
                var timeoutSec = AppConstants.CommandExecuteTimeoutMs / 1000;
                Log.Warning("[CommandLineAlertAction] 命令執行逾時 (超過 {Seconds} 秒)", timeoutSec);
                try { process.Kill(entireProcessTree: true); } catch { /* already exited */ }
                // Drain reads after kill so handles are released.
                await DrainOutputAsync(stdoutTask, stderrTask);
                return AlertActionExecuteResult.Fail($"命令執行逾時 (超過 {timeoutSec} 秒)");
            }

            await DrainOutputAsync(stdoutTask, stderrTask);
            var stderr = stderrTask.IsCompletedSuccessfully ? stderrTask.Result : string.Empty;

            if (process.ExitCode == 0)
            {
                Log.Information("[CommandLineAlertAction] 命令執行成功 (ExitCode: 0)");
                return AlertActionExecuteResult.Ok($"ExitCode: 0");
            }
            else
            {
                var errMsg = string.IsNullOrWhiteSpace(stderr) ? "" : $" - {stderr.Trim()}";
                Log.Warning("[CommandLineAlertAction] 命令執行失敗 (ExitCode: {ExitCode})", process.ExitCode);
                return AlertActionExecuteResult.Fail($"ExitCode: {process.ExitCode}{errMsg}");
            }
        }
        catch (Exception ex)
        {
            // Once started the command did run, so only a failed start gives the cooldown back
            if (!started) _cooldown.Release(reservation);
            Log.Error(ex, "[CommandLineAlertAction] 命令執行發生例外");
            return AlertActionExecuteResult.Fail($"例外: {ex.Message}");
        }
    }

    /// <summary>
    /// 等待輸出讀取結束。命令啟動的背景程式會繼承輸出 pipe 並使其保持開啟，因此必須限時。
    /// </summary>
    private static async Task DrainOutputAsync(Task stdoutTask, Task stderrTask)
    {
        try
        {
            await Task.WhenAll(stdoutTask, stderrTask).WaitAsync(OutputDrainTimeout);
        }
        catch (Exception ex)
        {
            Log.Debug("[CommandLineAlertAction] Command output was not fully read: {Reason}", ex.Message);
        }
    }

    /// <summary>
    /// 清理外部來源的變數值，移除 shell metacharacters 以防止命令注入
    /// </summary>
    internal static string SanitizeShellInput(string input)
    {
        if (string.IsNullOrEmpty(input)) return input;

        // Shell metacharacters that could enable command injection. Quotes would close a quoted
        // argument in the template; PowerShell also treats typographic quotes as quotes, and
        // fullwidth ones can be converted to ASCII by programs that use the ANSI code page.
        const string dangerous = "&|;$`><(){}^\"'\u2018\u2019\u201A\u201B\u201C\u201D\u201E\u201F\uFF02\uFF07";
        var sanitized = new StringBuilder(input.Length);
        foreach (var c in input)
        {
            if (char.IsControl(c))
                sanitized.Append(' ');
            else if (c == '%')
                sanitized.Append('\uFF05'); // cmd expands %VAR% even inside quotes; keep readings such as 95% readable
            else if (!dangerous.Contains(c))
                sanitized.Append(c);
        }

        // A trailing backslash would escape the template's closing quote
        return sanitized.ToString().TrimEnd('\\');
    }
}
