using System.Text.Json;
using SendAlerts.Core.Interfaces;
using SendAlerts.Implementations;
using SendAlerts.Models;
using SendAlerts.Services;

namespace SendAlerts.Tests;

[Collection(GlobalStateCollection.Name)]
public sealed class JsonSettingsServiceTests : IDisposable
{
    private readonly TempDirectory _dir = new();
    private readonly IGpuProvider? _originalProvider = ServiceLocator.GpuProvider;
    private readonly JsonSettingsService _service;
    private readonly string _mainPath;
    private readonly string _backupPath;

    public JsonSettingsServiceTests()
    {
        CredentialProtector.SetKeyDirectory(_dir.Path);
        ServiceLocator.GpuProvider = null;
        _service = new JsonSettingsService(_dir.Path);
        _mainPath = _dir.File("settings.json");
        _backupPath = _dir.File("settings.json.bak");
    }

    public void Dispose()
    {
        ServiceLocator.GpuProvider = _originalProvider;
        CredentialProtector.SetKeyDirectory(null);
        _dir.Dispose();
    }

    private string[] CorruptCopies(string name) => Directory.GetFiles(_dir.Path, name + ".corrupt-*");

    /// <summary>
    /// Settings that need no migration and no default groups, so Load() does not save them again
    /// </summary>
    private static AppSettings Complete(string apiKey = "")
    {
        var settings = new AppSettings { SettingsVersion = SettingsMigrator.CurrentVersion, HttpApiKey = apiKey };
        settings.AlertGroups.Add(AlertGroup.CreateDefault());
        settings.ChartSlots.Add(new ChartSlotConfig { SourceType = ChartSlotSourceType.Off });
        return settings;
    }

    /// <summary>
    /// settings.json holds "new", the backup holds "old"
    /// </summary>
    private void SaveTwice()
    {
        _service.Save(Complete("old"));
        _service.Save(Complete("new"));
    }

    [Fact]
    public void Load_NoFiles_CreatesFileWithDefaultGroups()
    {
        var settings = _service.Load();

        Assert.False(settings.IsLoadFallback);
        Assert.Equal(["Default", "Critical", "Warning", "Info"], settings.AlertGroups.Select(g => g.Name));
        Assert.True(File.Exists(_mainPath));
        var names = settings.AlertGroups.Select(g => g.Name);
        Assert.Equal(names, new JsonSettingsService(_dir.Path).Load().AlertGroups.Select(g => g.Name));
    }

    [Fact]
    public void Save_ThenLoad_RestoresValues()
    {
        var settings = Complete();
        settings.Language = "zh-TW";
        settings.SamplingIntervalSeconds = 3;
        settings.HttpApiEnabled = true;
        settings.HttpApiPort = 12345;
        settings.AlertActions.Add(new AlertActionConfig
        {
            InstanceId = "cmd", ActionType = AlertActionType.CommandLine, Command = "echo 警報 {message}", CooldownSeconds = 7
        });
        settings.AlertGroups[0].ActionInstanceIds.Add("cmd");
        settings.ChartSlots.Add(new ChartSlotConfig
        {
            SourceType = ChartSlotSourceType.External, ExternalSource = ChartSourceType.HWiNFO, SensorName = "CPU", SensorEntry = "Tdie"
        });

        _service.Save(settings);
        var loaded = _service.Load();

        Assert.False(loaded.IsLoadFallback);
        Assert.Equal(JsonSerializer.Serialize(settings), JsonSerializer.Serialize(loaded));
    }

    [Fact]
    public void Save_Secrets_EncryptedOnDiskButNotInCallersObject()
    {
        var settings = Complete("secret-http");
        settings.TelegramBotToken = "secret-telegram-legacy";
        settings.LineNotifyAccessToken = "secret-line";
        settings.AlertActions.Add(new AlertActionConfig
        {
            InstanceId = "all",
            TelegramBotToken = "secret-telegram",
            DiscordWebhookUrl = "secret-discord",
            SmtpPassword = "secret-smtp",
            WebhookUrl = "secret-webhook"
        });
        var before = JsonSerializer.Serialize(settings);

        _service.Save(settings);

        var json = File.ReadAllText(_mainPath);
        Assert.DoesNotContain("secret-", json);
        Assert.Equal(7, json.Split("\"ENC:").Length - 1);
        Assert.Equal(before, JsonSerializer.Serialize(settings));
        Assert.Equal(before, JsonSerializer.Serialize(_service.Load()));
    }

    [Fact]
    public void Load_KeyFileMissing_KeepsEncryptedSecretsThroughSave()
    {
        _service.Save(Complete("secret"));
        var keyPath = _dir.File(".credentials.key");
        File.Move(keyPath, keyPath + ".away");
        CredentialProtector.SetKeyDirectory(_dir.Path);

        var settings = _service.Load();
        Assert.True(CredentialProtector.IsEncrypted(settings.HttpApiKey));
        settings.SamplingIntervalSeconds = 5;
        _service.Save(settings);

        File.Move(keyPath + ".away", keyPath);
        var restored = _service.Load();
        Assert.Equal("secret", restored.HttpApiKey);
        Assert.Equal(5, restored.SamplingIntervalSeconds);
    }

    [Fact]
    public void Save_Repeatedly_LeavesOnlyMainBackupAndKeyFile()
    {
        SaveTwice();
        _service.Save(Complete("newest"));

        Assert.Equal(
            [".credentials.key", "settings.json", "settings.json.bak"],
            Directory.GetFiles(_dir.Path).Select(p => Path.GetFileName(p)).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("{ typo")]
    [InlineData("null")]
    [InlineData("")]
    public void Load_InvalidFile_RecoversFromBackupAndKeepsOneCopy(string content)
    {
        SaveTwice();
        File.WriteAllText(_mainPath, content);

        var settings = _service.Load();
        _service.Load();

        Assert.Equal("old", settings.HttpApiKey);
        Assert.False(settings.IsLoadFallback);
        Assert.Equal(content, File.ReadAllText(Assert.Single(CorruptCopies("settings.json"))));
        Assert.Equal(content, File.ReadAllText(_mainPath));
    }

    [Fact]
    public void Load_MainFileMissing_RecoversFromBackup()
    {
        SaveTwice();
        File.Delete(_mainPath);

        var settings = _service.Load();

        Assert.Equal("old", settings.HttpApiKey);
        Assert.False(settings.IsLoadFallback);
    }

    [Fact]
    public void Load_MainFileMissingAndBackupInvalid_IsNotTreatedAsFirstStart()
    {
        File.WriteAllText(_backupPath, "{ typo");

        var settings = _service.Load();

        Assert.True(settings.IsLoadFallback);
        Assert.False(File.Exists(_mainPath));
        Assert.Equal("{ typo", File.ReadAllText(_backupPath));
        Assert.Equal("{ typo", File.ReadAllText(Assert.Single(CorruptCopies("settings.json.bak"))));
    }

    [Fact]
    public void Save_OverInvalidFile_KeepsGoodBackup()
    {
        SaveTwice();
        File.WriteAllText(_mainPath, "{ typo");

        _service.Save(Complete("fixed"));

        Assert.Equal("fixed", _service.Load().HttpApiKey);
        File.Delete(_mainPath);
        Assert.Equal("old", _service.Load().HttpApiKey);
        Assert.Equal("{ typo", File.ReadAllText(Assert.Single(CorruptCopies("settings.json"))));
    }

    [Fact]
    public void Load_InvalidFileWithoutBackup_ReturnsFallbackAndDoesNotOverwrite()
    {
        File.WriteAllText(_mainPath, "{ typo");

        var settings = _service.Load();

        Assert.True(settings.IsLoadFallback);
        Assert.Empty(settings.AlertGroups);
        Assert.Equal("{ typo", File.ReadAllText(_mainPath));
        Assert.Equal("{ typo", File.ReadAllText(Assert.Single(CorruptCopies("settings.json"))));
    }

    [Fact]
    public void Save_FallbackSettings_ClearsFlagAndFileLoadsNormally()
    {
        File.WriteAllText(_mainPath, "{ typo");
        File.WriteAllText(_backupPath, "also broken");
        var settings = _service.Load();
        Assert.True(settings.IsLoadFallback);
        settings.HttpApiKey = "fresh";

        _service.Save(settings);

        Assert.False(settings.IsLoadFallback);
        var loaded = _service.Load();
        Assert.False(loaded.IsLoadFallback);
        Assert.Equal("fresh", loaded.HttpApiKey);
        Assert.Equal("{ typo", File.ReadAllText(Assert.Single(CorruptCopies("settings.json"))));
        Assert.Equal("also broken", File.ReadAllText(Assert.Single(CorruptCopies("settings.json.bak"))));
    }

    [Fact]
    public void Save_FallbackSettingsOverReadableFiles_PreservesBoth()
    {
        SaveTwice();
        var main = File.ReadAllText(_mainPath);
        var backup = File.ReadAllText(_backupPath);
        var settings = Complete("fallback");
        settings.IsLoadFallback = true;

        _service.Save(settings);

        Assert.Equal(main, File.ReadAllText(Assert.Single(CorruptCopies("settings.json"))));
        Assert.Equal(backup, File.ReadAllText(Assert.Single(CorruptCopies("settings.json.bak"))));
        Assert.Equal("fallback", _service.Load().HttpApiKey);
    }

    [Fact]
    public void Load_FileLocked_ReturnsBackupMarkedAsFallback()
    {
        SaveTwice();

        AppSettings settings;
        using (new FileStream(_mainPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            settings = _service.Load();

        Assert.True(settings.IsLoadFallback);
        Assert.Equal("old", settings.HttpApiKey);
        Assert.Equal("new", _service.Load().HttpApiKey);
    }

    [Fact]
    public void Save_FileLocked_ThrowsAndKeepsFile()
    {
        SaveTwice();

        using (new FileStream(_mainPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.Throws<IOException>(() => _service.Save(Complete("lost")));

        Assert.Equal("new", _service.Load().HttpApiKey);
        Assert.False(File.Exists(_mainPath + ".tmp"));
    }

    [Fact]
    public void SaveAndLoad_FromSeveralThreads_NeverFailOrFallBack()
    {
        _service.Save(Complete("start"));

        // Without the lock, two saves collide on the same temp file
        Parallel.For(0, 24, new ParallelOptions { MaxDegreeOfParallelism = 8 }, i =>
        {
            _service.Save(Complete($"key-{i}"));
            Assert.StartsWith("key-", _service.Load().HttpApiKey);
        });

        Assert.Empty(CorruptCopies("settings.json"));
        Assert.False(File.Exists(_mainPath + ".tmp"));
    }

    [Theory]
    [InlineData(-4, AppConstants.SamplingIntervalMin)]
    [InlineData(0, AppConstants.SamplingIntervalMin)]
    [InlineData(int.MaxValue, AppConstants.SamplingIntervalMax)]
    public void Load_SamplingIntervalOutOfRange_Clamps(int stored, int expected)
    {
        var settings = Complete();
        settings.SamplingIntervalSeconds = stored;
        _service.Save(settings);

        Assert.Equal(expected, _service.Load().SamplingIntervalSeconds);
    }

    [Fact]
    public void Load_NullCollectionsAndEntries_AreRepaired()
    {
        File.WriteAllText(_mainPath, """
            {
              "settingsVersion": 4,
              "alertActions": [null, { "instanceId": "a" }],
              "alertGroups": [null, { "name": "G", "actionInstanceIds": null }],
              "chartSlots": null
            }
            """);

        var settings = _service.Load();

        Assert.False(settings.IsLoadFallback);
        Assert.Equal("a", Assert.Single(settings.AlertActions).InstanceId);
        var group = Assert.Single(settings.AlertGroups);
        Assert.Equal("G", group.Name);
        Assert.Empty(group.ActionInstanceIds);
        Assert.Empty(settings.ChartSlots);
    }

    [Fact]
    public void Load_V3WithoutProvider_LeavesMigrationToDesktop()
    {
        const string v3 = """{ "settingsVersion": 3, "alertGroups": null }""";
        File.WriteAllText(_mainPath, v3);

        var cli = _service.Load();

        Assert.Equal(3, cli.SettingsVersion);
        Assert.Empty(cli.ChartSlots);
        Assert.Empty(cli.AlertGroups); // Creating them would mark the file as version 4
        Assert.Equal(v3, File.ReadAllText(_mainPath));

        ServiceLocator.GpuProvider = new DemoGpuProvider();
        _service.Load();
        ServiceLocator.GpuProvider = null;

        // Loaded again without a provider, so these values come from the file
        var saved = _service.Load();
        Assert.Equal(4, saved.SettingsVersion);
        Assert.Equal(4, saved.ChartSlots.Count);
        Assert.Equal(4, saved.AlertGroups.Count);
    }

    [Fact]
    public void Load_MigrationCannotBeSaved_ReturnsMigratedSettings()
    {
        File.WriteAllText(_mainPath,
            """{ "settingsVersion": 1, "commandLineAlertEnabled": true, "commandLineAlertCommand": "echo" }""");
        // A directory with the name of the temp file makes Save() fail on every platform
        Directory.CreateDirectory(_mainPath + ".tmp");

        var settings = _service.Load();

        Assert.False(settings.IsLoadFallback);
        Assert.Equal("echo", Assert.Single(settings.AlertActions).Command);
        Assert.Contains("\"settingsVersion\": 1", File.ReadAllText(_mainPath));
    }
}
