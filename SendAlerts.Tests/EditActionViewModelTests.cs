using System.Text.Json;
using SendAlerts.Core.Interfaces;
using SendAlerts.Models;
using SendAlerts.Services;
using SendAlerts.ViewModels;

namespace SendAlerts.Tests;

[Collection(GlobalStateCollection.Name)]
public sealed class EditActionViewModelTests : IDisposable
{
    private const string DiscordUrl = "https://discord.com/api/webhooks/123456/token";

    private readonly ViewModelTestScope _scope = new();

    public void Dispose() => _scope.Dispose();

    private static AlertActionConfig ValidConfig(AlertActionType type)
    {
        var config = type switch
        {
            AlertActionType.CommandLine => AlertActionConfig.CreateCommandLine("Act", "echo \"{message}\""),
            AlertActionType.Telegram => AlertActionConfig.CreateTelegram("Act", "123:abc", "-42"),
            AlertActionType.Discord => AlertActionConfig.CreateDiscord("Act", DiscordUrl, "Bot"),
            _ => throw new ArgumentOutOfRangeException(nameof(type), type, "Add a sample for the new type")
        };
        config.CooldownSeconds = 77;
        config.IsEnabled = false;
        config.DebugMode = true;
        config.DiscordAllowMentions = type == AlertActionType.Discord;
        return config;
    }

    private static void Fill(EditActionViewModel vm, AlertActionType type)
    {
        vm.SelectedActionType = vm.ActionTypes.Single(t => t.Type == type);
        vm.InstanceId = " Act ";
        vm.Command = "echo \"{message}\"";
        vm.TelegramBotToken = " 123:abc ";
        vm.TelegramChatId = " -42 ";
        vm.DiscordWebhookUrl = $" {DiscordUrl} ";
        vm.DiscordUsername = "Bot";
        vm.DiscordAllowMentions = true;
        vm.CooldownSeconds = 77;
        vm.IsEnabled = false;
        vm.DebugMode = true;
    }

    public static TheoryData<AlertActionType> ImplementedTypes() => [.. AlertActionFactory.GetImplementedTypes()];

    [Theory]
    [MemberData(nameof(ImplementedTypes))]
    public void CreateConfig_EditedWithoutChanges_EqualsOriginal(AlertActionType type)
    {
        var original = ValidConfig(type);

        var result = new EditActionViewModel(original).CreateConfig();

        Assert.NotNull(result);
        Assert.NotSame(original, result);
        Assert.Equal(JsonSerializer.Serialize(original), JsonSerializer.Serialize(result));
    }

    [Theory]
    [MemberData(nameof(ImplementedTypes))]
    public void CreateConfig_NewAction_HoldsOnlyFieldsOfItsTypeTrimmed(AlertActionType type)
    {
        var vm = new EditActionViewModel();
        Fill(vm, type);

        Assert.Equal(JsonSerializer.Serialize(ValidConfig(type)), JsonSerializer.Serialize(vm.CreateConfig()));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DiscordAllowMentions_IsLoadedAndSaved(bool allow)
    {
        var config = AlertActionConfig.CreateDiscord("Act", DiscordUrl);
        config.DiscordAllowMentions = allow;
        var vm = new EditActionViewModel(config);
        Assert.Equal(allow, vm.DiscordAllowMentions);

        vm.DiscordAllowMentions = !allow;

        Assert.Equal(!allow, vm.CreateConfig()!.DiscordAllowMentions);
        Assert.Equal(allow, config.DiscordAllowMentions);
    }

    [Fact]
    public void Constructor_NewAction_DoesNotAllowMentions()
        => Assert.False(new EditActionViewModel().DiscordAllowMentions);

    [Fact]
    public void Constructor_NewAction_OffersOnlyImplementedTypes()
    {
        var vm = new EditActionViewModel();

        Assert.All(vm.ActionTypes, t => Assert.True(AlertActionFactory.IsImplemented(t.Type)));
        Assert.True(vm.CanChangeType);
        Assert.StartsWith("CommandLine_", vm.InstanceId);
    }

    [Fact]
    public void SelectedActionType_Changed_RegeneratesIdOnlyForNewAction()
    {
        var added = new EditActionViewModel();
        var edited = new EditActionViewModel(ValidConfig(AlertActionType.Telegram));

        added.SelectedActionType = added.ActionTypes.Single(t => t.Type == AlertActionType.Discord);
        edited.SelectedActionType = edited.ActionTypes.Single(t => t.Type == AlertActionType.Discord);

        Assert.StartsWith("Discord_", added.InstanceId);
        Assert.Equal("Act", edited.InstanceId);
        Assert.False(edited.CanChangeType);
    }

    public static TheoryData<AlertActionType, string, string> InvalidFields() => new()
    {
        { AlertActionType.CommandLine, nameof(EditActionViewModel.InstanceId), " " },
        { AlertActionType.CommandLine, nameof(EditActionViewModel.Command), " " },
        { AlertActionType.Telegram, nameof(EditActionViewModel.TelegramBotToken), " " },
        { AlertActionType.Telegram, nameof(EditActionViewModel.TelegramChatId), "" },
        { AlertActionType.Discord, nameof(EditActionViewModel.DiscordWebhookUrl), "" },
        { AlertActionType.Discord, nameof(EditActionViewModel.DiscordWebhookUrl), "not a url" },
        { AlertActionType.Discord, nameof(EditActionViewModel.DiscordWebhookUrl), "https://example.com/api/webhooks/1/t" }
    };

    [Theory]
    [MemberData(nameof(InvalidFields))]
    public void Confirm_InvalidField_ShowsErrorAndStaysOpen(AlertActionType type, string property, string value)
    {
        var vm = new EditActionViewModel();
        Fill(vm, type);
        var closed = false;
        vm.CloseRequested += () => closed = true;
        typeof(EditActionViewModel).GetProperty(property)!.SetValue(vm, value);

        vm.ConfirmCommand.Execute(null);

        Assert.True(vm.HasError);
        Assert.NotEmpty(vm.ErrorMessage);
        Assert.False(vm.DialogResult);
        Assert.False(closed);
        Assert.Null(vm.CreateConfig());
    }

    [Fact]
    public void Confirm_AfterErrorIsFixed_ClosesWithResult()
    {
        var vm = new EditActionViewModel();
        var closed = 0;
        vm.CloseRequested += () => closed++;
        vm.ConfirmCommand.Execute(null);
        Assert.True(vm.HasError);

        vm.Command = "echo 1";
        vm.ConfirmCommand.Execute(null);

        Assert.False(vm.HasError);
        Assert.Empty(vm.ErrorMessage);
        Assert.True(vm.DialogResult);
        Assert.Equal(1, closed);
    }

    [Fact]
    public void Cancel_ClosesWithoutResult()
    {
        var vm = new EditActionViewModel(ValidConfig(AlertActionType.CommandLine));
        var closed = false;
        vm.CloseRequested += () => closed = true;

        vm.CancelCommand.Execute(null);

        Assert.True(closed);
        Assert.False(vm.DialogResult);
    }

    [Theory]
    [InlineData(AlertActionType.Telegram)]
    [InlineData(AlertActionType.Discord)]
    public void UndecryptableCredential_IsShownBlankAndAskedForAgain(AlertActionType type)
    {
        const string stored = "ENC:unreadable";
        var config = ValidConfig(type);
        if (type == AlertActionType.Telegram) config.TelegramBotToken = stored;
        else config.DiscordWebhookUrl = stored;
        var before = JsonSerializer.Serialize(config);
        var vm = new EditActionViewModel(config);
        Assert.Equal("", type == AlertActionType.Telegram ? vm.TelegramBotToken : vm.DiscordWebhookUrl);

        // The error says that the stored value is unreadable, not that the field is empty
        Assert.Null(vm.CreateConfig());
        Assert.Contains("無法解密", vm.ErrorMessage);
        Assert.Equal(before, JsonSerializer.Serialize(config));

        vm.TelegramBotToken = "456:def";
        vm.DiscordWebhookUrl = DiscordUrl;
        var result = vm.CreateConfig();
        Assert.NotNull(result);
        Assert.Equal(type == AlertActionType.Telegram ? "456:def" : DiscordUrl,
            type == AlertActionType.Telegram ? result.TelegramBotToken : result.DiscordWebhookUrl);
    }
}
