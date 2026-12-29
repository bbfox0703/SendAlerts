using System.Text.Json;
using SendAlerts.Models;

namespace SendAlerts.Tests;

public class AlertGroupCloneTests
{
    private static AlertGroup CreateGroup() => new()
    {
        Name = "Critical",
        Description = "Description",
        IsEnabled = false,
        MessageTemplate = "[{group_name}] {message}",
        ActionInstanceIds = ["Telegram_1", "Discord_1"]
    };

    [Fact]
    public void Clone_CopiesEveryProperty()
    {
        var group = CreateGroup();

        // Comparing the JSON also covers properties that are added later
        Assert.Equal(JsonSerializer.Serialize(group), JsonSerializer.Serialize(group.Clone()));
    }

    [Fact]
    public void Clone_ChangingClone_LeavesOriginalUnchanged()
    {
        var group = CreateGroup();
        var clone = group.Clone();

        clone.Name = "Other";
        clone.IsEnabled = true;
        clone.AddAction("Email_1");
        clone.RemoveAction("Telegram_1");

        Assert.Equal("Critical", group.Name);
        Assert.False(group.IsEnabled);
        Assert.Equal(["Telegram_1", "Discord_1"], group.ActionInstanceIds);
        Assert.Equal(["Discord_1", "Email_1"], clone.ActionInstanceIds);
    }

    [Fact]
    public void Clone_ChangingOriginal_LeavesCloneUnchanged()
    {
        var group = CreateGroup();
        var clone = group.Clone();

        group.ActionInstanceIds.Clear();

        Assert.Equal(["Telegram_1", "Discord_1"], clone.ActionInstanceIds);
    }

    [Theory]
    [InlineData("Telegram_1", true)]
    [InlineData("telegram_1", true)]
    [InlineData("TELEGRAM_1", true)]
    [InlineData("Telegram", false)]
    [InlineData("Telegram_10", false)]
    [InlineData("", false)]
    public void ContainsAction_IgnoresCaseButNeedsWholeId(string id, bool expected)
    {
        Assert.Equal(expected, CreateGroup().ContainsAction(id));
    }

    [Fact]
    public void RemoveAction_DifferentCase_RemovesAction()
    {
        var group = CreateGroup();

        Assert.True(group.RemoveAction("TELEGRAM_1"));
        Assert.Equal(["Discord_1"], group.ActionInstanceIds);
    }

    [Fact]
    public void FormatMessage_PlaceholdersInExternalText_AreNotReplaced()
    {
        var group = CreateGroup();

        Assert.Equal("[Critical] {group_name} {time} {date} {timestamp}",
            group.FormatMessage("{group_name} {time} {date} {timestamp}"));
    }
}
