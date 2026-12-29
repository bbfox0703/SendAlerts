using System.Text.Json;
using SendAlerts.Core.Interfaces;
using SendAlerts.Models;
using SendAlerts.Services;
using SendAlerts.ViewModels;

namespace SendAlerts.Tests;

[Collection(GlobalStateCollection.Name)]
public sealed class AlertGroupsViewModelTests : IDisposable
{
    private readonly FakeSettingsService _service = new(new AppSettings
    {
        AlertGroups =
        [
            AlertGroup.Create("Critical", "{message}", "a"),
            AlertGroup.Create("Ops", "{message}", "a", "b")
        ]
    });
    private readonly ViewModelTestScope _scope;

    public AlertGroupsViewModelTests() => _scope = new ViewModelTestScope(_service);

    public void Dispose() => _scope.Dispose();

    private static AlertGroupsViewModel CreateSelecting(string name)
    {
        var vm = new AlertGroupsViewModel();
        vm.SelectedGroup = vm.Groups.Single(g => g.Name == name);
        return vm;
    }

    private static AlertGroupItem Item(string name) => new(AlertGroup.Create(name, "{message}"), 0);

    [Fact]
    public async Task AddGroup_ThenSave_PersistsAndReloadsAlertService()
    {
        var alerts = new AlertService();
        ServiceLocator.AlertService = alerts;
        var vm = new AlertGroupsViewModel();
        vm.AddGroupRequested += () => Task.FromResult<AlertGroup?>(AlertGroup.Create("Dev", "{message}", "a"));

        await vm.AddGroupCommand.ExecuteAsync(null);
        Assert.True(vm.HasChanges);
        Assert.False(alerts.GroupExists("Dev"));
        vm.SaveCommand.Execute(null);

        Assert.False(vm.HasChanges);
        var stored = _service.Load();
        Assert.Equal(["Critical", "Ops", "Dev"], stored.AlertGroups.Select(g => g.Name));
        Assert.True(stored.UseAlertCenterMode);
        Assert.True(alerts.GroupExists("Dev"));
    }

    [Fact]
    public async Task AddGroup_DuplicateNameInOtherCase_IsRejected()
    {
        var vm = new AlertGroupsViewModel();
        vm.AddGroupRequested += () => Task.FromResult<AlertGroup?>(AlertGroup.Create("OPS", "{message}"));

        await vm.AddGroupCommand.ExecuteAsync(null);

        Assert.Equal("ID already exists: OPS", vm.StatusMessage);
        Assert.Equal(2, vm.Groups.Count);
        Assert.False(vm.HasChanges);
    }

    [Fact]
    public async Task EditGroup_NameOfOtherGroupInOtherCase_IsRejected()
    {
        var vm = CreateSelecting("Ops");
        vm.EditGroupRequested += _ => Task.FromResult<AlertGroup?>(AlertGroup.Create("critical", "{message}"));

        await vm.EditGroupCommand.ExecuteAsync(null);
        vm.SaveCommand.Execute(null);

        Assert.Equal(["Critical", "Ops"], _service.Load().AlertGroups.Select(g => g.Name));
        Assert.Equal(["Critical", "Ops"], vm.Groups.Select(g => g.Name));
    }

    [Theory]
    [InlineData("OPS")]
    [InlineData("Night")]
    public async Task EditGroup_Renamed_ReplacesGroupInPlace(string newName)
    {
        var vm = CreateSelecting("Ops");
        vm.EditGroupRequested += _ => Task.FromResult<AlertGroup?>(AlertGroup.Create(newName, "T {message}", "b"));

        await vm.EditGroupCommand.ExecuteAsync(null);
        vm.SaveCommand.Execute(null);

        Assert.Equal(newName, vm.SelectedGroup?.Name);
        var stored = _service.Load().AlertGroups;
        Assert.Equal(["Critical", newName], stored.Select(g => g.Name));
        Assert.Equal("T {message}", stored[1].MessageTemplate);
        Assert.Equal(["b"], stored[1].ActionInstanceIds);
    }

    [Fact]
    public void DeleteGroup_Custom_IsRemoved()
    {
        var vm = CreateSelecting("Ops");

        vm.DeleteGroupCommand.Execute(null);
        vm.SaveCommand.Execute(null);

        Assert.Equal(["Critical"], vm.Groups.Select(g => g.Name));
        Assert.Equal(["Critical"], _service.Load().AlertGroups.Select(g => g.Name));
    }

    [Fact]
    public void DeleteGroup_Default_IsRefused()
    {
        var vm = CreateSelecting("Critical");

        vm.DeleteGroupCommand.Execute(null);

        Assert.Equal("Cannot delete default group: Critical", vm.StatusMessage);
        Assert.Equal(2, vm.Groups.Count);
        Assert.False(vm.HasChanges);
    }

    [Fact]
    public void Save_ServiceThrows_ShowsErrorAndKeepsLiveGroups()
    {
        var alerts = new AlertService();
        ServiceLocator.AlertService = alerts;
        var vm = CreateSelecting("Ops");
        vm.ToggleEnabledCommand.Execute(null);
        _service.SaveException = new IOException("disk full");

        vm.SaveCommand.Execute(null);

        Assert.Equal("Save failed: disk full", vm.StatusMessage);
        Assert.True(vm.HasChanges);
        Assert.Equal(0, alerts.GroupCount);
    }

    [Fact]
    public void ToggleEnabled_ThenReload_DiscardsUnsavedChange()
    {
        var vm = CreateSelecting("Ops");

        vm.ToggleEnabledCommand.Execute(null);
        Assert.False(vm.SelectedGroup!.IsEnabled);
        Assert.Equal("Ops: Disabled", vm.StatusMessage);
        vm.ReloadCommand.Execute(null);

        Assert.True(vm.Groups.Single(g => g.Name == "Ops").IsEnabled);
        Assert.False(vm.HasChanges);
    }

    [Fact]
    public async Task TestGroup_WithoutAlertService_ShowsMessage()
    {
        var vm = CreateSelecting("Ops");

        await vm.TestGroupCommand.ExecuteAsync(null);

        Assert.Equal("AlertService not initialized", vm.StatusMessage);
        Assert.False(vm.IsTesting);
    }

    [Fact]
    public async Task TestGroup_SelectionClearedWhileRunning_ReportsEveryAction()
    {
        var pending = new TaskCompletionSource<AlertActionExecuteResult>();
        var alerts = new AlertService();
        alerts.RegisterAction(new StubAction("sent", pending.Task));
        alerts.RegisterAction(new StubAction("cooling", Task.FromResult(AlertActionExecuteResult.Skipped("cooldown"))));
        alerts.RegisterAction(new StubAction("broken", Task.FromResult(AlertActionExecuteResult.Fail("HTTP 500"))));
        alerts.RegisterGroup(AlertGroup.Create("Ops", "{message}", "sent", "cooling", "broken", "gone"));
        ServiceLocator.AlertService = alerts;
        var vm = CreateSelecting("Ops");

        var test = vm.TestGroupCommand.ExecuteAsync(null);
        Assert.True(vm.IsTesting);
        vm.SelectedGroup = null;
        pending.SetResult(AlertActionExecuteResult.Ok("done"));
        await test;

        Assert.False(vm.IsTesting);
        Assert.StartsWith("Partial failure: Ops (1/4)", vm.StatusMessage);
        Assert.Contains("[OK] sent: done", vm.StatusMessage);
        Assert.Contains("[SKIP] cooling: cooldown", vm.StatusMessage);
        Assert.Contains("[FAIL] broken: HTTP 500", vm.StatusMessage);
        Assert.Contains("[MISS] gone", vm.StatusMessage);
    }

    [Fact]
    public async Task TestGroup_AllActionsSucceed_ReportsSent()
    {
        var alerts = new AlertService();
        alerts.RegisterAction(new StubAction("a", Task.FromResult(AlertActionExecuteResult.Ok("done"))));
        alerts.RegisterGroup(AlertGroup.Create("Ops", "{message}", "a"));
        ServiceLocator.AlertService = alerts;
        var vm = CreateSelecting("Ops");

        await vm.TestGroupCommand.ExecuteAsync(null);

        Assert.StartsWith("Sent: Ops (1/1)", vm.StatusMessage);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ShowCliCommand_IncludesHttpExampleOnlyWhenApiEnabled(bool httpEnabled)
    {
        var settings = _service.Load();
        settings.HttpApiEnabled = httpEnabled;
        settings.HttpApiPort = 23456;
        _service.Save(settings);
        var vm = CreateSelecting("Ops");
        string? title = null, content = null;
        vm.ShowCliCommandRequested += (t, c) => (title, content) = (t, c);

        vm.ShowCliCommandCommand.Execute(null);

        Assert.Equal("CLI Commands for \"Ops\"", title);
        Assert.NotNull(content);
        Assert.Contains(vm.SelectedGroup!.GetCliCommand(), content);
        Assert.Contains(vm.SelectedGroup.GetCliSilentCommand(), content);
        Assert.Contains(vm.SelectedGroup.GetPowerShellCommand(), content);
        Assert.Contains(vm.SelectedGroup.GetPythonCommand(), content);
        Assert.Equal(httpEnabled, content.Contains("http://<HOST>:23456/api/send", StringComparison.Ordinal));
    }

    [Fact]
    public void GetCliCommands_QuoteTheProgramPath()
    {
        var item = Item("Ops");

        Assert.Matches("^\"[^\"]*SendAlerts-cli\\.exe\" send -g \"Ops\" -m \"Your message here\"$", item.GetCliCommand());
        Assert.Matches("^wscript\\.exe \"[^\"]*SendAlerts-cli-silent\\.vbs\" send -g \"Ops\" -m \"Your message here\"$", item.GetCliSilentCommand());
    }

    [Theory]
    [InlineData("Ops")]
    [InlineData("O'Brien \"x\" \\ 警報")]
    public void GetPowerShellCommand_JsonSurvivesSingleQuotedString(string name)
    {
        var command = Item(name).GetPowerShellCommand();

        var json = Between(command, "$writer.Write('", "'); $writer.Dispose()");
        // A single quote would end the PowerShell string
        Assert.DoesNotContain("'", json);
        var parsed = PipeMessageParser.Parse(json);
        Assert.True(parsed.Success, parsed.ErrorMessage);
        Assert.Equal(name, parsed.Message!.GroupName);
        Assert.Equal("Your message here", parsed.Message.CustomMessage);
        Assert.Contains($"NamedPipeClientStream('.', '{AppConstants.PipeName}', 'Out')", command);
    }

    [Theory]
    [InlineData("Ops")]
    [InlineData("O'Brien \"x\" \\ 警報")]
    public void GetHttpApiPowerShellCommand_JsonSurvivesSingleQuotedString(string name)
    {
        var command = Item(name).GetHttpApiPowerShellCommand(23456);

        Assert.Contains("-Uri \"http://<HOST>:23456/api/send\" -Method POST", command);
        Assert.Contains("-Headers @{ \"X-API-Key\" = \"<YOUR_API_KEY>\" }", command);
        Assert.EndsWith("'", command);
        var json = Between(command + "\n", "-Body '", "'\n");
        Assert.DoesNotContain("'", json);
        using var document = JsonDocument.Parse(json);
        Assert.Equal(name, document.RootElement.GetProperty("groupName").GetString());
        Assert.Equal("Your message here", document.RootElement.GetProperty("message").GetString());
    }

    [Fact]
    public void GetPythonCommand_OpensPipeAndWritesPipeMessage()
    {
        var command = Item("Ops").GetPythonCommand();

        Assert.Contains($@"open(r'\\.\pipe\{AppConstants.PipeName}', 'w')", command);
        var parsed = PipeMessageParser.Parse(Between(command, "json.dump(", ", f)"));
        Assert.True(parsed.Success, parsed.ErrorMessage);
        Assert.Equal("Ops", parsed.Message!.GroupName);
    }

    private static string Between(string text, string start, string end)
    {
        var from = text.IndexOf(start, StringComparison.Ordinal);
        Assert.True(from >= 0, $"'{start}' not found in: {text}");
        from += start.Length;
        var to = text.IndexOf(end, from, StringComparison.Ordinal);
        Assert.True(to >= 0, $"'{end}' not found in: {text}");
        return text[from..to];
    }

    private sealed class StubAction(string id, Task<AlertActionExecuteResult> result) : IAlertAction
    {
        public string InstanceId => id;
        public AlertActionType ActionType => AlertActionType.CommandLine;
        public string DisplayName => id;
        public bool IsEnabled { get; set; } = true;
        public Task<AlertActionExecuteResult> ExecuteAsync(string message) => result;
        public AlertActionValidationResult Validate() => AlertActionValidationResult.Valid();
    }
}
