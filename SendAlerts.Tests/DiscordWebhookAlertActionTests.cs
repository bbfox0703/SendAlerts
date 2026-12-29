using System.Net;
using System.Text.Json;
using SendAlerts.Services;

namespace SendAlerts.Tests;

public class DiscordWebhookAlertActionTests
{
    private const string ValidUrl = "https://discord.com/api/webhooks/123/abc";
    private const int ContentLimit = 2000;

    private static DiscordWebhookAlertAction CreateAction(FakeHttpHandler handler, int cooldownSeconds = 0, string url = ValidUrl, string? username = null)
        => new("dc1", url, username, cooldownSeconds, httpClient: new HttpClient(handler));

    private static JsonElement Payload(FakeHttpHandler handler)
        => JsonSerializer.Deserialize<JsonElement>(handler.Requests[^1].Body);

    private static async Task<string> SendAndGetContentAsync(string message)
    {
        var handler = new FakeHttpHandler();
        var result = await CreateAction(handler).ExecuteAsync(message);
        Assert.True(result.Success, result.Message);
        return Payload(handler).GetProperty("content").GetString()!;
    }

    #region Payload

    [Fact]
    public async Task ExecuteAsync_Success_PostsMessageToWebhook()
    {
        var handler = new FakeHttpHandler();

        var result = await CreateAction(handler, username: "GPU Bot").ExecuteAsync("GPU \"hot\" <85°C> 溫度");

        Assert.True(result.Success);
        Assert.False(result.WasSkipped);
        Assert.Equal(ValidUrl, Assert.Single(handler.Requests).Uri!.AbsoluteUri);
        Assert.Equal("GPU Bot", Payload(handler).GetProperty("username").GetString());
        Assert.Contains("\n\nGPU \"hot\" <85°C> 溫度\n\n", Payload(handler).GetProperty("content").GetString());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    public async Task ExecuteAsync_BlankUsername_UsesDefaultName(string? username)
    {
        var handler = new FakeHttpHandler();

        await CreateAction(handler, username: username).ExecuteAsync("test");

        Assert.Equal("SendAlerts", Payload(handler).GetProperty("username").GetString());
    }

    [Fact]
    public async Task ExecuteAsync_Default_SuppressesAllMentions()
    {
        var handler = new FakeHttpHandler();

        await CreateAction(handler).ExecuteAsync("@everyone <@123>");

        // An empty array is required: without the field Discord parses every mention
        var parse = Payload(handler).GetProperty("allowed_mentions").GetProperty("parse");
        Assert.Equal(JsonValueKind.Array, parse.ValueKind);
        Assert.Equal(0, parse.GetArrayLength());
    }

    [Fact]
    public async Task ExecuteAsync_AllowMentions_EnablesAllMentionTypes()
    {
        var handler = new FakeHttpHandler();
        var action = CreateAction(handler);
        action.AllowMentions = true;

        await action.ExecuteAsync("@everyone");

        var parse = Payload(handler).GetProperty("allowed_mentions").GetProperty("parse");
        Assert.Equal(["everyone", "roles", "users"], parse.EnumerateArray().Select(e => e.GetString()!).Order());
    }

    #endregion

    #region Truncation

    [Fact]
    public async Task ExecuteAsync_MessageAtLimit_IsSentWhole()
    {
        var overhead = (await SendAndGetContentAsync("x")).Length - 1;
        var message = new string('x', ContentLimit - overhead);

        var content = await SendAndGetContentAsync(message);

        Assert.Equal(ContentLimit, content.Length);
        Assert.Contains(message, content);
    }

    [Fact]
    public async Task ExecuteAsync_MessageOverLimit_IsTruncatedAndKeepsFooter()
    {
        var content = await SendAndGetContentAsync(new string('x', 5000));

        Assert.Equal(ContentLimit, content.Length);
        Assert.Contains("x...\n\n_", content);
        Assert.EndsWith("_", content);
    }

    [Theory]
    [InlineData("")]
    [InlineData("a")] // shifts the pairs so that one of the two cases cuts inside a pair
    public async Task ExecuteAsync_LongEmojiMessage_DoesNotSplitSurrogatePair(string prefix)
    {
        var content = await SendAndGetContentAsync(prefix + string.Concat(Enumerable.Repeat("\U0001F600", 2000)));

        Assert.InRange(content.Length, ContentLimit - 1, ContentLimit);
        Assert.Contains("\U0001F600...", content);
        Assert.DoesNotContain('\uFFFD', content); // a lone surrogate is serialized as U+FFFD
    }

    #endregion

    #region URL validation

    [Theory]
    [InlineData(ValidUrl, true)]
    [InlineData("https://DISCORD.com/api/webhooks/123/abc", true)]
    [InlineData("https://discordapp.com/api/webhooks/123/abc", true)]
    [InlineData("https://ptb.discord.com/api/webhooks/123/abc", true)]
    [InlineData("https://canary.discordapp.com/api/webhooks/123/abc", true)]
    [InlineData("http://discord.com/api/webhooks/123/abc", false)]
    [InlineData("ftp://discord.com/api/webhooks/123/abc", false)]
    [InlineData("https://evildiscord.com/api/webhooks/123/abc", false)]
    [InlineData("https://discord.com.evil.example/api/webhooks/123/abc", false)]
    [InlineData("https://discord.com@evil.example/api/webhooks/123/abc", false)]
    [InlineData("https://evil.example\\@discord.com/api/webhooks/123/abc", false)]
    [InlineData("https://evil.example/api/webhooks/?discord.com", false)]
    [InlineData("https://127.0.0.1/api/webhooks/123/abc", false)]
    [InlineData("https://discord.com/api/users/123", false)]
    [InlineData("https://discord.com/api/webhooks/../users/123", false)]
    [InlineData("https://discord.com/x/api/webhooks/123/abc", false)]
    [InlineData("not a url", false)]
    [InlineData("", false)]
    public async Task WebhookUrl_ValidateAndExecute_AgreeOnAllowedEndpoints(string url, bool allowed)
    {
        var handler = new FakeHttpHandler();
        var action = CreateAction(handler, url: url);

        Assert.Equal(allowed, action.Validate().IsValid);

        var result = await action.ExecuteAsync("test");

        Assert.Equal(allowed, result.Success);
        Assert.Equal(allowed ? 1 : 0, handler.Requests.Count);
    }

    #endregion

    #region Errors and cooldown

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "{\"message\":\"Unknown Webhook\",\"code\":10015}", "HTTP 404: Unknown Webhook")]
    [InlineData(HttpStatusCode.BadGateway, "<html>bad</html>", "HTTP 502: <html>bad</html>")]
    [InlineData(HttpStatusCode.BadRequest, "[1]", "HTTP 400: [1]")]
    [InlineData(HttpStatusCode.Found, "", "HTTP 302: ")]
    public async Task ExecuteAsync_ErrorStatus_ReturnsFailureWithDetail(HttpStatusCode status, string body, string expected)
    {
        var handler = new FakeHttpHandler(_ => new HttpResponseMessage(status) { Content = new StringContent(body) });

        var result = await CreateAction(handler).ExecuteAsync("test");

        Assert.False(result.Success);
        Assert.Equal((int)status, result.StatusCode);
        Assert.Equal(expected, result.Message);
    }

    public static TheoryData<Exception, string> TransportErrors => new()
    {
        { new HttpRequestException("no route"), "網路錯誤: no route" },
        { new TaskCanceledException(), "請求逾時 (10 秒)" },
        { new InvalidOperationException("boom"), "例外: boom" },
    };

    [Theory]
    [MemberData(nameof(TransportErrors), DisableDiscoveryEnumeration = true)]
    public async Task ExecuteAsync_TransportError_FailsAndGivesCooldownBack(Exception error, string expected)
    {
        var fail = true;
        var handler = new FakeHttpHandler(_ => fail ? throw error : new HttpResponseMessage(HttpStatusCode.NoContent));
        var action = CreateAction(handler, cooldownSeconds: 600);

        var failed = await action.ExecuteAsync("test");
        fail = false;
        var retried = await action.ExecuteAsync("test");

        Assert.False(failed.Success);
        Assert.Equal(expected, failed.Message);
        Assert.True(retried.Success);
        Assert.False(retried.WasSkipped);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task ExecuteAsync_AfterErrorStatus_RetriesThenHonoursCooldown()
    {
        var status = HttpStatusCode.InternalServerError;
        var handler = new FakeHttpHandler(_ => new HttpResponseMessage(status));
        var action = CreateAction(handler, cooldownSeconds: 600);

        Assert.False((await action.ExecuteAsync("1")).Success);
        status = HttpStatusCode.NoContent;
        var retried = await action.ExecuteAsync("2");
        var skipped = await action.ExecuteAsync("3");

        Assert.True(retried.Success);
        Assert.False(retried.WasSkipped);
        Assert.True(skipped.Success);
        Assert.True(skipped.WasSkipped);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task ExecuteAsync_BlockedUrl_GivesCooldownBack()
    {
        var handler = new FakeHttpHandler();
        var action = CreateAction(handler, cooldownSeconds: 600, url: "https://evil.example/api/webhooks/1/a");

        Assert.False((await action.ExecuteAsync("1")).Success);
        action.WebhookUrl = ValidUrl;

        Assert.False((await action.ExecuteAsync("2")).WasSkipped);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task ExecuteAsync_ParallelCalls_SendOnce()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new FakeHttpHandler();
        var action = CreateAction(handler, cooldownSeconds: 600);

        var calls = Enumerable.Range(0, 16).Select(async _ =>
        {
            await gate.Task;
            return await action.ExecuteAsync("test");
        }).ToArray();
        gate.SetResult();
        var results = await Task.WhenAll(calls);

        Assert.Single(handler.Requests);
        Assert.Equal(15, results.Count(r => r.WasSkipped));
    }

    [Fact]
    public async Task ExecuteAsync_Disabled_IsSkippedWithoutRequest()
    {
        var handler = new FakeHttpHandler();
        var action = CreateAction(handler);
        action.IsEnabled = false;

        Assert.True((await action.ExecuteAsync("test")).WasSkipped);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task ExecuteAsync_DebugMode_SucceedsWithoutRequest()
    {
        var handler = new FakeHttpHandler();
        var action = CreateAction(handler);
        action.DebugMode = true;

        var result = await action.ExecuteAsync("test");

        Assert.True(result.Success);
        Assert.False(result.WasSkipped);
        Assert.Empty(handler.Requests);
    }

    #endregion
}
