using System.Globalization;
using System.Text.RegularExpressions;
using SendAlerts.Core.Interfaces;
using SendAlerts.Interfaces;
using SendAlerts.Services;
using SendAlerts.ViewModels;

namespace SendAlerts.Tests;

/// <summary>
/// Clears the services the view models look up, switches the UI to English, and restores
/// everything on Dispose. Only for classes in GlobalStateCollection.
/// </summary>
internal sealed class ViewModelTestScope : IDisposable
{
    private readonly ISettingsService? _settings = ServiceLocator.SettingsService;
    private readonly AlertService? _alerts = ServiceLocator.AlertService;
    private readonly IStartupManager? _startup = ServiceLocator.StartupManager;
    private readonly IShellCommandProvider? _shell = ServiceLocator.ShellCommandProvider;
    private readonly IHwinfoProvider? _hwinfo = ServiceLocator.HwinfoProvider;
    private readonly ISensorDataProvider? _lhm = ServiceLocator.LhmSensorProvider;
    private readonly IGpuProvider? _gpu = ServiceLocator.GpuProvider;
    private readonly Dictionary<HardwareMode, IGpuProvider> _providers = ServiceLocator.ProvidersByMode;
    private readonly CultureInfo _language = LocalizationService.Instance.CurrentCulture;
    private readonly CultureInfo _culture = CultureInfo.CurrentCulture;
    private readonly CultureInfo _uiCulture = CultureInfo.CurrentUICulture;

    public ViewModelTestScope(ISettingsService? settings = null)
    {
        ServiceLocator.SettingsService = settings;
        ServiceLocator.AlertService = null;
        ServiceLocator.StartupManager = null;
        ServiceLocator.ShellCommandProvider = null;
        ServiceLocator.HwinfoProvider = null;
        ServiceLocator.LhmSensorProvider = null;
        ServiceLocator.GpuProvider = null;
        ServiceLocator.ProvidersByMode = new Dictionary<HardwareMode, IGpuProvider>();
        LocalizationService.Instance.SetCulture(new CultureInfo("en"));
    }

    public void Dispose()
    {
        ServiceLocator.SettingsService = _settings;
        ServiceLocator.AlertService = _alerts;
        ServiceLocator.StartupManager = _startup;
        ServiceLocator.ShellCommandProvider = _shell;
        ServiceLocator.HwinfoProvider = _hwinfo;
        ServiceLocator.LhmSensorProvider = _lhm;
        ServiceLocator.GpuProvider = _gpu;
        ServiceLocator.ProvidersByMode = _providers;
        LocalizationService.Instance.SetCulture(_language);
        CultureInfo.CurrentCulture = _culture;
        CultureInfo.CurrentUICulture = _uiCulture;
    }
}

[Collection(GlobalStateCollection.Name)]
public sealed class SettingsViewModelTests : IDisposable
{
    private const string KeyRequired = "An API key is required to enable the HTTP API. Click Generate to create one.";
    private const string CopyFailed = "Could not copy to clipboard. Please try again.";

    private readonly ViewModelTestScope _scope = new();

    public void Dispose() => _scope.Dispose();

    [Fact]
    public void Save_ChangedValues_AreVisibleToNextViewModel()
    {
        var service = new FakeSettingsService(new AppSettings { DisclaimerAccepted = true });
        var vm = new SettingsViewModel(service);
        var saved = 0;
        vm.OnSaved += () => saved++;

        vm.SamplingIntervalSeconds = 5;
        vm.HttpApiEnabled = true;
        vm.HttpApiPort = 12345;
        vm.HttpApiKey = "key";
        vm.WatchdogEnabled = true;
        vm.ShutdownWatchdogOnExit = false;
        vm.SelectedLanguage = vm.AvailableLanguages.Single(l => l.Code == "ja");
        Assert.True(vm.HasChanges);
        vm.SaveCommand.Execute(null);

        Assert.Equal(1, saved);
        Assert.False(vm.HasChanges);
        var reloaded = new SettingsViewModel(service);
        Assert.Equal(5, reloaded.SamplingIntervalSeconds);
        Assert.True(reloaded.HttpApiEnabled);
        Assert.Equal(12345, reloaded.HttpApiPort);
        Assert.Equal("key", reloaded.HttpApiKey);
        Assert.True(reloaded.WatchdogEnabled);
        Assert.False(reloaded.ShutdownWatchdogOnExit);
        Assert.Equal("ja", reloaded.SelectedLanguage?.Code);
        Assert.False(reloaded.HasChanges);
        // Settings that the window does not show are untouched
        Assert.True(service.Load().DisclaimerAccepted);
    }

    [Fact]
    public void Save_AutoLanguage_IsStoredAsNull()
    {
        var service = new FakeSettingsService(new AppSettings { Language = "ja" });
        var vm = new SettingsViewModel(service);

        vm.SelectedLanguage = vm.AvailableLanguages.Single(l => l.Code == "auto");
        vm.SaveCommand.Execute(null);

        Assert.Null(service.Load().Language);
    }

    [Fact]
    public void Constructor_UnknownLanguage_SelectsAuto()
    {
        var vm = new SettingsViewModel(new FakeSettingsService(new AppSettings { Language = "xx" }));

        Assert.Equal("auto", vm.SelectedLanguage?.Code);
    }

    [Fact]
    public void Save_ServiceThrows_ShowsErrorAndKeepsWindowOpen()
    {
        var service = new FakeSettingsService { SaveException = new IOException("disk full") };
        var vm = new SettingsViewModel(service) { SamplingIntervalSeconds = 5 };
        var saved = false;
        vm.OnSaved += () => saved = true;

        vm.SaveCommand.Execute(null);

        Assert.Equal("Save failed: disk full", vm.StatusMessage);
        Assert.False(saved);
        Assert.True(vm.HasChanges);
    }

    [Fact]
    public void Cancel_AfterFailedSave_RestoresStoredValues()
    {
        var service = new FakeSettingsService(new AppSettings { SamplingIntervalSeconds = 2 })
        {
            SaveException = new IOException("disk full")
        };
        var vm = new SettingsViewModel(service) { SamplingIntervalSeconds = 9 };

        vm.SaveCommand.Execute(null);
        vm.CancelCommand.Execute(null);

        Assert.Equal(2, vm.SamplingIntervalSeconds);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Save_HttpApiEnabledWithoutKey_IsRejected(string key)
    {
        var service = new FakeSettingsService();
        var vm = new SettingsViewModel(service) { HttpApiEnabled = true, HttpApiKey = key };

        vm.SaveCommand.Execute(null);

        Assert.Equal(KeyRequired, vm.StatusMessage);
        Assert.Equal(0, service.SaveCount);
    }

    [Fact]
    public void Save_HttpApiDisabledWithoutKey_IsAccepted()
    {
        var service = new FakeSettingsService();

        new SettingsViewModel(service).SaveCommand.Execute(null);

        Assert.Equal(1, service.SaveCount);
    }

    [Fact]
    public void GenerateApiKey_CreatesNewAlphanumericKeyThatCanBeSaved()
    {
        var service = new FakeSettingsService();
        var vm = new SettingsViewModel(service) { HttpApiEnabled = true };

        vm.GenerateApiKeyCommand.Execute(null);
        var first = vm.HttpApiKey;
        vm.GenerateApiKeyCommand.Execute(null);
        vm.SaveCommand.Execute(null);

        Assert.Matches(new Regex(@"\A[A-Za-z0-9]{32}\z"), first);
        Assert.NotEqual(first, vm.HttpApiKey);
        Assert.True(vm.HasApiKey);
        Assert.Equal(vm.HttpApiKey, service.Load().HttpApiKey);
    }

    [Theory]
    [InlineData(-1, 1024)]
    [InlineData(1023, 1024)]
    [InlineData(1024, 1024)]
    [InlineData(65535, 65535)]
    [InlineData(65536, 65535)]
    public void Save_Port_IsClampedToValidRange(int entered, int expected)
    {
        var service = new FakeSettingsService();
        var vm = new SettingsViewModel(service) { HttpApiPort = entered };

        vm.SaveCommand.Execute(null);

        Assert.Equal(expected, vm.HttpApiPort);
        Assert.Equal(expected, service.Load().HttpApiPort);
    }

    [Theory]
    [InlineData(0, AppConstants.SamplingIntervalMin)]
    [InlineData(3, 3)]
    [InlineData(999, AppConstants.SamplingIntervalMax)]
    public void Save_SamplingInterval_IsClampedToValidRange(int entered, int expected)
    {
        var service = new FakeSettingsService();
        var vm = new SettingsViewModel(service) { SamplingIntervalSeconds = entered };

        vm.SaveCommand.Execute(null);

        Assert.Equal(expected, service.Load().SamplingIntervalSeconds);
    }

    [Fact]
    public void Save_UndecryptableKey_IsShownBlankAndKept()
    {
        var service = new FakeSettingsService(new AppSettings { HttpApiKey = "ENC:unreadable" });
        var vm = new SettingsViewModel(service);
        Assert.Equal(string.Empty, vm.HttpApiKey);
        Assert.False(vm.HasApiKey);

        vm.SaveCommand.Execute(null);

        Assert.Equal("ENC:unreadable", service.Load().HttpApiKey);
    }

    [Fact]
    public void Save_NewKeyOverUndecryptableKey_ReplacesIt()
    {
        var service = new FakeSettingsService(new AppSettings { HttpApiKey = "ENC:unreadable" });
        var vm = new SettingsViewModel(service) { HttpApiKey = "new" };

        vm.SaveCommand.Execute(null);

        Assert.Equal("new", service.Load().HttpApiKey);
    }

    [Fact]
    public void Save_ReadableKeyCleared_IsRemoved()
    {
        var service = new FakeSettingsService(new AppSettings { HttpApiKey = "old" });
        var vm = new SettingsViewModel(service) { HttpApiKey = "" };

        vm.SaveCommand.Execute(null);

        Assert.Equal("", service.Load().HttpApiKey);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void Save_StartupChanged_UpdatesStartupEntry(bool initial, bool wanted)
    {
        var startup = new FakeStartupManager { Enabled = initial };
        ServiceLocator.StartupManager = startup;
        var vm = new SettingsViewModel(new FakeSettingsService());
        Assert.Equal(initial, vm.StartupEnabled);
        var saved = false;
        vm.OnSaved += () => saved = true;

        vm.StartupEnabled = wanted;
        vm.SaveCommand.Execute(null);

        Assert.Equal(wanted, startup.Enabled);
        Assert.True(saved);
    }

    [Fact]
    public void Save_StartupChangeBlocked_SavesTheRestAndShowsActualState()
    {
        ServiceLocator.StartupManager = new FakeStartupManager { Blocked = true };
        var service = new FakeSettingsService();
        var vm = new SettingsViewModel(service) { StartupEnabled = true, SamplingIntervalSeconds = 4 };
        var saved = false;
        vm.OnSaved += () => saved = true;

        vm.SaveCommand.Execute(null);

        Assert.Equal(4, service.Load().SamplingIntervalSeconds);
        Assert.False(vm.StartupEnabled);
        Assert.StartsWith("Other settings were saved", vm.StatusMessage);
        Assert.False(saved);
    }

    [Fact]
    public void Cancel_DiscardsChanges()
    {
        var service = new FakeSettingsService(new AppSettings { SamplingIntervalSeconds = 2, HttpApiKey = "old" });
        var vm = new SettingsViewModel(service) { SamplingIntervalSeconds = 9, HttpApiKey = "new" };
        var cancelled = false;
        vm.OnCancelled += () => cancelled = true;

        vm.CancelCommand.Execute(null);

        Assert.True(cancelled);
        Assert.Equal(2, vm.SamplingIntervalSeconds);
        Assert.Equal("old", vm.HttpApiKey);
        Assert.False(vm.HasChanges);
        Assert.Equal(0, service.SaveCount);
    }

    [Theory]
    [InlineData(true, "API Key copied to clipboard")]
    [InlineData(false, CopyFailed)]
    public async Task CopyApiKey_ReportsClipboardResult(bool copied, string expectedStatus)
    {
        var vm = new SettingsViewModel(new FakeSettingsService(new AppSettings { HttpApiKey = "secret" }));
        string? text = null;
        vm.CopyToClipboardRequested += t =>
        {
            text = t;
            return Task.FromResult(copied);
        };

        await vm.CopyApiKeyCommand.ExecuteAsync(null);

        Assert.Equal("secret", text);
        Assert.Equal(expectedStatus, vm.StatusMessage);
    }

    [Fact]
    public async Task CopyApiKey_NoClipboardHandler_ReportsFailure()
    {
        var vm = new SettingsViewModel(new FakeSettingsService(new AppSettings { HttpApiKey = "secret" }));

        await vm.CopyApiKeyCommand.ExecuteAsync(null);

        Assert.Equal(CopyFailed, vm.StatusMessage);
    }

    [Fact]
    public async Task CopyApiKey_WithoutKey_DoesNotTouchClipboard()
    {
        var vm = new SettingsViewModel(new FakeSettingsService());
        var called = false;
        vm.CopyToClipboardRequested += _ => Task.FromResult(called = true);

        await vm.CopyApiKeyCommand.ExecuteAsync(null);

        Assert.False(called);
    }

    [Theory]
    [InlineData(true, "Example command copied to clipboard")]
    [InlineData(false, CopyFailed)]
    public async Task CopyExampleCommand_UsesCurrentPortAndKey(bool copied, string expectedStatus)
    {
        var vm = new SettingsViewModel(new FakeSettingsService()) { HttpApiPort = 23456, HttpApiKey = "secret" };
        var text = "";
        vm.CopyToClipboardRequested += t =>
        {
            text = t;
            return Task.FromResult(copied);
        };

        await vm.CopyExampleCommandCommand.ExecuteAsync(null);

        Assert.Contains("$headers = @{ \"X-API-Key\" = \"secret\" }", text);
        Assert.Contains("-Uri \"http://YOUR_IP:23456/api/send\" -Method Post", text);
        Assert.Equal(expectedStatus, vm.StatusMessage);
    }

    private sealed class FakeStartupManager : IStartupManager
    {
        public bool Enabled { get; set; }
        public bool Blocked { get; init; }
        public bool IsSupported => true;
        public bool IsStartupEnabled() => Enabled;
        public bool EnableStartup() => Set(true);
        public bool DisableStartup() => Set(false);
        public bool ToggleStartup() => Set(!Enabled);

        private bool Set(bool value)
        {
            if (Blocked) return false;
            Enabled = value;
            return true;
        }
    }
}
