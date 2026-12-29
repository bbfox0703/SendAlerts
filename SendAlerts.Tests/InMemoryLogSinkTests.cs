using System.Collections.Specialized;
using System.Reflection;
using Avalonia.Threading;
using SendAlerts.Services;
using Serilog.Events;
using Serilog.Parsing;

namespace SendAlerts.Tests;

[Collection(GlobalStateCollection.Name)]
public class InMemoryLogSinkTests
{
    private const int Capacity = 500;

    private static LogEvent CreateEvent(string message, LogEventLevel level = LogEventLevel.Information, Exception? exception = null)
        => new(new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero), level, exception,
            new MessageTemplateParser().Parse(message), []);

    private static string[] MessagesOf(InMemoryLogSink sink)
        => sink.LogEntries.Select(e => e[(e.IndexOf(']') + 2)..]).ToArray();

    [Fact]
    public void Emit_BeforeDispatcherReady_IsBufferedAndFlushedInOrder()
    {
        using var ui = new UiThreadScope();
        var sink = new InMemoryLogSink();

        sink.Emit(CreateEvent("first"));
        sink.Emit(CreateEvent("second"));
        ui.RunJobs();
        Assert.Empty(sink.LogEntries);

        sink.MarkDispatcherReady();
        sink.Emit(CreateEvent("third"));
        ui.RunJobs();

        Assert.Equal(["first", "second", "third"], MessagesOf(sink));
    }

    [Fact]
    public void Emit_FromOtherThread_ChangesCollectionOnlyOnUiThread()
    {
        using var ui = new UiThreadScope();
        var sink = new InMemoryLogSink();
        sink.MarkDispatcherReady();

        var worker = new Thread(() => sink.Emit(CreateEvent("from worker")));
        worker.Start();
        worker.Join();

        Assert.Empty(sink.LogEntries);
        ui.RunJobs();
        Assert.Equal(["from worker"], MessagesOf(sink));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Emit_MoreThanCapacity_DropsOldestEntries(bool readyFirst)
    {
        using var ui = new UiThreadScope();
        var sink = new InMemoryLogSink();

        if (readyFirst) sink.MarkDispatcherReady();
        for (var i = 0; i < Capacity + 3; i++)
            sink.Emit(CreateEvent($"m{i}"));
        if (!readyFirst) sink.MarkDispatcherReady();
        ui.RunJobs();

        Assert.Equal(Enumerable.Range(3, Capacity).Select(i => $"m{i}"), MessagesOf(sink));
    }

    [Fact]
    public void Emit_RaisesCollectionChangedWithNewEntry()
    {
        using var ui = new UiThreadScope();
        var sink = new InMemoryLogSink();
        sink.MarkDispatcherReady();
        var added = new List<string>();
        sink.LogEntries.CollectionChanged += (_, e) =>
        {
            Assert.Equal(NotifyCollectionChangedAction.Add, e.Action);
            added.AddRange(e.NewItems!.Cast<string>());
        };

        sink.Emit(CreateEvent("hello"));
        ui.RunJobs();

        Assert.EndsWith("hello", Assert.Single(added));
    }

    [Theory]
    [InlineData(LogEventLevel.Verbose, "VRB")]
    [InlineData(LogEventLevel.Debug, "DBG")]
    [InlineData(LogEventLevel.Information, "INF")]
    [InlineData(LogEventLevel.Warning, "WRN")]
    [InlineData(LogEventLevel.Error, "ERR")]
    [InlineData(LogEventLevel.Fatal, "FTL")]
    public void Emit_FormatsTimeAndLevel(LogEventLevel level, string expected)
    {
        using var ui = new UiThreadScope();
        var sink = new InMemoryLogSink();
        sink.MarkDispatcherReady();

        sink.Emit(CreateEvent("text", level));
        ui.RunJobs();

        // The time separator depends on the culture
        Assert.Matches($@"^\[03.04.05 {expected}\] text$", Assert.Single(sink.LogEntries));
    }

    [Fact]
    public void Emit_WithException_AppendsExceptionDetails()
    {
        using var ui = new UiThreadScope();
        var sink = new InMemoryLogSink();
        sink.MarkDispatcherReady();

        sink.Emit(CreateEvent("failed", LogEventLevel.Error, new InvalidOperationException("the cause")));
        ui.RunJobs();

        var lines = Assert.Single(sink.LogEntries).Split(Environment.NewLine);
        Assert.EndsWith("failed", lines[0]);
        Assert.Contains("InvalidOperationException: the cause", lines[1]);
    }

    [Fact]
    public void Clear_RemovesEntriesAndLaterEntriesStillArrive()
    {
        using var ui = new UiThreadScope();
        var sink = new InMemoryLogSink();
        sink.MarkDispatcherReady();
        sink.Emit(CreateEvent("old"));
        ui.RunJobs();

        sink.Clear();
        ui.RunJobs();
        Assert.Empty(sink.LogEntries);

        sink.Emit(CreateEvent("new"));
        ui.RunJobs();
        Assert.Equal(["new"], MessagesOf(sink));
    }
}

/// <summary>
/// Makes the current thread Avalonia's UI thread, so the test can run posted jobs itself.
/// Avalonia binds Dispatcher.UIThread to the first thread that asks for it, which can be
/// any earlier test's thread, and has no public way to change that. Only for classes in GlobalStateCollection.
/// </summary>
internal sealed class UiThreadScope : IDisposable
{
    private static readonly FieldInfo UiThreadField =
        typeof(Dispatcher).GetField("s_uiThread", BindingFlags.Static | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("Avalonia's Dispatcher.s_uiThread field was renamed; adapt this helper");

    private readonly object? _previous = UiThreadField.GetValue(null);

    public UiThreadScope()
    {
        UiThreadField.SetValue(null, Dispatcher.CurrentDispatcher);
        RunJobs();
    }

    public void RunJobs() => Dispatcher.UIThread.RunJobs();

    public void Dispose() => UiThreadField.SetValue(null, _previous);
}
