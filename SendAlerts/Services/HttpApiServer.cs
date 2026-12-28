using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SendAlerts.Interfaces;
using SendAlerts.Models;
using Serilog;

namespace SendAlerts.Services;

/// <summary>
/// HTTP API 伺服器 - 提供遠端呼叫介面
/// </summary>
public class HttpApiServer : IDisposable
{
    private readonly AlertService _alertService;
    private readonly int _port;
    private readonly string _apiKey;
    private readonly IHttpUrlAclManager? _urlAclManager;
    private HttpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _listenerTask;
    private bool _disposed;

    // Track in-flight request handlers so Stop() can drain them before returning.
    private readonly ConcurrentDictionary<Task, byte> _inflight = new();
    private static readonly TimeSpan StopDrainTimeout = TimeSpan.FromSeconds(5);

    private const string ApiKeyHeader = "X-API-Key";
    private const long MaxRequestBodySize = 1024 * 1024; // 1 MB

    // Rate limiting: max requests per IP within the sliding window
    private const int RateLimitMaxRequests = 30;
    private static readonly TimeSpan RateLimitWindow = TimeSpan.FromMinutes(1);
    private const int RateLimitSweepThreshold = 1000;
    private readonly ConcurrentDictionary<string, List<DateTime>> _requestLog = new();
    private long _lastRateLimitSweep = Environment.TickCount64;

    /// <summary>
    /// 伺服器是否正在運行
    /// </summary>
    public bool IsRunning { get; private set; }

    /// <summary>
    /// 請求處理完成事件
    /// </summary>
    public event EventHandler<HttpApiRequestEventArgs>? RequestProcessed;

    public HttpApiServer(AlertService alertService, int port, string apiKey, IHttpUrlAclManager? urlAclManager = null)
    {
        _alertService = alertService ?? throw new ArgumentNullException(nameof(alertService));
        _port = port;
        _apiKey = apiKey;
        _urlAclManager = urlAclManager;
    }

    /// <summary>
    /// 啟動 HTTP 伺服器
    /// </summary>
    public void Start()
    {
        if (IsRunning)
        {
            Log.Warning("[HttpApiServer] Server is already running");
            return;
        }

        if (string.IsNullOrWhiteSpace(_apiKey))
        {
            Log.Error("[HttpApiServer] API Key is not configured");
            throw new InvalidOperationException("API Key is required");
        }

        try
        {
            _listener = StartListenerWithFallback();
            _cts = new CancellationTokenSource();

            IsRunning = true;
            _listenerTask = Task.Run(() => ListenAsync(_cts.Token));

            var prefix = _listener.Prefixes.FirstOrDefault() ?? "unknown";
            Log.Information("[HttpApiServer] Started on {Prefix}", prefix);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "[HttpApiServer] Failed to start");
            throw;
        }
    }

    /// <summary>
    /// 綁定所有介面；權限不足時嘗試註冊 URL ACL，仍失敗則僅綁定 localhost
    /// </summary>
    private HttpListener StartListenerWithFallback()
    {
        var publicPrefix = $"http://+:{_port}/";

        try
        {
            return StartListener(publicPrefix);
        }
        catch (HttpListenerException ex) when (ex.ErrorCode == 5)
        {
            // Access Denied — 嘗試自動註冊 URL ACL
            Log.Warning("[HttpApiServer] Access denied on http://+:{Port}/, attempting to register URL ACL...", _port);
        }

        if (_urlAclManager != null && _urlAclManager.TryRegisterUrlAcl(_port))
        {
            try
            {
                return StartListener(publicPrefix);
            }
            catch (HttpListenerException ex)
            {
                Log.Warning(ex, "[HttpApiServer] Still cannot bind after URL ACL registration, falling back to localhost only");
            }
        }
        else
        {
            Log.Warning("[HttpApiServer] URL ACL registration failed, falling back to localhost only");
        }

        // Fallback: 僅綁定 localhost（無法接受遠端連線）
        return StartListener($"http://localhost:{_port}/");
    }

    /// <summary>
    /// Create and start a listener. A failed Start() closes the instance for good, so every attempt needs a new one.
    /// </summary>
    private static HttpListener StartListener(string prefix)
    {
        var listener = new HttpListener();
        try
        {
            listener.Prefixes.Add(prefix);
            listener.Start();
            return listener;
        }
        catch
        {
            listener.Close();
            throw;
        }
    }

    /// <summary>
    /// 停止 HTTP 伺服器
    /// </summary>
    public void Stop()
    {
        if (!IsRunning) return;

        try
        {
            _cts?.Cancel();

            // Wait briefly for the accept loop and any in-flight handlers before stopping the
            // listener: Stop() closes the request queue, after which handlers cannot reply.
            try
            {
                _listenerTask?.Wait(StopDrainTimeout);
                var pending = _inflight.Keys.ToArray();
                if (pending.Length > 0)
                {
                    Task.WaitAll(pending, StopDrainTimeout);
                }
            }
            catch (AggregateException)
            {
                // Handler exceptions are already logged inside ProcessRequestAsync; ignore here.
            }

            _listener?.Stop();
            _listener?.Close();
            IsRunning = false;
            Log.Information("[HttpApiServer] Stopped");
        }
        catch (Exception ex)
        {
            Log.Error(ex, "[HttpApiServer] Error stopping server");
        }
    }

    /// <summary>
    /// 監聽請求
    /// </summary>
    private async Task ListenAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener?.IsListening == true)
        {
            Task<HttpListenerContext>? contextTask = null;
            try
            {
                contextTask = _listener.GetContextAsync();
                var context = await contextTask.WaitAsync(ct);
                var handler = Task.Run(() => ProcessRequestAsync(context), CancellationToken.None);
                _inflight.TryAdd(handler, 0);
                _ = handler.ContinueWith(t => _inflight.TryRemove(t, out _), TaskScheduler.Default);
            }
            catch (OperationCanceledException)
            {
                // The pending accept outlives this loop until the listener closes
                _ = contextTask?.ContinueWith(DiscardPendingAccept, TaskScheduler.Default);
                break;
            }
            catch (HttpListenerException ex) when (ex.ErrorCode == 995)
            {
                // Listener was stopped
                break;
            }
            catch (Exception ex)
            {
                Log.Error(ex, "[HttpApiServer] Error accepting request");
            }
        }
    }

    /// <summary>
    /// Observe the abandoned accept's exception, or drop a request that arrived during shutdown
    /// </summary>
    private static void DiscardPendingAccept(Task<HttpListenerContext> acceptTask)
    {
        if (!acceptTask.IsCompletedSuccessfully)
        {
            _ = acceptTask.Exception;
            return;
        }

        try { acceptTask.Result.Response.Abort(); } catch { /* listener already closed */ }
    }

    /// <summary>
    /// 處理請求
    /// </summary>
    private async Task ProcessRequestAsync(HttpListenerContext context)
    {
        var request = context.Request;
        var response = context.Response;
        var remoteIp = request.RemoteEndPoint?.Address?.ToString() ?? "unknown";

        Log.Debug("[HttpApiServer] Request from {IP}: {Method} {Path}",
            remoteIp, request.HttpMethod, request.Url?.AbsolutePath);

        try
        {
            // Rate limiting (skip for health check)
            var path = request.Url?.AbsolutePath ?? "/";
            if (path != "/api/health" && !CheckRateLimit(remoteIp))
            {
                Log.Warning("[HttpApiServer] Rate limit exceeded for {IP}", remoteIp);
                response.Headers.Add("Retry-After", "60");
                await SendJsonResponseAsync(response, (HttpStatusCode)429, new
                {
                    error = "Too Many Requests",
                    message = $"Rate limit exceeded. Maximum {RateLimitMaxRequests} requests per minute.",
                    retryAfterSeconds = 60
                });
                return;
            }

            // 路由
            if (path == "/api/send" && request.HttpMethod == "POST")
            {
                await HandleSendAsync(context, remoteIp);
            }
            else if (path == "/api/send" && request.HttpMethod == "GET")
            {
                // GET /api/send removed for security — API key in URL is unsafe
                Log.Warning("[HttpApiServer] Rejected GET /api/send from {IP} - use POST instead", remoteIp);
                response.Headers.Add("Allow", "POST");
                await SendJsonResponseAsync(response, HttpStatusCode.MethodNotAllowed, new
                {
                    error = "Method Not Allowed",
                    message = "GET /api/send is no longer supported. Use POST /api/send with X-API-Key header."
                });
            }
            else if (path == "/api/health" && request.HttpMethod == "GET")
            {
                await HandleHealthAsync(context);
            }
            else if (path == "/api/groups" && request.HttpMethod == "GET")
            {
                await HandleGroupsAsync(context, remoteIp);
            }
            else
            {
                await SendJsonResponseAsync(response, HttpStatusCode.NotFound, new
                {
                    error = "Not Found",
                    message = $"Endpoint not found: {path}"
                });
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "[HttpApiServer] Error processing request");
            try
            {
                await SendJsonResponseAsync(response, HttpStatusCode.InternalServerError, new
                {
                    error = "Internal Server Error",
                    message = ex.Message
                });
            }
            catch (Exception sendEx)
            {
                // Headers already sent or client disconnected
                Log.Debug(sendEx, "[HttpApiServer] Could not send error response");
            }
        }
        finally
        {
            try
            {
                response.Close();
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "[HttpApiServer] Could not close response, aborting connection");
                try { response.Abort(); } catch { /* connection already gone */ }
            }
        }
    }

    /// <summary>
    /// 驗證 API Key（僅從 Header 讀取，不接受 Query String）
    /// </summary>
    private bool ValidateApiKey(HttpListenerRequest request, out string? providedKey)
    {
        providedKey = request.Headers[ApiKeyHeader];
        if (string.IsNullOrEmpty(providedKey)) return false;

        // Constant-time comparison; hashing first also hides the key length
        return CryptographicOperations.FixedTimeEquals(
            SHA256.HashData(Encoding.UTF8.GetBytes(providedKey)),
            SHA256.HashData(Encoding.UTF8.GetBytes(_apiKey)));
    }

    /// <summary>
    /// Sliding window rate limiter per IP. Returns true if request is allowed.
    /// </summary>
    private bool CheckRateLimit(string remoteIp)
    {
        var now = DateTime.UtcNow;
        var cutoff = now - RateLimitWindow;

        SweepRateLimitLog(cutoff);

        var timestamps = _requestLog.GetOrAdd(remoteIp, _ => new List<DateTime>());
        lock (timestamps)
        {
            // Remove expired entries
            timestamps.RemoveAll(t => t < cutoff);

            if (timestamps.Count >= RateLimitMaxRequests)
                return false;

            timestamps.Add(now);
            return true;
        }
    }

    /// <summary>
    /// Drop addresses with no recent requests. Runs at most once per window so a flood does not trigger constant scans.
    /// </summary>
    private void SweepRateLimitLog(DateTime cutoff)
    {
        if (_requestLog.Count <= RateLimitSweepThreshold) return;

        var tick = Environment.TickCount64;
        var lastSweep = Interlocked.Read(ref _lastRateLimitSweep);
        if (tick - lastSweep < RateLimitWindow.TotalMilliseconds ||
            Interlocked.CompareExchange(ref _lastRateLimitSweep, tick, lastSweep) != lastSweep)
        {
            return;
        }

        foreach (var entry in _requestLog)
        {
            bool isStale;
            lock (entry.Value)
            {
                isStale = entry.Value.Count == 0 || entry.Value[^1] < cutoff;
            }

            if (isStale) _requestLog.TryRemove(entry);
        }
    }

    /// <summary>
    /// Read the whole request body. Returns null when it exceeds MaxRequestBodySize.
    /// </summary>
    private static async Task<string?> ReadBodyAsync(HttpListenerRequest request)
    {
        if (request.ContentLength64 > MaxRequestBodySize) return null;

        // ContentLength64 is -1 for chunked bodies, so the size is also checked while reading
        using var body = new MemoryStream((int)Math.Max(0, request.ContentLength64));
        var buffer = new byte[16 * 1024];
        int bytesRead;
        while ((bytesRead = await request.InputStream.ReadAsync(buffer)) > 0)
        {
            if (body.Length + bytesRead > MaxRequestBodySize) return null;
            body.Write(buffer, 0, bytesRead);
        }

        body.Position = 0;
        using var reader = new StreamReader(body, request.ContentEncoding);
        return reader.ReadToEnd();
    }

    /// <summary>
    /// 處理 POST /api/send
    /// </summary>
    private async Task HandleSendAsync(HttpListenerContext context, string remoteIp)
    {
        var request = context.Request;
        var response = context.Response;

        // 驗證 API Key
        if (!ValidateApiKey(request, out _))
        {
            Log.Warning("[HttpApiServer] Unauthorized request from {IP}", remoteIp);
            await SendJsonResponseAsync(response, HttpStatusCode.Unauthorized, new
            {
                error = "Unauthorized",
                message = "Invalid or missing API Key"
            });
            RaiseRequestProcessed(remoteIp, "send", false, "Unauthorized");
            return;
        }

        // 讀取 Body（限制大小，防止 DoS）
        var body = await ReadBodyAsync(request);
        if (body == null)
        {
            Log.Warning("[HttpApiServer] Request body too large from {IP} (max: {Max} bytes)",
                remoteIp, MaxRequestBodySize);
            await SendJsonResponseAsync(response, HttpStatusCode.RequestEntityTooLarge, new
            {
                error = "Payload Too Large",
                message = $"Request body exceeds maximum size of {MaxRequestBodySize} bytes",
                maxSize = MaxRequestBodySize,
                receivedSize = request.ContentLength64 >= 0 ? request.ContentLength64 : (long?)null // unknown for chunked bodies
            });
            RaiseRequestProcessed(remoteIp, "send", false, "Payload too large");
            return;
        }

        // 解析 JSON
        HttpApiSendRequest? sendRequest;
        try
        {
            sendRequest = JsonSerializer.Deserialize<HttpApiSendRequest>(body, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            });
        }
        catch (JsonException ex)
        {
            await SendJsonResponseAsync(response, HttpStatusCode.BadRequest, new
            {
                error = "Bad Request",
                message = $"Invalid JSON: {ex.Message}"
            });
            RaiseRequestProcessed(remoteIp, "send", false, "Invalid JSON");
            return;
        }

        if (sendRequest == null || string.IsNullOrWhiteSpace(sendRequest.GroupName))
        {
            await SendJsonResponseAsync(response, HttpStatusCode.BadRequest, new
            {
                error = "Bad Request",
                message = "groupName is required"
            });
            RaiseRequestProcessed(remoteIp, "send", false, "Missing groupName");
            return;
        }

        // 執行警報
        var message = sendRequest.Message ?? sendRequest.CustomMessage;
        Log.Information("[HttpApiServer] Sending alert: Group={Group}, Message={Message}, From={IP}",
            sendRequest.GroupName, message ?? "(none)", remoteIp);

        var result = await _alertService.ExecuteGroupAsync(sendRequest.GroupName, message);

        if (result.Success)
        {
            await SendJsonResponseAsync(response, HttpStatusCode.OK, new
            {
                success = true,
                groupName = sendRequest.GroupName,
                executedActions = result.ExecutedActions.Count,
                skippedActions = result.SkippedActions,
                message = result.ExecutedActions.Count > 0
                    ? "Alert sent successfully"
                    : result.SkippedActions.Count > 0
                        ? "Alert not sent: all actions were skipped (cooldown)"
                        : "Alert not sent: the group has no enabled actions"
            });
            RaiseRequestProcessed(remoteIp, "send", true, sendRequest.GroupName);
        }
        else
        {
            await SendJsonResponseAsync(response, HttpStatusCode.BadRequest, new
            {
                success = false,
                error = result.ErrorMessage ?? "Failed to send alert",
                failedActions = result.FailedActions,
                missingActions = result.MissingActions
            });
            RaiseRequestProcessed(remoteIp, "send", false, result.ErrorMessage ?? "Failed");
        }
    }

    /// <summary>
    /// 處理 GET /api/health
    /// </summary>
    private async Task HandleHealthAsync(HttpListenerContext context)
    {
        await SendJsonResponseAsync(context.Response, HttpStatusCode.OK, new
        {
            status = "healthy"
        });
    }

    /// <summary>
    /// 處理 GET /api/groups (需要認證)
    /// </summary>
    private async Task HandleGroupsAsync(HttpListenerContext context, string remoteIp)
    {
        if (!ValidateApiKey(context.Request, out _))
        {
            Log.Warning("[HttpApiServer] Unauthorized request from {IP}", remoteIp);
            await SendJsonResponseAsync(context.Response, HttpStatusCode.Unauthorized, new
            {
                error = "Unauthorized",
                message = "Invalid or missing API Key"
            });
            return;
        }

        var groups = _alertService.GetAllGroups();
        var groupList = groups.Select(g => new
        {
            name = g.Name,
            description = g.Description,
            isEnabled = g.IsEnabled,
            actionCount = g.ActionCount
        });

        await SendJsonResponseAsync(context.Response, HttpStatusCode.OK, new
        {
            groups = groupList
        });
    }

    /// <summary>
    /// 發送 JSON 回應
    /// </summary>
    private static async Task SendJsonResponseAsync(HttpListenerResponse response, HttpStatusCode statusCode, object data)
    {
        response.StatusCode = (int)statusCode;
        response.ContentType = "application/json; charset=utf-8";
        response.Headers.Add("Access-Control-Allow-Origin", "http://localhost");

        var json = JsonSerializer.Serialize(data, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = false
        });

        var buffer = Encoding.UTF8.GetBytes(json);
        response.ContentLength64 = buffer.Length;
        await response.OutputStream.WriteAsync(buffer);
    }

    private void RaiseRequestProcessed(string remoteIp, string endpoint, bool success, string details)
    {
        RequestProcessed?.Invoke(this, new HttpApiRequestEventArgs(remoteIp, endpoint, success, details));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
        _cts?.Dispose();
    }
}

/// <summary>
/// HTTP API 發送請求模型
/// </summary>
public class HttpApiSendRequest
{
    public string GroupName { get; set; } = string.Empty;
    public string? Message { get; set; }

    /// <summary>Alias for Message (same field name as the Named Pipe format)</summary>
    public string? CustomMessage { get; set; }
}

/// <summary>
/// HTTP API 請求事件參數
/// </summary>
public class HttpApiRequestEventArgs : EventArgs
{
    public string RemoteIp { get; }
    public string Endpoint { get; }
    public bool Success { get; }
    public string Details { get; }
    public DateTime Timestamp { get; }

    public HttpApiRequestEventArgs(string remoteIp, string endpoint, bool success, string details)
    {
        RemoteIp = remoteIp;
        Endpoint = endpoint;
        Success = success;
        Details = details;
        Timestamp = DateTime.Now;
    }
}
