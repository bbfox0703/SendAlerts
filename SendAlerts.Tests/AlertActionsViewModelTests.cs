using System.Diagnostics;
using SendAlerts.Interfaces;
using SendAlerts.Models;
using SendAlerts.Services;
using SendAlerts.ViewModels;

namespace SendAlerts.Tests;

[Collection(GlobalStateCollection.Name)]
public sealed class AlertActionsViewModelTests : IDisposable
{
    private readonly FakeSettingsService _service = new(new AppSettings
    {
        AlertActions =
        [
            AlertActionConfig.CreateCommandLine("Log", "echo 1"),
            AlertActionConfig.CreateTelegram("Chat", "123:abc", "42")
        ],
        AlertGroups =
        [
            AlertGroup.Create("Ops", "{message}", "LOG", "Chat"),
            AlertGroup.Create("Dev", "{message}", "Chat")
        ]
    });
    private readonly ViewModelTestScope _scope;

    public AlertActionsViewModelTests() => _scope = new ViewModelTestScope(_service);

    public void Dispose() => _scope.Dispose();

    private static AlertActionsViewModel CreateSelecting(string instanceId)
    {
        var vm = new AlertActionsViewModel();
        vm.SelectedAction = vm.Actions.Single(a => a.InstanceId == instanceId);
        return vm;
    }

    [Fact]
    public async Task AddAction_ThenSave_PersistsAndReloadsAlertService()
    {
        var alerts = new AlertService();
        ServiceLocator.AlertService = alerts;
        var vm = new AlertActionsViewModel();
        vm.AddActionRequested += () => Task.FromResult<AlertActionConfig?>(AlertActionConfig.CreateCommandLine("New", "echo 2"));

        await vm.AddActionCommand.ExecuteAsync(null);
        Assert.True(vm.HasChanges);
        Assert.Equal(2, _service.Load().AlertActions.Count);
        vm.SaveCommand.Execute(null);

        Assert.False(vm.HasChanges);
        Assert.Equal("Settings saved", vm.StatusMessage);
        var stored = _service.Load();
        Assert.Equal(["Log", "Chat", "New"], stored.AlertActions.Select(a => a.InstanceId));
        Assert.True(stored.UseAlertCenterMode);
        Assert.NotNull(alerts.GetAction("New"));
        Assert.True(alerts.GroupExists("Ops"));
    }

    [Fact]
    public async Task AddAction_DuplicateIdInOtherCase_IsRejected()
    {
        var vm = new AlertActionsViewModel();
        vm.AddActionRequested += () => Task.FromResult<AlertActionConfig?>(AlertActionConfig.CreateCommandLine("LOG", "echo 2"));

        await vm.AddActionCommand.ExecuteAsync(null);

        Assert.Equal("ID already exists: LOG", vm.StatusMessage);
        Assert.Equal(["Log", "Chat"], vm.Actions.Select(a => a.InstanceId));
        Assert.False(vm.HasChanges);
    }

    [Fact]
    public async Task AddAction_DialogCancelled_ChangesNothing()
    {
        var vm = new AlertActionsViewModel();
        vm.AddActionRequested += () => Task.FromResult<AlertActionConfig?>(null);

        await vm.AddActionCommand.ExecuteAsync(null);

        Assert.Equal(2, vm.Actions.Count);
        Assert.False(vm.HasChanges);
    }

    [Fact]
    public async Task EditAction_Renamed_UpdatesReferencingGroups()
    {
        var vm = CreateSelecting("Log");
        vm.EditActionRequested += _ => Task.FromResult<AlertActionConfig?>(AlertActionConfig.CreateCommandLine("Audit", "echo 9"));

        await vm.EditActionCommand.ExecuteAsync(null);
        vm.SaveCommand.Execute(null);

        Assert.Equal("Audit", vm.SelectedAction?.InstanceId);
        var stored = _service.Load();
        Assert.Equal(["Audit", "Chat"], stored.AlertActions.Select(a => a.InstanceId));
        Assert.Equal("echo 9", stored.AlertActions[0].Command);
        // The group refers to "LOG": references are matched without case
        Assert.Equal(["Audit", "Chat"], stored.AlertGroups[0].ActionInstanceIds);
        Assert.Equal(["Chat"], stored.AlertGroups[1].ActionInstanceIds);
    }

    [Fact]
    public async Task EditAction_RenamedToOrphanedReference_DoesNotDuplicateIt()
    {
        var settings = _service.Load();
        settings.AlertGroups[0].ActionInstanceIds = ["Log", "audit"];
        _service.Save(settings);
        var vm = CreateSelecting("Log");
        vm.EditActionRequested += _ => Task.FromResult<AlertActionConfig?>(AlertActionConfig.CreateCommandLine("Audit", "echo 9"));

        await vm.EditActionCommand.ExecuteAsync(null);
        vm.SaveCommand.Execute(null);

        Assert.Equal(["Audit"], _service.Load().AlertGroups[0].ActionInstanceIds);
    }

    [Fact]
    public async Task EditAction_OnlyCaseChanged_IsAccepted()
    {
        var vm = CreateSelecting("Log");
        vm.EditActionRequested += _ => Task.FromResult<AlertActionConfig?>(AlertActionConfig.CreateCommandLine("log", "echo 1"));

        await vm.EditActionCommand.ExecuteAsync(null);

        Assert.Equal("Updated: log", vm.StatusMessage);
        Assert.Equal("log", vm.Actions[0].InstanceId);
    }

    [Fact]
    public async Task EditAction_IdOfOtherActionInOtherCase_IsRejected()
    {
        var vm = CreateSelecting("Log");
        vm.EditActionRequested += _ => Task.FromResult<AlertActionConfig?>(AlertActionConfig.CreateCommandLine("CHAT", "echo 1"));

        await vm.EditActionCommand.ExecuteAsync(null);
        vm.SaveCommand.Execute(null);

        var stored = _service.Load();
        Assert.Equal(["Log", "Chat"], stored.AlertActions.Select(a => a.InstanceId));
        Assert.Equal(["LOG", "Chat"], stored.AlertGroups[0].ActionInstanceIds);
        Assert.Equal(["Log", "Chat"], vm.Actions.Select(a => a.InstanceId));
    }

    [Fact]
    public void DeleteAction_ReferencedInOtherCase_IsRefusedAndNamesGroup()
    {
        var vm = CreateSelecting("Log");

        vm.DeleteActionCommand.Execute(null);

        Assert.Equal("Cannot delete: referenced by groups [Ops]", vm.StatusMessage);
        Assert.Equal(2, vm.Actions.Count);
        Assert.False(vm.HasChanges);
    }

    [Fact]
    public void DeleteAction_Unreferenced_IsRemoved()
    {
        var settings = _service.Load();
        settings.AlertGroups[0].RemoveAction("Log");
        _service.Save(settings);
        var vm = CreateSelecting("Log");

        vm.DeleteActionCommand.Execute(null);
        vm.SaveCommand.Execute(null);

        Assert.Equal(["Chat"], vm.Actions.Select(a => a.InstanceId));
        Assert.Equal(["Chat"], _service.Load().AlertActions.Select(a => a.InstanceId));
    }

    [Fact]
    public void Save_ServiceThrows_ShowsErrorAndKeepsLiveActions()
    {
        var alerts = new AlertService();
        ServiceLocator.AlertService = alerts;
        var vm = CreateSelecting("Log");
        vm.ToggleEnabledCommand.Execute(null);
        _service.SaveException = new UnauthorizedAccessException("denied");

        vm.SaveCommand.Execute(null);

        Assert.Equal("Save failed: denied", vm.StatusMessage);
        Assert.True(vm.HasChanges);
        Assert.Equal(0, alerts.ActionCount);
    }

    [Fact]
    public void ToggleEnabled_ThenReload_DiscardsUnsavedChange()
    {
        var vm = CreateSelecting("Log");

        vm.ToggleEnabledCommand.Execute(null);
        Assert.False(vm.SelectedAction!.IsEnabled);
        Assert.Equal("Log: Disabled", vm.StatusMessage);
        vm.ReloadCommand.Execute(null);

        Assert.True(vm.Actions[0].IsEnabled);
        Assert.False(vm.HasChanges);
    }

    [Fact]
    public void ToggleEnabled_UndecryptableCredential_IsKeptOnSave()
    {
        var settings = _service.Load();
        settings.AlertActions[1].TelegramBotToken = "ENC:unreadable";
        _service.Save(settings);
        var vm = CreateSelecting("Chat");

        vm.ToggleEnabledCommand.Execute(null);
        vm.SaveCommand.Execute(null);

        var stored = _service.Load().AlertActions[1];
        Assert.False(stored.IsEnabled);
        Assert.Equal("ENC:unreadable", stored.TelegramBotToken);
    }

    [Fact]
    public async Task TestAction_DebugMode_ReportsSuccess()
    {
        var settings = _service.Load();
        settings.AlertActions[0].DebugMode = true;
        _service.Save(settings);
        var vm = CreateSelecting("Log");

        await vm.TestActionCommand.ExecuteAsync(null);

        Assert.StartsWith("Sent: Log - [DEBUG]", vm.StatusMessage);
        Assert.False(vm.IsTesting);
    }

    [Fact]
    public async Task TestAction_InvalidConfig_ReportsCannotCreate()
    {
        var settings = _service.Load();
        settings.AlertActions[0].Command = "";
        _service.Save(settings);
        var vm = CreateSelecting("Log");

        await vm.TestActionCommand.ExecuteAsync(null);

        Assert.Equal("Cannot create action: Log", vm.StatusMessage);
        Assert.False(vm.IsTesting);
    }

    [Fact]
    public async Task TestAction_SelectionClearedWhileRunning_StillReportsFailure()
    {
        var vm = CreateSelecting("Log");
        var wasTesting = false;
        // Throws before any process exists, so nothing is ever started
        ServiceLocator.ShellCommandProvider = new ThrowingShell(() =>
        {
            wasTesting = vm.IsTesting;
            vm.SelectedAction = null;
        });

        await vm.TestActionCommand.ExecuteAsync(null);

        Assert.True(wasTesting);
        Assert.StartsWith("Send failed: Log - ", vm.StatusMessage);
        Assert.Contains("no shell", vm.StatusMessage);
        Assert.False(vm.IsTesting);
    }

    [Fact]
    public async Task Commands_WithoutSettingsService_DoNothing()
    {
        ServiceLocator.SettingsService = null;
        var vm = new AlertActionsViewModel();
        vm.AddActionRequested += () => throw new InvalidOperationException("dialog must not open");

        await vm.AddActionCommand.ExecuteAsync(null);
        vm.SaveCommand.Execute(null);

        Assert.Empty(vm.Actions);
        Assert.Equal(string.Empty, vm.StatusMessage);
    }

    [Theory]
    [InlineData("https://discord.com/api/webhooks/123456789012/secretToken", "Webhook: ...789012")]
    [InlineData("https://discord.com/api/webhooks/12/secretToken", "Webhook: ...12")]
    [InlineData("https://example.com/a/very/long/path/x", "https://example.com/a/very/...")]
    [InlineData("ENC:unreadable", "")]
    [InlineData(null, "")]
    public void Description_DiscordUrl_HidesTokenAndCiphertext(string? url, string expected)
        => Assert.Equal(expected, new AlertActionConfigItem(AlertActionConfig.CreateDiscord("D", url!)).Description);

    [Theory]
    [InlineData(40, 40, false)]
    [InlineData(41, 40, true)]
    public void Description_Command_IsTruncatedTo40Characters(int length, int expectedLength, bool ellipsis)
    {
        var description = new AlertActionConfigItem(AlertActionConfig.CreateCommandLine("C", new string('x', length))).Description;

        Assert.Equal(expectedLength, description.Length);
        Assert.Equal(ellipsis, description.EndsWith("...", StringComparison.Ordinal));
    }

    private sealed class ThrowingShell(Action onCreate) : IShellCommandProvider
    {
        public ProcessStartInfo CreateStartInfo(string command)
        {
            onCreate();
            throw new InvalidOperationException("no shell");
        }
    }
}
