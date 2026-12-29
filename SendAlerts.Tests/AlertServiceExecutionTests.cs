using SendAlerts.Core.Interfaces;
using SendAlerts.Models;
using SendAlerts.Services;

namespace SendAlerts.Tests;

// ExecuteGroupAsync writes to ServiceLocator.AlertHistory
[Collection(GlobalStateCollection.Name)]
public class AlertServiceExecutionTests
{
    private sealed class FakeAction(string instanceId, Func<string, Task<AlertActionExecuteResult>>? execute = null) : IAlertAction
    {
        public List<string> Messages { get; } = [];
        public string InstanceId => instanceId;
        public AlertActionType ActionType => AlertActionType.CommandLine;
        public string DisplayName => instanceId;
        public bool IsEnabled { get; set; } = true;
        public AlertActionValidationResult Validate() => AlertActionValidationResult.Valid();

        public Task<AlertActionExecuteResult> ExecuteAsync(string message)
        {
            lock (Messages) Messages.Add(message);
            return execute?.Invoke(message) ?? Task.FromResult(AlertActionExecuteResult.Ok());
        }
    }

    private static AlertService CreateService(string template, params IAlertAction[] actions)
    {
        var svc = new AlertService();
        foreach (var action in actions) svc.RegisterAction(action);
        svc.RegisterGroup(AlertGroup.Create("Test", template, [.. actions.Select(a => a.InstanceId)]));
        return svc;
    }

    #region Results

    [Fact]
    public async Task ExecuteGroupAsync_MixedOutcomes_AreReportedSeparately()
    {
        var disabled = new FakeAction("disabled") { IsEnabled = false };
        var ok = new FakeAction("ok");
        var svc = CreateService("{message}",
            new FakeAction("throws", _ => throw new InvalidOperationException("sync")),
            new FakeAction("faults", _ => Task.FromException<AlertActionExecuteResult>(new InvalidOperationException("async"))),
            new FakeAction("fails", _ => Task.FromResult(AlertActionExecuteResult.Fail("HTTP 500", 500))),
            new FakeAction("skipped", _ => Task.FromResult(AlertActionExecuteResult.Skipped("cooldown"))),
            disabled,
            ok);

        var result = await svc.ExecuteGroupAsync("Test", "hot");

        Assert.False(result.Success);
        Assert.Equal(6, result.TotalActions);
        Assert.Equal(["ok"], result.ExecutedActions);
        Assert.Equal(["skipped"], result.SkippedActions);
        Assert.Equal(["throws", "faults", "fails"], result.FailedActions);
        Assert.Empty(result.MissingActions);
        Assert.Equal("例外: sync", result.ActionResults["throws"].Message);
        Assert.Equal("例外: async", result.ActionResults["faults"].Message);
        Assert.Equal(500, result.ActionResults["fails"].StatusCode);
        Assert.False(result.ActionResults.ContainsKey("disabled"));
        Assert.Empty(disabled.Messages);
        Assert.Equal(["hot"], ok.Messages);
    }

    [Fact]
    public async Task ExecuteGroupAsync_SkippedAndDisabledActions_AreNotFailures()
    {
        var svc = CreateService("{message}",
            new FakeAction("skipped", _ => Task.FromResult(AlertActionExecuteResult.Skipped("cooldown"))),
            new FakeAction("disabled") { IsEnabled = false });

        var result = await svc.ExecuteGroupAsync("Test", "hot");

        Assert.True(result.Success);
        Assert.Empty(result.ExecutedActions);
    }

    [Fact]
    public async Task ExecuteGroupAsync_MissingAction_StillRunsTheOthers()
    {
        var ok = new FakeAction("ok");
        var svc = CreateService("{message}", new FakeAction("gone"), ok);
        svc.UnregisterAction("gone");

        var result = await svc.ExecuteGroupAsync("Test", "hot");

        Assert.False(result.Success);
        Assert.Equal(["gone"], result.MissingActions);
        Assert.Equal(["ok"], result.ExecutedActions);
        Assert.Single(ok.Messages);
    }

    [Fact]
    public async Task ExecuteGroupAsync_DisabledGroup_RunsNothing()
    {
        var action = new FakeAction("a");
        var svc = new AlertService();
        svc.RegisterAction(action);
        svc.RegisterGroup(new AlertGroup { Name = "Test", IsEnabled = false, ActionInstanceIds = ["a", "missing"] });
        var executed = false;
        svc.AlertExecuted += (_, _) => executed = true;

        var result = await svc.ExecuteGroupAsync("Test", "hot");

        Assert.False(result.Success);
        Assert.Empty(action.Messages);
        Assert.False(executed);
    }

    [Fact]
    public async Task ExecuteGroupAsync_Failure_IsRecordedInHistory()
    {
        var svc = CreateService("[T] {message}", new FakeAction("fails", _ => Task.FromResult(AlertActionExecuteResult.Fail("x"))));

        await svc.ExecuteGroupAsync("Test", "hot");

        var item = ServiceLocator.AlertHistory[0];
        Assert.Equal(("Test", "[T] hot", false), (item.GroupName, item.Message, item.Success));
    }

    #endregion

    #region Concurrency

    [Fact]
    public async Task ExecuteGroupAsync_Actions_RunConcurrently()
    {
        // The first action can only finish once the second has started
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var svc = CreateService("{message}",
            new FakeAction("first", async _ =>
            {
                await secondStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
                return AlertActionExecuteResult.Ok();
            }),
            new FakeAction("second", _ =>
            {
                secondStarted.SetResult();
                return Task.FromResult(AlertActionExecuteResult.Ok());
            }));

        var result = await svc.ExecuteGroupAsync("Test", "hot");

        Assert.True(result.Success);
        Assert.Equal(["first", "second"], result.ExecutedActions);
    }

    [Fact]
    public async Task ExecuteGroupAsync_ManyActionsFinishingTogether_LosesNoResult()
    {
        const int count = 100;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var actions = Enumerable.Range(0, count).Select(i => (IAlertAction)new FakeAction($"a{i}", async _ =>
        {
            await release.Task;
            await Task.Yield();
            return i % 2 == 0 ? AlertActionExecuteResult.Ok($"{i}") : AlertActionExecuteResult.Fail($"{i}");
        })).ToArray();
        var svc = CreateService("{message}", actions);

        var execution = svc.ExecuteGroupAsync("Test", "hot");
        release.SetResult();
        var result = await execution;

        Assert.Equal(Enumerable.Range(0, count).Where(i => i % 2 == 0).Select(i => $"a{i}"), result.ExecutedActions);
        Assert.Equal(Enumerable.Range(0, count).Where(i => i % 2 == 1).Select(i => $"a{i}"), result.FailedActions);
        Assert.All(Enumerable.Range(0, count), i => Assert.Equal($"{i}", result.ActionResults[$"a{i}"].Message));
    }

    #endregion

    #region Message template

    [Theory]
    [InlineData("{message}", "hot", "hot")]
    [InlineData("[{group_name}] {message}!", "hot", "[Test] hot!")]
    [InlineData("Fixed text", "hot", "Fixed text")]
    [InlineData("Fixed text", null, "Fixed text")]
    [InlineData("Alert: {message}", null, "Alert:")]
    [InlineData("Alert: {message}", "{group_name} {timestamp} {message}", "Alert: {group_name} {timestamp} {message}")]
    public async Task ExecuteAsync_Template_FormatsMessageForActions(string template, string? message, string expected)
    {
        var action = new FakeAction("a");
        var svc = CreateService(template, action);

        var result = await svc.ExecuteAsync(new PipeMessage { GroupName = "test", CustomMessage = message });

        Assert.True(result.Success);
        Assert.Equal(expected, result.FormattedMessage);
        Assert.Equal([expected], action.Messages);
    }

    #endregion

    #region Registration and reload

    [Fact]
    public async Task RegisterGroup_LaterEditsToOriginal_DoNotChangeLiveGroup()
    {
        var action = new FakeAction("a");
        var svc = new AlertService();
        svc.RegisterAction(action);
        var group = AlertGroup.Create("Test", "old {message}", "a");
        svc.RegisterGroup(group);

        group.MessageTemplate = "new {message}";
        group.IsEnabled = false;
        group.ActionInstanceIds.Clear();
        var result = await svc.ExecuteGroupAsync("Test", "hot");

        Assert.True(result.Success);
        Assert.Equal(["old hot"], action.Messages);
    }

    [Fact]
    public void LoadFromSettings_Reload_ReplacesPreviousSetup()
    {
        var svc = new AlertService();
        svc.LoadFromSettings(
            [AlertActionConfig.CreateCommandLine("old", "echo"), AlertActionConfig.CreateCommandLine("kept", "echo 1")],
            [AlertGroup.Create("OldGroup", "{message}", "old"), AlertGroup.Create("Kept", "{message}", "old")]);

        svc.LoadFromSettings(
            [AlertActionConfig.CreateCommandLine("kept", "echo 2"), AlertActionConfig.CreateCommandLine("invalid", "")],
            [AlertGroup.Create("Kept", "{message}", "kept")]);

        var action = Assert.IsType<CommandLineAlertAction>(Assert.Single(svc.GetAllActions()));
        Assert.Equal("echo 2", action.Command);
        var group = Assert.Single(svc.GetAllGroups());
        Assert.Equal("Kept", group.Name);
        Assert.Equal(["kept"], group.ActionInstanceIds);
    }

    [Fact]
    public async Task LoadFromSettings_AlertDuringReload_NeverSeesPartialSetup()
    {
        var config = AlertActionConfig.CreateCommandLine("cmd", "echo", 0);
        config.DebugMode = true;
        var group = AlertGroup.Create("Test", "{message}", "cmd");
        var svc = new AlertService();
        svc.LoadFromSettings([config], [group]);
        Task<AlertExecutionResult>? execution = null;

        // The old setup is gone and the group is not registered yet when the group list is read
        IEnumerable<AlertGroup> GroupsWithAlertInBetween()
        {
            using var started = new ManualResetEventSlim();
            execution = Task.Run(() =>
            {
                started.Set();
                return svc.ExecuteGroupAsync("Test", "hot");
            });
            started.Wait();
            Thread.Sleep(100); // long enough for an unprotected execution to finish
            yield return group;
        }

        svc.LoadFromSettings([config], GroupsWithAlertInBetween());
        var result = await execution!;

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(["cmd"], result.ExecutedActions);
    }

    #endregion

    #region Test execution

    [Fact]
    public async Task TestActionAsync_MarksMessageAndReturnsActionResult()
    {
        var action = new FakeAction("a", _ => Task.FromResult(AlertActionExecuteResult.Fail("HTTP 401", 401)));
        var svc = CreateService("{message}", action);

        var result = await svc.TestActionAsync("a", "hello");

        Assert.Equal(["[TEST] hello"], action.Messages);
        Assert.Equal(401, result.StatusCode);
    }

    [Theory]
    [InlineData("throws", "例外: boom")]
    [InlineData("unknown", "找不到 Action: unknown")]
    public async Task TestActionAsync_ThrowingOrUnknownAction_ReturnsFailure(string instanceId, string expected)
    {
        var svc = CreateService("{message}", new FakeAction("throws", _ => throw new InvalidOperationException("boom")));

        var result = await svc.TestActionAsync(instanceId);

        Assert.False(result.Success);
        Assert.Equal(expected, result.Message);
    }

    #endregion
}
