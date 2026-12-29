using System.Diagnostics;
using System.Runtime.InteropServices;
using SendAlerts.Interfaces;
using SendAlerts.Services;

namespace SendAlerts.Tests;

[Collection(GlobalStateCollection.Name)]
public sealed class CommandLineAlertActionTests : IDisposable
{
    private readonly IShellCommandProvider? _originalProvider = ServiceLocator.ShellCommandProvider;

    public CommandLineAlertActionTests() => ServiceLocator.ShellCommandProvider = null;

    public void Dispose() => ServiceLocator.ShellCommandProvider = _originalProvider;

    /// <summary>
    /// Records the final command. By default nothing is started: the executable does not exist.
    /// </summary>
    private sealed class FakeShell(Func<ProcessStartInfo>? create = null) : IShellCommandProvider
    {
        public List<string> Commands { get; } = [];
        public ProcessStartInfo? LastStartInfo { get; private set; }

        public ProcessStartInfo CreateStartInfo(string command)
        {
            Commands.Add(command);
            return LastStartInfo = create?.Invoke()
                ?? new ProcessStartInfo(Path.Combine(Path.GetTempPath(), "SendAlertsTests-no-such-program")) { UseShellExecute = true };
        }
    }

    /// <summary>
    /// The dotnet host that runs these tests. Environment.ProcessPath may be the test program itself.
    /// </summary>
    private static ProcessStartInfo DotnetHost(params string[] arguments)
    {
        var root = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", ".."));
        return new ProcessStartInfo(Path.Combine(root, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"), arguments);
    }

    private static async Task<string> GetFinalCommandAsync(string template, string message)
    {
        var shell = new FakeShell();
        await new CommandLineAlertAction("cmd1", template, 0, shellCommandProvider: shell).ExecuteAsync(message);
        return Assert.Single(shell.Commands);
    }

    #region Sanitizing

    [Theory]
    // Ordinary text stays readable
    [InlineData("", "")]
    [InlineData("GPU 溫度 85.5°C, fan=100 [max]!", "GPU 溫度 85.5°C, fan=100 [max]!")]
    [InlineData("C:\\logs\\gpu.txt", "C:\\logs\\gpu.txt")]
    [InlineData("load 95%", "load 95\uFF05")]
    // Command separators, redirection and substitution
    [InlineData("x & del *.*", "x  del *.*")]
    [InlineData("x && calc || calc; calc", "x  calc  calc calc")]
    [InlineData("a | b > c < d", "a  b  c  d")]
    [InlineData("$(id) `id` ${HOME}", "id id HOME")]
    [InlineData("(x) ^& {y}", "x  y")]
    // Environment variables expand even inside quotes
    [InlineData("%PATH%", "\uFF05PATH\uFF05")]
    // Leaving the quoted argument
    [InlineData("\" & calc & \"", "  calc  ")]
    [InlineData("it's '; calc", "its  calc")]
    [InlineData("\u2018a\u2019\u201Ab\u201Bc", "abc")]
    [InlineData("\u201Ca\u201D\u201Eb\u201Fc", "abc")]
    [InlineData("\uFF02a\uFF07", "a")]
    // Line breaks and other control characters end a command
    [InlineData("a\r\ncalc", "a  calc")]
    [InlineData("a\0b\tc\u001Bd\u0085e", "a b c d e")]
    // A trailing backslash would escape the closing quote
    [InlineData("C:\\temp\\", "C:\\temp")]
    [InlineData("x\\\\\\", "x")]
    [InlineData("x\\\"", "x")]
    [InlineData("x\\&\\|", "x")]
    public void SanitizeShellInput_VariousInputs_NeutralizesMetacharacters(string input, string expected)
    {
        Assert.Equal(expected, CommandLineAlertAction.SanitizeShellInput(input));
    }

    #endregion

    #region Substitution

    [Fact]
    public async Task ExecuteAsync_Template_ReplacesMessageAndTimestampOnly()
    {
        var command = await GetFinalCommandAsync("notify \"{message}\" {group_name} {date} \"{timestamp}\" {message}", "hot");

        Assert.Matches("^notify \"hot\" \\{group_name\\} \\{date\\} \"\\d{4}-\\d{2}-\\d{2} \\d{2}\\D\\d{2}\\D\\d{2}\" hot$", command);
    }

    [Fact]
    public async Task ExecuteAsync_InjectionInMessage_StaysInsideQuotedArgument()
    {
        var command = await GetFinalCommandAsync("notify \"{message}\" & echo %OS%", "x\" & calc & \"%PATH%\r\n\\");

        // The template itself is trusted and keeps its metacharacters
        Assert.Equal("notify \"x  calc  \uFF05PATH\uFF05  \" & echo %OS%", command);
    }

    [Fact]
    public async Task ExecuteAsync_PlaceholderInMessage_IsNotExpanded()
    {
        Assert.Equal("notify timestamp message", await GetFinalCommandAsync("notify {message}", "{timestamp} {message}"));
    }

    #endregion

    #region Execution

    [Fact]
    public async Task ExecuteAsync_ExitCodeZero_SucceedsThenHonoursCooldown()
    {
        var shell = new FakeShell(() => DotnetHost("--list-runtimes"));
        var action = new CommandLineAlertAction("cmd1", "run", 600, shellCommandProvider: shell);

        var first = await action.ExecuteAsync("test");
        var second = await action.ExecuteAsync("test");

        Assert.True(first.Success, first.Message);
        Assert.False(first.WasSkipped);
        Assert.True(second.Success);
        Assert.True(second.WasSkipped);
        Assert.Single(shell.Commands);
    }

    [Fact]
    public async Task ExecuteAsync_NonZeroExitCode_ReportsErrorOutputAndKeepsCooldown()
    {
        var shell = new FakeShell(() => DotnetHost("exec", "sendalerts-missing.dll"));
        var action = new CommandLineAlertAction("cmd1", "run", 600, shellCommandProvider: shell);

        var failed = await action.ExecuteAsync("test");
        var second = await action.ExecuteAsync("test");

        Assert.False(failed.Success);
        Assert.StartsWith("ExitCode: ", failed.Message);
        Assert.Contains("sendalerts-missing.dll", failed.Message);
        // The command did run, so it must not run again during the cooldown
        Assert.True(second.WasSkipped);
        Assert.Single(shell.Commands);
    }

    [Fact]
    public async Task ExecuteAsync_ProcessCannotStart_FailsAndGivesCooldownBack()
    {
        var shell = new FakeShell();
        var action = new CommandLineAlertAction("cmd1", "run", 600, shellCommandProvider: shell);

        var first = await action.ExecuteAsync("test");
        var second = await action.ExecuteAsync("test");

        Assert.False(first.Success);
        Assert.StartsWith("例外: ", first.Message);
        Assert.False(second.Success);
        Assert.Equal(2, shell.Commands.Count);
    }

    [Fact]
    public async Task ExecuteAsync_StartInfo_RunsHiddenWithRedirectedOutput()
    {
        var shell = new FakeShell();
        await new CommandLineAlertAction("cmd1", "run", 0, shellCommandProvider: shell).ExecuteAsync("test");

        var info = shell.LastStartInfo!;
        Assert.False(info.UseShellExecute);
        Assert.True(info.CreateNoWindow);
        Assert.True(info.RedirectStandardOutput);
        Assert.True(info.RedirectStandardError);
    }

    [Fact]
    public async Task ExecuteAsync_NoProvider_FailsUntilOneIsRegistered()
    {
        var action = new CommandLineAlertAction("cmd1", "run {message}", 600);

        Assert.False((await action.ExecuteAsync("1")).Success);

        // The failure gave the cooldown back, and the provider is looked up on every run
        var shell = new FakeShell();
        ServiceLocator.ShellCommandProvider = shell;
        await action.ExecuteAsync("2");

        Assert.Equal(["run 2"], shell.Commands);
    }

    [Theory]
    [InlineData(false, "run")]
    [InlineData(true, "  ")]
    public async Task ExecuteAsync_DisabledOrEmptyCommand_IsSkipped(bool enabled, string command)
    {
        var shell = new FakeShell();
        var action = new CommandLineAlertAction("cmd1", command, 0, shellCommandProvider: shell) { IsEnabled = enabled };

        Assert.True((await action.ExecuteAsync("test")).WasSkipped);
        Assert.Empty(shell.Commands);
    }

    [Fact]
    public async Task ExecuteAsync_DebugMode_SucceedsWithoutRunning()
    {
        var shell = new FakeShell();
        var action = new CommandLineAlertAction("cmd1", "run", 0, debugMode: true, shellCommandProvider: shell);

        var result = await action.ExecuteAsync("test");

        Assert.True(result.Success);
        Assert.False(result.WasSkipped);
        Assert.Empty(shell.Commands);
    }

    #endregion
}
