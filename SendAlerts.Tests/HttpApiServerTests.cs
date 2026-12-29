using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using SendAlerts.Core.Interfaces;
using SendAlerts.Models;
using SendAlerts.Services;

namespace SendAlerts.Tests;

/// <summary>
/// Runs the real server on a free loopback port. In the global collection because every executed
/// alert is written to the static history of ServiceLocator.
/// </summary>
[Collection(GlobalStateCollection.Name)]
public sealed class HttpApiServerTests : IDisposable
{
    private const string ApiKey = "Test-Key-123";
    private const int MaxBodySize = 1024 * 1024;

    private readonly AlertService _alertService = new();
    private readonly FakeAction _action = new("act1");
    private readonly HttpApiServer _server;
    private readonly HttpClient _client;
    private readonly int _port;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public HttpApiServerTests()
    {
        _alertService.RegisterAction(_action);
        _alertService.RegisterGroup(AlertGroup.Create("Ops", "{message}", "act1"));

        (_server, _port) = StartOnFreePort();
        _client = CreateClient(_port);
    }

    public void Dispose()
    {
        _client.Dispose();
        _server.Dispose();
    }

    #region Authentication

    [Theory]
    [InlineData(null)]
    [InlineData("wrong")]
    [InlineData("test-key-123")]
    [InlineData("Test-Key-12")]
    [InlineData("Test-Key-1234")]
    public async Task Send_MissingOrWrongKey_Returns401AndRunsNothing(string? key)
    {
        var (status, json) = await SendJsonAsync("""{"groupName":"Ops","message":"x"}""", key);

        Assert.Equal(HttpStatusCode.Unauthorized, status);
        Assert.Equal("Unauthorized", json.GetProperty("error").GetString());
        Assert.Empty(_action.Messages);
    }

    [Fact]
    public async Task Send_KeyInQueryString_Returns401()
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/send?apiKey={ApiKey}&X-API-Key={ApiKey}")
        {
            Content = JsonContent("""{"groupName":"Ops","message":"x"}""")
        };

        var (status, _) = await SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, status);
        Assert.Empty(_action.Messages);
    }

    [Fact]
    public async Task Groups_WithoutKey_Returns401WithoutGroupNames()
    {
        var (status, json) = await SendAsync(new HttpRequestMessage(HttpMethod.Get, "/api/groups"));

        Assert.Equal(HttpStatusCode.Unauthorized, status);
        Assert.DoesNotContain("Ops", json.GetRawText());
    }

    #endregion

    #region Read endpoints and routing

    [Fact]
    public async Task Health_WithoutKey_ReturnsHealthy()
    {
        var (status, json) = await SendAsync(new HttpRequestMessage(HttpMethod.Get, "/api/health"));

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("healthy", json.GetProperty("status").GetString());
    }

    [Fact]
    public async Task Groups_CorrectKey_ListsRegisteredGroups()
    {
        _alertService.RegisterGroup(new AlertGroup { Name = "Off", Description = "停用", IsEnabled = false });

        var (status, json) = await SendAsync(Authorized(HttpMethod.Get, "/api/groups"));

        Assert.Equal(HttpStatusCode.OK, status);
        var groups = json.GetProperty("groups").EnumerateArray().ToDictionary(g => g.GetProperty("name").GetString()!);
        Assert.Equal(2, groups.Count);
        Assert.True(groups["Ops"].GetProperty("isEnabled").GetBoolean());
        Assert.Equal(1, groups["Ops"].GetProperty("actionCount").GetInt32());
        Assert.False(groups["Off"].GetProperty("isEnabled").GetBoolean());
        Assert.Equal("停用", groups["Off"].GetProperty("description").GetString());
    }

    [Theory]
    [InlineData("PUT", "/api/send")]
    [InlineData("POST", "/api/health")]
    [InlineData("POST", "/api/groups")]
    [InlineData("GET", "/")]
    [InlineData("POST", "/api/send/extra")]
    [InlineData("GET", "/api/unknown")]
    public async Task Request_UnknownRoute_Returns404(string method, string path)
    {
        using var request = Authorized(new HttpMethod(method), path);
        if (method != "GET") request.Content = JsonContent("""{"groupName":"Ops","message":"x"}""");

        var (status, json) = await SendAsync(request);

        Assert.Equal(HttpStatusCode.NotFound, status);
        Assert.Contains(path, json.GetProperty("message").GetString());
        Assert.Empty(_action.Messages);
    }

    [Fact]
    public async Task Send_Get_Returns405WithAllowHeader()
    {
        using var request = Authorized(HttpMethod.Get, "/api/send?groupName=Ops&message=x");
        using var response = await _client.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.MethodNotAllowed, response.StatusCode);
        Assert.Equal(["POST"], response.Content.Headers.Allow);
        Assert.Empty(_action.Messages);
    }

    #endregion

    #region Sending alerts

    [Fact]
    public async Task Send_ValidRequest_RunsActionAndReportsSuccess()
    {
        var events = RecordEvents();

        var (status, json) = await SendJsonAsync("""{"groupName":"Ops","message":"disk full"}""");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.True(json.GetProperty("success").GetBoolean());
        Assert.Equal("Ops", json.GetProperty("groupName").GetString());
        Assert.Equal(1, json.GetProperty("executedActions").GetInt32());
        Assert.Empty(json.GetProperty("skippedActions").EnumerateArray());
        Assert.Equal("Alert sent successfully", json.GetProperty("message").GetString());
        Assert.Equal(["disk full"], _action.Messages);

        _server.Stop(); // Drains the handler, so its event has been raised
        var e = Assert.Single(events);
        Assert.True(e.Success);
        Assert.Equal("send", e.Endpoint);
        Assert.Equal("Ops", e.Details);
    }

    [Theory]
    [InlineData("""{"groupName":"Ops","message":"m"}""", "m")]
    [InlineData("""{"GroupName":"Ops","CustomMessage":"c"}""", "c")]
    [InlineData("""{"groupName":"Ops","message":"m","customMessage":"c"}""", "m")]
    [InlineData("""{"groupName":"Ops","customMessage":"c","message":"m"}""", "m")]
    [InlineData("""{"groupName":"Ops","message":null,"customMessage":"c"}""", "c")]
    [InlineData("""{"groupName":"Ops"}""", "")]
    public async Task Send_MessageFields_MessageWinsOverCustomMessage(string body, string expected)
    {
        var (status, _) = await SendJsonAsync(body);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal([expected], _action.Messages);
    }

    [Theory]
    [InlineData("application/json")]
    [InlineData("application/json; charset=utf-8")]
    [InlineData("application/x-www-form-urlencoded")] // curl -d without a Content-Type header
    [InlineData(null)]
    public async Task Send_Utf8Body_KeepsTextForAnyContentType(string? contentType)
    {
        const string text = "溫度過高 🔥 é";
        var content = new ByteArrayContent(Encoding.UTF8.GetBytes($$"""{"groupName":"Ops","message":"{{text}}"}"""));
        content.Headers.ContentType = contentType == null ? null : MediaTypeHeaderValue.Parse(contentType);

        var (status, _) = await PostAsync(content);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal([text], _action.Messages);
    }

    [Fact]
    public async Task Send_BodySplitOverSeveralPackets_IsReadCompletely()
    {
        const string text = "分段 message";
        var body = Encoding.UTF8.GetBytes($$"""{"groupName":"Ops","message":"{{text}}"}""");
        var insideCharacter = Array.FindIndex(body, b => b >= 0x80) + 1;

        using var tcp = await ConnectAsync();
        var stream = tcp.GetStream();
        await stream.WriteAsync(RawHeaders(body.Length), Ct);
        foreach (var part in new[] { body[..5], body[5..insideCharacter], body[insideCharacter..] })
        {
            await Task.Delay(40, Ct);
            await stream.WriteAsync(part, Ct);
        }

        var (status, _) = await ReadRawResponseAsync(stream);

        Assert.Equal(200, status);
        Assert.Equal([text], _action.Messages);
    }

    [Fact]
    public async Task Send_AllActionsSkipped_ReportsNotSent()
    {
        _action.Respond = _ => Task.FromResult(AlertActionExecuteResult.Skipped("cooldown"));

        var (status, json) = await SendJsonAsync("""{"groupName":"Ops","message":"x"}""");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(0, json.GetProperty("executedActions").GetInt32());
        Assert.Equal(["act1"], Strings(json, "skippedActions"));
        Assert.Equal("Alert not sent: all actions were skipped (cooldown)", json.GetProperty("message").GetString());
    }

    [Fact]
    public async Task Send_SomeActionsSkipped_ReportsBoth()
    {
        _alertService.RegisterAction(new FakeAction("act2")
        {
            Respond = _ => Task.FromResult(AlertActionExecuteResult.Skipped("cooldown"))
        });
        _alertService.RegisterGroup(AlertGroup.Create("Ops", "{message}", "act1", "act2"));

        var (_, json) = await SendJsonAsync("""{"groupName":"Ops","message":"x"}""");

        Assert.Equal(1, json.GetProperty("executedActions").GetInt32());
        Assert.Equal(["act2"], Strings(json, "skippedActions"));
        Assert.Equal("Alert sent successfully", json.GetProperty("message").GetString());
    }

    [Fact]
    public async Task Send_NoEnabledActions_ReportsNotSent()
    {
        _action.IsEnabled = false;

        var (status, json) = await SendJsonAsync("""{"groupName":"Ops","message":"x"}""");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("Alert not sent: the group has no enabled actions", json.GetProperty("message").GetString());
        Assert.Empty(_action.Messages);
    }

    [Fact]
    public async Task Send_FailedAndMissingActions_Returns400WithTheirIds()
    {
        _action.Respond = _ => Task.FromResult(AlertActionExecuteResult.Fail("boom"));
        _alertService.RegisterGroup(AlertGroup.Create("Ops", "{message}", "act1", "ghost"));

        var (status, json) = await SendJsonAsync("""{"groupName":"Ops","message":"x"}""");

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.False(json.GetProperty("success").GetBoolean());
        Assert.Equal(["act1"], Strings(json, "failedActions"));
        Assert.Equal(["ghost"], Strings(json, "missingActions"));
    }

    #endregion

    #region Bad requests

    [Fact]
    public async Task Send_UnknownGroup_Returns400NamingTheGroup()
    {
        var (status, json) = await SendJsonAsync("""{"groupName":"Nope","message":"x"}""");

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.False(json.GetProperty("success").GetBoolean());
        Assert.Contains("Nope", json.GetProperty("error").GetString());
        Assert.Empty(_action.Messages);
    }

    [Theory]
    [InlineData("", "Invalid JSON")]
    [InlineData("not json", "Invalid JSON")]
    [InlineData("""{"groupName":"Ops","message":"x" """, "Invalid JSON")]
    [InlineData("""{"groupName":5}""", "Invalid JSON")]
    [InlineData("[]", "Invalid JSON")]
    [InlineData("null", "groupName is required")]
    [InlineData("{}", "groupName is required")]
    [InlineData("""{"groupName":"  ","message":"x"}""", "groupName is required")]
    public async Task Send_InvalidBody_Returns400(string body, string expectedMessage)
    {
        var (status, json) = await SendJsonAsync(body);

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.StartsWith(expectedMessage, json.GetProperty("message").GetString());
        Assert.Empty(_action.Messages);
    }

    [Fact]
    public async Task Send_ContentLengthOverLimit_Returns413WithoutReadingBody()
    {
        using var tcp = await ConnectAsync();
        var stream = tcp.GetStream();

        // The body is never sent: the header alone must be enough to reject the request
        await stream.WriteAsync(RawHeaders(MaxBodySize + 1), Ct);
        var (status, json) = await ReadRawResponseAsync(stream);

        Assert.Equal(413, status);
        Assert.Equal(MaxBodySize, json.GetProperty("maxSize").GetInt64());
        Assert.Equal(MaxBodySize + 1, json.GetProperty("receivedSize").GetInt64());
    }

    [Fact]
    public async Task Send_ChunkedBodyOverLimit_Returns413()
    {
        var (status, json) = await PostAsync(PaddedBody(MaxBodySize + 1), chunked: true);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, status);
        Assert.Equal(JsonValueKind.Null, json.GetProperty("receivedSize").ValueKind);
        Assert.Empty(_action.Messages);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Send_BodyExactlyAtLimit_IsAccepted(bool chunked)
    {
        var (status, _) = await PostAsync(PaddedBody(MaxBodySize), chunked);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(["x"], _action.Messages);
    }

    #endregion

    #region Robustness

    [Fact]
    public async Task Request_MoreThan30PerMinute_Returns429ExceptHealth()
    {
        // Rejected requests count too, otherwise keys could be guessed without limit
        for (var i = 0; i < 30; i++)
        {
            var (status, _) = await SendJsonAsync("{}", i % 2 == 0 ? "wrong" : ApiKey);
            Assert.NotEqual(HttpStatusCode.TooManyRequests, status);
        }

        using var request = Authorized(HttpMethod.Post, "/api/send");
        request.Content = JsonContent("""{"groupName":"Ops","message":"x"}""");
        using var limited = await _client.SendAsync(request, Ct);
        var (healthStatus, _) = await SendAsync(new HttpRequestMessage(HttpMethod.Get, "/api/health"));

        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(60), limited.Headers.RetryAfter?.Delta);
        Assert.Empty(_action.Messages);
        Assert.Equal(HttpStatusCode.OK, healthStatus);
    }

    [Fact]
    public async Task Send_HandlerThrows_Returns500AndKeepsServing()
    {
        EventHandler<AlertExecutedEventArgs> fail = (_, _) => throw new InvalidOperationException("listener failed");
        _alertService.AlertExecuted += fail;
        var (failedStatus, json) = await SendJsonAsync("""{"groupName":"Ops","message":"1"}""");
        _alertService.AlertExecuted -= fail;
        var (nextStatus, _) = await SendJsonAsync("""{"groupName":"Ops","message":"2"}""");

        Assert.Equal(HttpStatusCode.InternalServerError, failedStatus);
        Assert.Equal("Internal Server Error", json.GetProperty("error").GetString());
        Assert.Equal(HttpStatusCode.OK, nextStatus);
    }

    [Fact]
    public async Task Send_ClientDisconnectsMidBody_KeepsServing()
    {
        using (var tcp = await ConnectAsync())
        {
            await tcp.GetStream().WriteAsync(RawHeaders(100), Ct);
            await tcp.GetStream().WriteAsync("{\"groupName\":\"Ops\""u8.ToArray(), Ct);
            tcp.LingerState = new LingerOption(true, 0); // Reset instead of a clean close
        }

        var (status, _) = await SendJsonAsync("""{"groupName":"Ops","message":"after"}""");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(["after"], _action.Messages);
    }

    #endregion

    #region Start and stop

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void Start_WithoutApiKey_Throws(string? key)
    {
        using var server = new HttpApiServer(_alertService, GetFreePort(), key!);

        Assert.Throws<InvalidOperationException>(server.Start);
        Assert.False(server.IsRunning);
    }

    [Fact]
    public async Task Stop_ThenStart_ServesAgainOnSamePort()
    {
        var (before, _) = await SendJsonAsync("""{"groupName":"Ops","message":"1"}""");

        _server.Stop();
        Assert.False(_server.IsRunning);
        using (var stoppedClient = CreateClient(_port))
        {
            // Refused connection, or an error status when http.sys still has the port open
            await Assert.ThrowsAsync<HttpRequestException>(() => stoppedClient.GetStringAsync("/api/health", Ct));
        }

        _server.Start();
        Assert.True(_server.IsRunning);
        using var client = CreateClient(_port);
        var (after, _) = await SendJsonAsync("""{"groupName":"Ops","message":"2"}""", client: client);

        Assert.Equal(HttpStatusCode.OK, before);
        Assert.Equal(HttpStatusCode.OK, after);
        Assert.Equal(["1", "2"], _action.Messages);
    }

    [Fact]
    public async Task Start_PortInUse_ThrowsAndSucceedsOnceFree()
    {
        using var second = new HttpApiServer(_alertService, _port, "second-key");

        Assert.Throws<HttpListenerException>(second.Start);
        Assert.False(second.IsRunning);

        _server.Stop();
        second.Start();
        using var client = CreateClient(_port);
        var (status, _) = await SendJsonAsync("""{"groupName":"Ops","message":"x"}""", "second-key", client);

        Assert.True(second.IsRunning);
        Assert.Equal(HttpStatusCode.OK, status);
    }

    [Fact]
    public async Task Stop_RequestInProgress_LetsItFinish()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _action.Respond = async _ =>
        {
            entered.SetResult();
            await release.Task;
            return AlertActionExecuteResult.Ok();
        };

        var request = SendJsonAsync("""{"groupName":"Ops","message":"slow"}""");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        var stop = Task.Run(_server.Stop, Ct);
        await Task.Delay(100, Ct);
        var stoppedEarly = stop.IsCompleted;
        release.SetResult();
        var (status, json) = await request;
        await stop.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        Assert.False(stoppedEarly);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(1, json.GetProperty("executedActions").GetInt32());
        Assert.False(_server.IsRunning);
    }

    #endregion

    #region Helpers

    private (HttpApiServer Server, int Port) StartOnFreePort()
    {
        // Another process can take the port between the probe and Start()
        for (var attempt = 1; ; attempt++)
        {
            var port = GetFreePort();
            var server = new HttpApiServer(_alertService, port, ApiKey);
            try
            {
                server.Start();
                return (server, port);
            }
            catch (HttpListenerException) when (attempt < 5)
            {
                server.Dispose();
            }
        }
    }

    private static int GetFreePort()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        return ((IPEndPoint)probe.LocalEndpoint).Port;
    }

    /// <summary>
    /// The host name must be localhost (Windows without admin rights binds only that prefix), but the
    /// connection always uses 127.0.0.1 so the rate limiter sees a single address
    /// </summary>
    private static HttpClient CreateClient(int port) => new(new SocketsHttpHandler
    {
        UseProxy = false,
        ConnectCallback = async (_, ct) =>
        {
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(IPAddress.Loopback, port, ct);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
    })
    {
        BaseAddress = new Uri($"http://localhost:{port}"),
        Timeout = TimeSpan.FromSeconds(20)
    };

    private static HttpRequestMessage Authorized(HttpMethod method, string path)
    {
        var request = new HttpRequestMessage(method, path);
        request.Headers.Add("X-API-Key", ApiKey);
        return request;
    }

    private static StringContent JsonContent(string body) => new(body, Encoding.UTF8, "application/json");

    private static ByteArrayContent PaddedBody(int size)
        => new(Encoding.ASCII.GetBytes("""{"groupName":"Ops","message":"x"}""".PadRight(size)));

    private async Task<(HttpStatusCode Status, JsonElement Json)> SendJsonAsync(
        string body, string? key = ApiKey, HttpClient? client = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/send") { Content = JsonContent(body) };
        if (key != null) request.Headers.Add("X-API-Key", key);
        return await SendAsync(request, client);
    }

    private async Task<(HttpStatusCode Status, JsonElement Json)> PostAsync(HttpContent content, bool chunked = false)
    {
        using var request = Authorized(HttpMethod.Post, "/api/send");
        request.Content = content;
        if (chunked) request.Headers.TransferEncodingChunked = true;
        return await SendAsync(request);
    }

    private async Task<(HttpStatusCode Status, JsonElement Json)> SendAsync(HttpRequestMessage request, HttpClient? client = null)
    {
        using var response = await (client ?? _client).SendAsync(request, Ct);
        var body = await response.Content.ReadAsStringAsync(Ct);
        return (response.StatusCode, JsonSerializer.Deserialize<JsonElement>(body));
    }

    private async Task<TcpClient> ConnectAsync()
    {
        var tcp = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
        await tcp.ConnectAsync(IPAddress.Loopback, _port, Ct);
        return tcp;
    }

    private byte[] RawHeaders(int contentLength) => Encoding.ASCII.GetBytes(
        $"POST /api/send HTTP/1.1\r\nHost: localhost:{_port}\r\nX-API-Key: {ApiKey}\r\n" +
        $"Content-Type: application/json\r\nContent-Length: {contentLength}\r\n\r\n");

    private static async Task<(int Status, JsonElement Json)> ReadRawResponseAsync(NetworkStream stream)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));

        // The server escapes non-ASCII text, so characters and bytes are the same here
        using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
        var statusLine = await reader.ReadLineAsync(timeout.Token);
        var length = 0;
        while (await reader.ReadLineAsync(timeout.Token) is { Length: > 0 } header)
        {
            if (header.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                length = int.Parse(header["Content-Length:".Length..]);
        }

        var body = new char[length];
        await reader.ReadBlockAsync(body, timeout.Token);
        return (int.Parse(statusLine!.Split(' ')[1]), JsonSerializer.Deserialize<JsonElement>(new string(body)));
    }

    private ConcurrentQueue<HttpApiRequestEventArgs> RecordEvents()
    {
        var events = new ConcurrentQueue<HttpApiRequestEventArgs>();
        _server.RequestProcessed += (_, e) => events.Enqueue(e);
        return events;
    }

    private static string?[] Strings(JsonElement json, string property)
        => json.GetProperty(property).EnumerateArray().Select(e => e.GetString()).ToArray();

    private sealed class FakeAction(string instanceId) : IAlertAction
    {
        public ConcurrentQueue<string> Messages { get; } = new();
        public Func<string, Task<AlertActionExecuteResult>> Respond { get; set; }
            = _ => Task.FromResult(AlertActionExecuteResult.Ok());

        public string InstanceId => instanceId;
        public AlertActionType ActionType => AlertActionType.HttpWebhook;
        public string DisplayName => instanceId;
        public bool IsEnabled { get; set; } = true;

        public Task<AlertActionExecuteResult> ExecuteAsync(string message)
        {
            Messages.Enqueue(message);
            return Respond(message);
        }

        public AlertActionValidationResult Validate() => AlertActionValidationResult.Valid();
    }

    #endregion
}
