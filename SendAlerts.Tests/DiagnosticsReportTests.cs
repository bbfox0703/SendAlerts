using System.Globalization;
using SendAlerts.Core.Interfaces;
using SendAlerts.Implementations;
using SendAlerts.Models;
using SendAlerts.Services;

namespace SendAlerts.Tests;

[Collection(GlobalStateCollection.Name)]
public sealed class DiagnosticsReportTests : IDisposable
{
    private readonly IGpuProvider? _gpuProvider = ServiceLocator.GpuProvider;
    private readonly List<IGpuProvider> _availableProviders = ServiceLocator.AvailableProviders;
    private readonly ISettingsService? _settingsService = ServiceLocator.SettingsService;
    private readonly AlertService? _alertService = ServiceLocator.AlertService;
    private readonly HttpApiServer? _httpApiServer = ServiceLocator.HttpApiServer;
    private readonly bool _isPipeServerRunning = ServiceLocator.IsPipeServerRunning;

    public DiagnosticsReportTests()
    {
        ServiceLocator.GpuProvider = null;
        ServiceLocator.AvailableProviders = [];
        ServiceLocator.SettingsService = null;
        ServiceLocator.AlertService = null;
        ServiceLocator.HttpApiServer = null;
        ServiceLocator.IsPipeServerRunning = false;
    }

    public void Dispose()
    {
        ServiceLocator.GpuProvider = _gpuProvider;
        ServiceLocator.AvailableProviders = _availableProviders;
        ServiceLocator.SettingsService = _settingsService;
        ServiceLocator.AlertService = _alertService;
        ServiceLocator.HttpApiServer = _httpApiServer;
        ServiceLocator.IsPipeServerRunning = _isPipeServerRunning;
    }

    private static string[] GenerateLines()
    {
        var culture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            return DiagnosticsReport.Generate().Split(Environment.NewLine);
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
        }
    }

    [Fact]
    public void Generate_NothingConfigured_ReportsMissingServices()
    {
        var lines = GenerateLines();

        Assert.Contains("Active Provider: (none)", lines);
        Assert.Contains("Named Pipe: Stopped", lines);
        Assert.Contains("HTTP API: Not configured", lines);
        Assert.DoesNotContain("[Current Readings]", lines);
    }

    [Fact]
    public void Generate_GpuProvider_ReportsHardwareAndReadings()
    {
        var gpu = new StubProvider();
        ServiceLocator.GpuProvider = gpu;
        ServiceLocator.AvailableProviders = [gpu, new DemoGpuProvider()];

        var lines = GenerateLines();

        Assert.Contains("Active Provider: StubProvider", lines);
        Assert.Contains("Available Providers: StubProvider, DemoGpuProvider", lines);
        Assert.Contains("Hardware Name: NVIDIA GeForce RTX 4090", lines);
        Assert.Contains("Power Limit (raw): 432.1 W", lines);
        Assert.Contains("TDP Lookup: 450W (matched)", lines);
        Assert.Contains("Primary: 12.3%", lines);
        Assert.Contains("Temp: 45.6°C", lines);
        Assert.Contains("Secondary: 78.9W", lines);
    }

    [Fact]
    public void Generate_GpuNotInTable_ReportsNoMatch()
    {
        ServiceLocator.GpuProvider = new StubProvider { Name = "Some other GPU" };

        Assert.Contains("TDP Lookup: no match", GenerateLines());
    }

    [Fact]
    public void Generate_CpuNetworkProvider_ReportsMemoryInsteadOfPowerLimit()
    {
        ServiceLocator.GpuProvider = new StubProvider { Mode = HardwareMode.CpuNetwork, PowerLimit = 32 };

        var lines = GenerateLines();

        Assert.Contains("Total Memory: 32 GB", lines);
        Assert.DoesNotContain(lines, l => l.StartsWith("Power Limit") || l.StartsWith("TDP Lookup"));
    }

    [Fact]
    public void Generate_FailedSensorReads_ShowsNotAvailable()
    {
        ServiceLocator.GpuProvider = new StubProvider
        {
            Read = () => new GpuReading(float.NaN, 0, float.NaN, DateTime.Now)
        };

        var lines = GenerateLines();

        Assert.Contains("Primary: N/A", lines);
        Assert.Contains("Temp: 0.0°C", lines); // a real zero is not "no data"
        Assert.Contains("Secondary: N/A", lines);
    }

    [Fact]
    public void Generate_ReadingThrows_ReportsErrorAndKeepsRest()
    {
        ServiceLocator.GpuProvider = new StubProvider { Read = () => throw new InvalidOperationException("driver lost") };

        var lines = GenerateLines();

        Assert.Contains("(Failed to read: driver lost)", lines);
        Assert.Contains("Active Provider: StubProvider", lines);
    }

    [Fact]
    public void Generate_ServicesAndSettings_AreReported()
    {
        var alertService = new AlertService();
        alertService.RegisterAction(AlertActionConfig.CreateCommandLine("Cmd1", "echo test"));
        alertService.RegisterAction(AlertActionConfig.CreateCommandLine("Cmd2", "echo test"));
        alertService.RegisterGroup(AlertGroup.CreateDefault());
        ServiceLocator.AlertService = alertService;
        ServiceLocator.IsPipeServerRunning = true;
        ServiceLocator.SettingsService = new FakeSettingsService(new AppSettings
        {
            SamplingIntervalSeconds = 7,
            Language = "ja",
            HttpApiEnabled = true,
            HttpApiPort = 51234,
            WatchdogEnabled = true
        });

        var lines = GenerateLines();

        Assert.Contains("Named Pipe: Running", lines);
        Assert.Contains("Alert Actions: 2 registered", lines);
        Assert.Contains("Alert Groups: 1 registered", lines);
        Assert.Contains("Settings Path: settings.json", lines);
        Assert.Contains("Sampling Interval: 7s", lines);
        Assert.Contains("Language: ja", lines);
        Assert.Contains("HTTP API Port: 51234", lines);
        Assert.Contains("Watchdog Enabled: True", lines);
    }

    [Fact]
    public void Generate_NeverContainsSecrets()
    {
        // Every secret contains this marker, so a leak of any of them is found
        const string marker = "S3CR3T";
        var telegram = AlertActionConfig.CreateTelegram("Tg", $"123456:{marker}-token", $"{marker}-chat");
        var discord = AlertActionConfig.CreateDiscord("Dc", $"https://discord.com/api/webhooks/1/{marker}");
        var webhook = AlertActionConfig.CreateHttpWebhook("Hook", $"https://example.com/{marker}");
        webhook.WebhookHeaders = new Dictionary<string, string> { ["Authorization"] = $"Bearer {marker}" };
        var email = AlertActionConfig.CreateEmail("Mail", "smtp.example.com", 587, "a@example.com", "b@example.com",
            "user", $"{marker}-password");

        var settings = new AppSettings
        {
            HttpApiEnabled = true,
            HttpApiKey = $"{marker}-key",
            TelegramBotToken = $"{marker}-legacy-token",
            LineNotifyAccessToken = $"{marker}-legacy-line",
            AlertActions = [telegram, discord, webhook, email]
        };
        var alertService = new AlertService();
        foreach (var config in settings.AlertActions)
            alertService.RegisterAction(config);

        // Never started: only its state is reported
        using var server = new HttpApiServer(alertService, settings.HttpApiPort, settings.HttpApiKey);
        ServiceLocator.SettingsService = new FakeSettingsService(settings);
        ServiceLocator.AlertService = alertService;
        ServiceLocator.HttpApiServer = server;
        ServiceLocator.GpuProvider = new StubProvider();

        var lines = GenerateLines();

        Assert.Contains("HTTP API: Stopped", lines);
        Assert.Contains("HTTP API Enabled: True", lines);
        Assert.NotNull(alertService.GetAction("Tg"));
        Assert.NotNull(alertService.GetAction("Dc"));
        Assert.DoesNotContain(lines, l => l.Contains(marker, StringComparison.OrdinalIgnoreCase));
    }

    private sealed class StubProvider : IGpuProvider
    {
        public string Name { get; init; } = "NVIDIA GeForce RTX 4090";
        public Func<GpuReading> Read { get; init; } = () => new GpuReading(12.34f, 45.61f, 78.92f, DateTime.Now);

        public HardwareMode Mode { get; init; } = HardwareMode.Gpu;
        public float PowerLimit { get; init; } = 432.1f;
        public bool IsAvailable => true;
        public string PrimaryMetricLabel => "Primary";
        public string TemperatureLabel => "Temp";
        public string TemperatureUnit => "°C";
        public string SecondaryMetricLabel => "Secondary";
        public string SecondaryMetricUnit => "W";

        public string GetGpuName() => Name;
        public GpuReading GetCurrentReading() => Read();
        public void Dispose() { }
    }
}
