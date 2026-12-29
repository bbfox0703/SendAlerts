using SendAlerts.Core.Interfaces;
using SendAlerts.Models;
using SendAlerts.Services;

namespace SendAlerts.Tests;

public class AlertActionFactoryMappingTests
{
    private const string DiscordUrl = "https://discord.com/api/webhooks/123/abc";

    [Fact]
    public void Create_CommandLine_MapsAllSettings()
    {
        var config = AlertActionConfig.CreateCommandLine("cmd1", "echo {message}", 42);
        config.DebugMode = true;
        config.IsEnabled = false;

        var action = Assert.IsType<CommandLineAlertAction>(AlertActionFactory.Create(config));

        Assert.Equal("cmd1", action.InstanceId);
        Assert.Equal("echo {message}", action.Command);
        Assert.Equal(42, action.CooldownSeconds);
        Assert.True(action.DebugMode);
        Assert.False(action.IsEnabled);
    }

    [Fact]
    public void Create_Telegram_MapsAllSettings()
    {
        var config = AlertActionConfig.CreateTelegram("tg1", "123:ABC", "-100", 42);
        config.DebugMode = true;
        config.IsEnabled = false;

        var action = Assert.IsType<TelegramAlertAction>(AlertActionFactory.Create(config));

        Assert.Equal("tg1", action.InstanceId);
        Assert.Equal("123:ABC", action.BotToken);
        Assert.Equal("-100", action.ChatId);
        Assert.Equal(42, action.CooldownSeconds);
        Assert.True(action.DebugMode);
        Assert.False(action.IsEnabled);
    }

    [Fact]
    public void Create_Discord_MapsAllSettings()
    {
        var config = AlertActionConfig.CreateDiscord("dc1", DiscordUrl, "Bot", 42);
        config.DebugMode = true;
        config.IsEnabled = false;

        var action = Assert.IsType<DiscordWebhookAlertAction>(AlertActionFactory.Create(config));

        Assert.Equal("dc1", action.InstanceId);
        Assert.Equal(DiscordUrl, action.WebhookUrl);
        Assert.Equal("Bot", action.Username);
        Assert.Equal(42, action.CooldownSeconds);
        Assert.True(action.DebugMode);
        Assert.False(action.IsEnabled);
    }

    [Fact]
    public void Create_Discord_MentionsAreOptIn()
    {
        var config = AlertActionConfig.CreateDiscord("dc1", DiscordUrl);
        Assert.False(Assert.IsType<DiscordWebhookAlertAction>(AlertActionFactory.Create(config)).AllowMentions);

        config.DiscordAllowMentions = true;
        Assert.True(Assert.IsType<DiscordWebhookAlertAction>(AlertActionFactory.Create(config)).AllowMentions);
    }

    [Theory]
    [InlineData("http://discord.com/api/webhooks/123/abc", DiscordUrl)]
    [InlineData("HTTP://discord.com:80/api/webhooks/123/abc", DiscordUrl)]
    [InlineData("http://discord.com:8080/api/webhooks/123/abc", DiscordUrl)]
    [InlineData("http://discordapp.com/api/webhooks/123/a-b_c?thread_id=9", "https://discordapp.com/api/webhooks/123/a-b_c?thread_id=9")]
    [InlineData(DiscordUrl, DiscordUrl)]
    public void Create_DiscordHttpUrl_IsUpgradedToHttps(string url, string expected)
    {
        var config = AlertActionConfig.CreateDiscord("dc1", url, "Bot");
        config.DiscordAllowMentions = true;

        var action = Assert.IsType<DiscordWebhookAlertAction>(AlertActionFactory.Create(config));

        Assert.Equal(expected, action.WebhookUrl);
        Assert.True(action.Validate().IsValid);
        // The other settings survive the upgrade, and the caller's config is not modified
        Assert.Equal("Bot", action.Username);
        Assert.True(action.AllowMentions);
        Assert.Equal(url, config.DiscordWebhookUrl);
    }

    [Theory]
    [InlineData("http://evil.example/api/webhooks/123/abc")]
    [InlineData("https://discord.com.evil.example/api/webhooks/123/abc")]
    [InlineData("http://discord.com/other")]
    [InlineData("ftp://discord.com/api/webhooks/123/abc")]
    [InlineData("discord.com/api/webhooks/123/abc")]
    [InlineData(null)]
    public void Create_InvalidDiscordUrl_ReturnsNull(string? url)
    {
        Assert.Null(AlertActionFactory.Create(AlertActionConfig.CreateDiscord("dc1", url!)));
    }

    [Fact]
    public void Create_UnknownType_ReturnsNull()
    {
        Assert.Null(AlertActionFactory.Create(new AlertActionConfig { InstanceId = "x", ActionType = (AlertActionType)999 }));
    }
}
