using SendAlerts.Services;

namespace SendAlerts.Tests;

/// <summary>
/// The alert history cannot be cleared, so these tests only look at entries they added themselves
/// </summary>
[Collection(GlobalStateCollection.Name)]
public sealed class ServiceLocatorTests : IDisposable
{
    private const int HistoryCapacity = 10;

    private readonly bool _isPipeServerRunning = ServiceLocator.IsPipeServerRunning;

    public void Dispose() => ServiceLocator.IsPipeServerRunning = _isPipeServerRunning;

    [Fact]
    public void AddAlertHistory_MoreThanCapacity_KeepsLatestNewestFirst()
    {
        for (var i = 1; i <= HistoryCapacity + 3; i++)
            ServiceLocator.AddAlertHistory("Group", $"message {i}", success: true);

        Assert.Equal(
            Enumerable.Range(4, HistoryCapacity).Reverse().Select(i => $"message {i}"),
            ServiceLocator.AlertHistory.Select(h => h.Message));
    }

    [Fact]
    public void AddAlertHistory_RaisesEventAfterItemIsVisible()
    {
        AlertHistoryItem? newestWhenRaised = null;
        void Handler(object? sender, EventArgs e) => newestWhenRaised = ServiceLocator.AlertHistory[0];

        ServiceLocator.AlertHistoryChanged += Handler;
        try
        {
            ServiceLocator.AddAlertHistory("Critical", "GPU hot", success: false);
        }
        finally
        {
            ServiceLocator.AlertHistoryChanged -= Handler;
        }

        Assert.NotNull(newestWhenRaised);
        Assert.Equal("Critical", newestWhenRaised.GroupName);
        Assert.Equal("GPU hot", newestWhenRaised.Message);
        Assert.False(newestWhenRaised.Success);
    }

    [Fact]
    public void AlertHistory_IsSnapshot_NotChangedByLaterAlerts()
    {
        ServiceLocator.AddAlertHistory("Group", "before", success: true);
        var snapshot = ServiceLocator.AlertHistory;

        ServiceLocator.AddAlertHistory("Group", "after", success: true);

        Assert.Equal("before", snapshot[0].Message);
        Assert.Equal("after", ServiceLocator.AlertHistory[0].Message);
    }

    [Theory]
    [InlineData(30, false)]
    [InlineData(31, true)]
    public void DisplayText_LongMessage_IsShortened(int length, bool shortened)
    {
        var item = new AlertHistoryItem("Group", new string('x', length), success: true);

        var expected = new string('x', 30) + (shortened ? "..." : "");
        Assert.Equal($"[{item.TimeString}] Group: {expected}", item.DisplayText);
    }

    [Fact]
    public void DisplayText_EmojiAtCutPosition_IsNotSplit()
    {
        var item = new AlertHistoryItem("Group", new string('x', 29) + "\U0001F525 tail", success: true);

        Assert.Equal($"[{item.TimeString}] Group: {new string('x', 29)}...", item.DisplayText);
    }

    [Fact]
    public void IsPipeServerRunning_RaisesEventOnlyOnChange()
    {
        ServiceLocator.IsPipeServerRunning = false;
        var seen = new List<bool>();
        void Handler(object? sender, EventArgs e) => seen.Add(ServiceLocator.IsPipeServerRunning);

        ServiceLocator.PipeStatusChanged += Handler;
        try
        {
            ServiceLocator.IsPipeServerRunning = true;
            ServiceLocator.IsPipeServerRunning = true;
            ServiceLocator.IsPipeServerRunning = false;
            ServiceLocator.IsPipeServerRunning = false;
        }
        finally
        {
            ServiceLocator.PipeStatusChanged -= Handler;
        }

        Assert.Equal([true, false], seen);
    }
}
