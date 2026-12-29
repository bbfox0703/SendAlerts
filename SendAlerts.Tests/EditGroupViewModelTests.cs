using SendAlerts.Models;
using SendAlerts.Services;
using SendAlerts.ViewModels;

namespace SendAlerts.Tests;

[Collection(GlobalStateCollection.Name)]
public sealed class EditGroupViewModelTests : IDisposable
{
    private readonly ViewModelTestScope _scope = new(new FakeSettingsService(new AppSettings
    {
        AlertActions =
        [
            AlertActionConfig.CreateCommandLine("Log", "echo 1"),
            AlertActionConfig.CreateTelegram("Chat", "123:abc", "42"),
            AlertActionConfig.CreateCommandLine("Beep", "echo 2")
        ]
    }));

    public void Dispose() => _scope.Dispose();

    [Fact]
    public void Constructor_ExistingGroup_PreselectsActionsIgnoringCase()
    {
        var vm = new EditGroupViewModel(AlertGroup.Create("Ops", "{message}", "LOG", "chat"));

        Assert.Equal(["Log", "Chat"], vm.AvailableActions.Where(a => a.IsSelected).Select(a => a.InstanceId));
        Assert.Equal("Chat (Telegram)", vm.AvailableActions[1].DisplayText);
    }

    [Fact]
    public void CreateGroup_EditedWithoutChanges_KeepsValuesAndNormalizesIds()
    {
        var original = AlertGroup.Create("Ops", "T {message}", "LOG", "chat");
        original.Description = "Night shift";
        original.IsEnabled = false;

        var result = new EditGroupViewModel(original).CreateGroup();

        Assert.NotNull(result);
        Assert.Equal("Ops", result.Name);
        Assert.Equal("Night shift", result.Description);
        Assert.False(result.IsEnabled);
        Assert.Equal("T {message}", result.MessageTemplate);
        Assert.Equal(["Log", "Chat"], result.ActionInstanceIds);
        // The edited copy must not touch the original until it is accepted
        Assert.Equal(["LOG", "chat"], original.ActionInstanceIds);
    }

    [Fact]
    public void CreateGroup_NewGroup_UsesSelectionAndDefaults()
    {
        var vm = new EditGroupViewModel { Name = "Ops", Description = "  " };
        Assert.DoesNotContain(vm.AvailableActions, a => a.IsSelected);
        vm.AvailableActions[2].IsSelected = true;

        var result = vm.CreateGroup();

        Assert.NotNull(result);
        Assert.Null(result.Description);
        Assert.True(result.IsEnabled);
        Assert.Contains("{message}", result.MessageTemplate);
        Assert.Equal(["Beep"], result.ActionInstanceIds);
    }

    [Fact]
    public void SelectAllAndNone_ChangeCreatedGroup()
    {
        var vm = new EditGroupViewModel { Name = "Ops" };

        vm.SelectAllCommand.Execute(null);
        Assert.Equal(["Log", "Chat", "Beep"], vm.CreateGroup()!.ActionInstanceIds);
        vm.SelectNoneCommand.Execute(null);

        Assert.Empty(vm.CreateGroup()!.ActionInstanceIds);
    }

    [Theory]
    [InlineData("", "{message}")]
    [InlineData("  ", "{message}")]
    [InlineData("1st", "{message}")]
    [InlineData("two words", "{message}")]
    [InlineData("O\"ps", "{message}")]
    [InlineData("警報", "{message}")]
    [InlineData("Ops", " ")]
    public void Confirm_InvalidInput_ShowsErrorAndStaysOpen(string name, string template)
    {
        var vm = new EditGroupViewModel { Name = name, MessageTemplate = template };
        var closed = false;
        vm.CloseRequested += () => closed = true;

        vm.ConfirmCommand.Execute(null);

        Assert.True(vm.HasError);
        Assert.NotEmpty(vm.ErrorMessage);
        Assert.False(vm.DialogResult);
        Assert.False(closed);
        Assert.Null(vm.CreateGroup());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Confirm_NameOfOtherGroup_IsRejectedIgnoringCase(bool editing)
    {
        var existing = editing ? AlertGroup.Create("Ops", "{message}") : null;
        var vm = new EditGroupViewModel(existing, ["Dev", "Night"]) { Name = "DEV" };

        vm.ConfirmCommand.Execute(null);
        Assert.True(vm.HasError);
        Assert.False(vm.DialogResult);

        vm.Name = "Ops";
        vm.ConfirmCommand.Execute(null);
        Assert.False(vm.HasError);
        Assert.Empty(vm.ErrorMessage);
        Assert.True(vm.DialogResult);
    }

    [Theory]
    [InlineData("Critical", false)]
    [InlineData("Default", false)]
    [InlineData("Ops", true)]
    public void CanChangeName_IsFalseOnlyForDefaultGroups(string name, bool expected)
        => Assert.Equal(expected, new EditGroupViewModel(AlertGroup.Create(name, "{message}")).CanChangeName);

    [Fact]
    public void Cancel_ClosesWithoutResult()
    {
        var vm = new EditGroupViewModel { Name = "Ops" };
        var closed = false;
        vm.CloseRequested += () => closed = true;

        vm.CancelCommand.Execute(null);

        Assert.True(closed);
        Assert.False(vm.DialogResult);
    }
}
