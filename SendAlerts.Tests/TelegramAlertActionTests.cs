using System.Net;
using System.Text.Json;
using SendAlerts.Services;

namespace SendAlerts.Tests;

public class TelegramAlertActionTests
{
    private const int TextLimit = 4096;

    private static TelegramAlertAction CreateAction(FakeHttpHandler handler, int cooldownSeconds = 0)
        => new("tg1", "123:ABC", "-100200", cooldownSeconds, httpClient: new HttpClient(handler));

    private static JsonElement Payload(FakeHttpHandler handler)
        => JsonSerializer.Deserialize<JsonElement>(handler.Requests[^1].Body);

    private static async Task<string> SendAndGetTextAsync(string message)
    {
        var handler = new FakeHttpHandler();
        var result = await CreateAction(handler).ExecuteAsync(message);
        Assert.True(result.Success, result.Message);
        return Payload(handler).GetProperty("text").GetString()!;
    }

    /// <summary>
    /// The text as Telegram counts it: tags removed, entities decoded
    /// </summary>
    private static string Parse(string html)
        => WebUtility.HtmlDecode(html.Replace("<b>", "").Replace("</b>", "").Replace("<i>", "").Replace("</i>", ""));

    #region Payload

    [Fact]
    public async Task ExecuteAsync_Success_PostsHtmlMessageToBotApi()
    {
        var handler = new FakeHttpHandler();

        var result = await CreateAction(handler).ExecuteAsync("GPU 85°C 溫度");

        Assert.True(result.Success);
        Assert.False(result.WasSkipped);
        Assert.Equal("https://api.telegram.org/bot123:ABC/sendMessage", Assert.Single(handler.Requests).Uri!.AbsoluteUri);
        Assert.Equal("-100200", Payload(handler).GetProperty("chat_id").GetString());
        Assert.Equal("HTML", Payload(handler).GetProperty("parse_mode").GetString());
        Assert.StartsWith("<b>SendAlerts Alert</b>\n\nGPU 85°C 溫度\n\n<i>", Payload(handler).GetProperty("text").GetString());
    }

    [Theory]
    [InlineData("a < b && c > d", "a &lt; b &amp;&amp; c &gt; d")]
    [InlineData("<b>x</b>", "&lt;b&gt;x&lt;/b&gt;")]
    [InlineData("&lt;", "&amp;lt;")]
    public async Task ExecuteAsync_HtmlCharacters_AreEscaped(string message, string expected)
    {
        Assert.Contains($"\n\n{expected}\n\n", await SendAndGetTextAsync(message));
    }

    #endregion

    #region Truncation

    [Theory]
    [InlineData('x')]
    [InlineData('&')] // the escaped text may be longer; only the parsed length counts
    public async Task ExecuteAsync_MessageAtLimit_IsSentWhole(char c)
    {
        var overhead = Parse(await SendAndGetTextAsync("x")).Length - 1;
        var message = new string(c, TextLimit - overhead);

        var parsed = Parse(await SendAndGetTextAsync(message));

        Assert.Equal(TextLimit, parsed.Length);
        Assert.Contains(message, parsed);
    }

    [Theory]
    [InlineData('x', "x")]
    [InlineData('<', "&lt;")]
    public async Task ExecuteAsync_MessageOverLimit_IsTruncatedWithoutCuttingMarkup(char c, string escaped)
    {
        var text = await SendAndGetTextAsync(new string(c, 9000));

        Assert.Equal(TextLimit, Parse(text).Length);
        Assert.Contains($"{escaped}...\n\n<i>", text);
        Assert.EndsWith("</i>", text);
    }

    [Theory]
    [InlineData("")]
    [InlineData("a")] // shifts the pairs so that one of the two cases cuts inside a pair
    public async Task ExecuteAsync_LongEmojiMessage_DoesNotSplitSurrogatePair(string prefix)
    {
        var text = await SendAndGetTextAsync(prefix + string.Concat(Enumerable.Repeat("\U0001F600", 4000)));

        Assert.InRange(Parse(text).Length, TextLimit - 1, TextLimit);
        Assert.Contains("\U0001F600...", text);
        Assert.DoesNotContain('\uFFFD', text); // a lone surrogate is serialized as U+FFFD
    }

    #endregion

    #region Errors and cooldown

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, "{\"ok\":false,\"description\":\"Bad Request: chat not found\"}", "HTTP 400: Bad Request: chat not found")]
    [InlineData(HttpStatusCode.BadGateway, "<html>bad</html>", "HTTP 502: <html>bad</html>")]
    [InlineData(HttpStatusCode.Unauthorized, "{\"ok\":false}", "HTTP 401: {\"ok\":false}")]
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
        var handler = new FakeHttpHandler(_ => fail ? throw error : new HttpResponseMessage(HttpStatusCode.OK));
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
        var status = HttpStatusCode.TooManyRequests;
        var handler = new FakeHttpHandler(_ => new HttpResponseMessage(status));
        var action = CreateAction(handler, cooldownSeconds: 600);

        Assert.False((await action.ExecuteAsync("1")).Success);
        status = HttpStatusCode.OK;
        var retried = await action.ExecuteAsync("2");
        var skipped = await action.ExecuteAsync("3");

        Assert.True(retried.Success);
        Assert.False(retried.WasSkipped);
        Assert.True(skipped.Success);
        Assert.True(skipped.WasSkipped);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Theory]
    [InlineData("", "chat", "Bot Token")]
    [InlineData("token", " ", "Chat ID")]
    public async Task MissingCredentials_FailValidationAndExecution(string token, string chatId, string expectedError)
    {
        var handler = new FakeHttpHandler();
        var action = new TelegramAlertAction("tg1", token, chatId, httpClient: new HttpClient(handler));

        var validation = action.Validate();
        Assert.False(validation.IsValid);
        Assert.Contains(expectedError, validation.ErrorMessage);
        Assert.False((await action.ExecuteAsync("test")).Success);
        Assert.Empty(handler.Requests);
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
