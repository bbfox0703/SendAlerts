using System;
using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using SendAlerts.Services;
using Serilog;

namespace SendAlerts.Desktop.Implementations;

/// <summary>
/// TA1-3: Named Pipe Server
/// 持續監聽外部工具 (如 HWiNFO64) 傳送的警報觸發訊息
/// Pipe 名稱: \\.\pipe\sendalerts-pipe
/// </summary>
public sealed class NamedPipeServer : IDisposable
{
    private const int MaxMessageBytes = 64 * 1024;

    // A client may keep its handle open after writing; process what arrived instead of waiting forever
    private static readonly TimeSpan ReadIdleTimeout = TimeSpan.FromSeconds(5);

    private readonly string _pipeName;
    private readonly CancellationTokenSource _cts;
    private Task? _listenerTask;
    private bool _disposed;
    private int _isRunning;

    /// <summary>
    /// 當收到訊息時觸發
    /// </summary>
    public event EventHandler<PipeMessageReceivedEventArgs>? MessageReceived;

    /// <summary>
    /// 當發生錯誤時觸發
    /// </summary>
    public event EventHandler<PipeErrorEventArgs>? ErrorOccurred;

    /// <summary>
    /// 伺服器是否正在運行
    /// </summary>
    public bool IsRunning => Interlocked.CompareExchange(ref _isRunning, 0, 0) == 1;

    /// <summary>
    /// 建立 Named Pipe Server
    /// </summary>
    /// <param name="pipeName">Pipe 名稱 (不含 \\.\pipe\ 前綴)</param>
    public NamedPipeServer(string pipeName)
    {
        _pipeName = pipeName;
        _cts = new CancellationTokenSource();
    }

    /// <summary>
    /// 啟動伺服器，開始監聽連線
    /// </summary>
    public void Start()
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(NamedPipeServer));

        if (Interlocked.Exchange(ref _isRunning, 1) == 1)
        {
            Log.Warning("[NamedPipe] 伺服器已在運行中");
            return;
        }

        Log.Information("[NamedPipe] 啟動伺服器，監聽: \\\\.\\pipe\\{PipeName}", _pipeName);
        _listenerTask = ListenAsync(_cts.Token);
    }

    /// <summary>
    /// 停止伺服器
    /// </summary>
    public async Task StopAsync()
    {
        if (Interlocked.Exchange(ref _isRunning, 0) == 0)
            return;

        Log.Information("[NamedPipe] 正在停止伺服器...");

        try
        {
            _cts.Cancel();

            // 建立一個假連線來解除 WaitForConnectionAsync 的阻塞
            await UnblockWaitingConnectionAsync().ConfigureAwait(false);

            if (_listenerTask != null)
            {
                await _listenerTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
        }
        catch (TimeoutException)
        {
            Log.Warning("[NamedPipe] 停止伺服器逾時");
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "[NamedPipe] 停止伺服器時發生錯誤");
        }

        Log.Information("[NamedPipe] 伺服器已停止");
    }

    /// <summary>
    /// 主要監聽迴圈
    /// </summary>
    private async Task ListenAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            NamedPipeServerStream? pipeServer = null;

            try
            {
                // 建立新的 Pipe 實例等待連線，使用 PipeSecurity 限制訪問
                var pipeSecurity = CreatePipeSecurity();
                pipeServer = NamedPipeServerStreamAcl.Create(
                    pipeName: _pipeName,
                    direction: PipeDirection.In,
                    maxNumberOfServerInstances: NamedPipeServerStream.MaxAllowedServerInstances,
                    transmissionMode: PipeTransmissionMode.Byte,
                    options: PipeOptions.Asynchronous,
                    inBufferSize: 0,
                    outBufferSize: 0,
                    pipeSecurity: pipeSecurity);

                Log.Debug("[NamedPipe] 等待連線...");

                // 等待客戶端連線
                await pipeServer.WaitForConnectionAsync(cancellationToken);

                if (cancellationToken.IsCancellationRequested)
                {
                    pipeServer.Dispose();
                    break;
                }

                Log.Debug("[NamedPipe] 客戶端已連線");

                // 交給背景處理，主迴圈立即回去等待下一個連線
                var connectedPipe = pipeServer;
                pipeServer = null; // 避免 finally 中 dispose
                _ = Task.Run(async () =>
                {
                    try
                    {
                        string message = await PipeMessageReader.ReadAsync(
                            connectedPipe, MaxMessageBytes, ReadIdleTimeout, cancellationToken);
                        if (!string.IsNullOrWhiteSpace(message))
                        {
                            Log.Information("[NamedPipe] 收到訊息: {Message}", message);
                            OnMessageReceived(message);
                        }
                    }
                    catch (Exception ex)
                    {
                        Log.Warning(ex, "[NamedPipe] 處理連線時發生錯誤");
                    }
                    finally
                    {
                        connectedPipe.Dispose();
                    }
                }, CancellationToken.None);
            }
            catch (OperationCanceledException)
            {
                // 正常取消，不需記錄錯誤
                Log.Debug("[NamedPipe] 監聽已取消");
            }
            catch (IOException ex)
            {
                // Pipe 斷開或其他 I/O 錯誤
                Log.Warning(ex, "[NamedPipe] I/O 錯誤");
                OnErrorOccurred(ex);

                await DelayBeforeRetryAsync(200, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "[NamedPipe] 監聽時發生未預期的錯誤");
                OnErrorOccurred(ex);

                // 避免錯誤時緊密循環
                await DelayBeforeRetryAsync(1000, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                pipeServer?.Dispose();
            }
        }
    }

    private static async Task DelayBeforeRetryAsync(int milliseconds, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(milliseconds, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 正常取消，由監聽迴圈結束
        }
    }

    /// <summary>
    /// 建立 Pipe 安全性設定 - 僅允許當前使用者訪問
    /// </summary>
    private static PipeSecurity CreatePipeSecurity()
    {
        var pipeSecurity = new PipeSecurity();

        // 取得當前使用者的 SID
        using var identity = WindowsIdentity.GetCurrent();
        var currentUser = identity.User
            ?? throw new InvalidOperationException("The current Windows identity has no user SID.");

        // 只允許當前使用者；未列出的帳號預設即無權限。
        // 不可加入 Everyone 的 Deny 規則：Deny 優先，而當前使用者也屬於 Everyone。
        pipeSecurity.AddAccessRule(new PipeAccessRule(
            currentUser,
            PipeAccessRights.FullControl,
            AccessControlType.Allow));

        Log.Debug("[NamedPipe] Pipe security configured for user: {UserSid}", currentUser.Value);

        return pipeSecurity;
    }

    /// <summary>
    /// 解除 WaitForConnectionAsync 的阻塞
    /// </summary>
    private async Task UnblockWaitingConnectionAsync()
    {
        try
        {
            using var client = new NamedPipeClientStream(".", _pipeName, PipeDirection.Out);
            await client.ConnectAsync(100).ConfigureAwait(false);
        }
        catch
        {
            // 忽略連線失敗，這只是為了解除阻塞
        }
    }

    private void OnMessageReceived(string rawMessage)
    {
        try
        {
            MessageReceived?.Invoke(this, new PipeMessageReceivedEventArgs(rawMessage));
        }
        catch (Exception ex)
        {
            Log.Error(ex, "[NamedPipe] 處理訊息時發生錯誤");
        }
    }

    private void OnErrorOccurred(Exception exception)
    {
        try
        {
            ErrorOccurred?.Invoke(this, new PipeErrorEventArgs(exception));
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "[NamedPipe] 錯誤事件處理器本身發生錯誤");
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _cts.Cancel();
        _cts.Dispose();
    }
}

/// <summary>
/// Pipe 訊息接收事件參數
/// </summary>
public class PipeMessageReceivedEventArgs : EventArgs
{
    /// <summary>
    /// 原始訊息內容 (JSON 字串)
    /// </summary>
    public string RawMessage { get; }

    /// <summary>
    /// 訊息接收時間
    /// </summary>
    public DateTime ReceivedAt { get; }

    public PipeMessageReceivedEventArgs(string rawMessage)
    {
        RawMessage = rawMessage;
        ReceivedAt = DateTime.Now;
    }
}

/// <summary>
/// Pipe 錯誤事件參數
/// </summary>
public class PipeErrorEventArgs : EventArgs
{
    /// <summary>
    /// 發生的例外
    /// </summary>
    public Exception Exception { get; }

    public PipeErrorEventArgs(Exception exception)
    {
        Exception = exception;
    }
}
