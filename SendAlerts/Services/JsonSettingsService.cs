using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using SendAlerts.Core.Interfaces;
using Serilog;

namespace SendAlerts.Services;

/// <summary>
/// T3-2: JSON 檔案設定服務實作
/// </summary>
public class JsonSettingsService : ISettingsService
{
    private readonly string _settingsFilePath;
    private const int ReadAttempts = 3;
    private const int ReadRetryDelayMs = 100;

    private readonly JsonSerializerOptions _jsonOptions;

    // Load() runs on background threads too; it must not see the files while Save() swaps them
    private readonly object _ioLock = new();

    private enum ReadStatus { Ok, Missing, Invalid, Unreadable }

    /// <param name="settingsDirectory">設定檔目錄 (null = 預設的使用者設定目錄)</param>
    public JsonSettingsService(string? settingsDirectory = null)
    {
        // 跨平台路徑: %AppData%/SendAlerts (Windows) 或 ~/.config/SendAlerts (Linux)
        var appDirectory = settingsDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SendAlerts");

        // 確保目錄存在
        Directory.CreateDirectory(appDirectory);

        _settingsFilePath = Path.Combine(appDirectory, "settings.json");

        _jsonOptions = new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            // TA4-1: 列舉以字串形式序列化 (更易讀)
            Converters = { new JsonStringEnumConverter<AlertActionType>() }
        };
    }

    public string GetSettingsFilePath() => _settingsFilePath;

    private string BackupFilePath => _settingsFilePath + ".bak";

    public AppSettings Load()
    {
        lock (_ioLock)
        {
            try
            {
                return LoadCore();
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Failed to load settings, using defaults");
                return new AppSettings { IsLoadFallback = true };
            }
        }
    }

    private AppSettings LoadCore()
    {
        var status = TryRead(_settingsFilePath, out var settings);
        if (status == ReadStatus.Invalid)
            TryPreserveCopy(_settingsFilePath);

        if (settings == null)
        {
            var backupStatus = TryRead(BackupFilePath, out settings);
            if (backupStatus == ReadStatus.Invalid)
                TryPreserveCopy(BackupFilePath);

            if (status == ReadStatus.Missing && backupStatus == ReadStatus.Missing)
            {
                Log.Information("設定檔不存在，建立預設設定: {Path}", _settingsFilePath);
                settings = new AppSettings();

                // TA4-3: 首次啟動時初始化預設群組
                SettingsMigrator.InitializeDefaultGroups(settings);
                TrySave(settings);

                return settings;
            }

            if (settings == null)
            {
                Log.Error("Settings file and its backup are unusable, using defaults: {Path}", _settingsFilePath);
                return new AppSettings { IsLoadFallback = true };
            }

            Log.Warning("Settings recovered from backup: {Path}", BackupFilePath);

            // An unreadable settings.json is probably intact and newer than the backup
            settings.IsLoadFallback = status == ReadStatus.Unreadable;
        }

        // TA4-2: 自動遷移舊版設定
        var changed = SettingsMigrator.NeedsMigration(settings) && SettingsMigrator.Migrate(settings);

        // TA4-3: 首次啟動時初始化預設群組
        // (skipped while a migration step is pending, because it would mark the file as fully migrated)
        if (!SettingsMigrator.NeedsMigration(settings) && SettingsMigrator.NeedsDefaultGroups(settings))
            changed |= SettingsMigrator.InitializeDefaultGroups(settings);

        // If this save fails, the change is made again on the next load
        if (changed && !settings.IsLoadFallback && TrySave(settings))
            Log.Information("Migrated settings saved");

        Log.Information("已載入設定檔: {Path}", _settingsFilePath);
        return settings;
    }

    /// <summary>
    /// Reads and decrypts one settings file. settings is non-null only for ReadStatus.Ok.
    /// </summary>
    private ReadStatus TryRead(string path, out AppSettings? settings)
    {
        settings = null;

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                string json;
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
                using (var reader = new StreamReader(fs))
                {
                    json = reader.ReadToEnd();
                }

                var parsed = JsonSerializer.Deserialize<AppSettings>(json, _jsonOptions);
                if (parsed == null)
                {
                    Log.Error("Settings file contains no settings: {Path}", path);
                    return ReadStatus.Invalid;
                }

                Normalize(parsed);

                // Decrypt sensitive fields after loading
                CredentialProtector.UnprotectSensitiveFields(parsed);

                settings = parsed;
                return ReadStatus.Ok;
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return ReadStatus.Missing;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt >= ReadAttempts)
                {
                    Log.Error(ex, "Settings file cannot be read: {Path}", path);
                    return ReadStatus.Unreadable;
                }

                Thread.Sleep(ReadRetryDelayMs);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Settings file cannot be parsed: {Path}", path);
                return ReadStatus.Invalid;
            }
        }
    }

    /// <summary>
    /// Repairs values that a hand-edited file can contain but the app cannot work with.
    /// </summary>
    private static void Normalize(AppSettings settings)
    {
        settings.AlertActions ??= new();
        settings.AlertActions.RemoveAll(a => a == null);
        settings.AlertGroups ??= new();
        settings.AlertGroups.RemoveAll(g => g == null);
        foreach (var group in settings.AlertGroups)
            group.ActionInstanceIds ??= new();
        settings.ChartSlots ??= new();
        settings.ChartSlots.RemoveAll(c => c == null);

        settings.SamplingIntervalSeconds = Math.Clamp(settings.SamplingIntervalSeconds,
            AppConstants.SamplingIntervalMin, AppConstants.SamplingIntervalMax);
    }

    /// <summary>
    /// Copies a file to {name}.corrupt-{timestamp}. The timestamp is the file's own write time,
    /// so repeated calls for the same content make only one copy.
    /// </summary>
    private static void PreserveCopy(string path)
    {
        var source = new FileInfo(path);
        var copyPath = $"{path}.corrupt-{source.LastWriteTimeUtc:yyyyMMddHHmmssfff}";
        var copy = new FileInfo(copyPath);
        if (copy.Exists && copy.Length == source.Length) return;

        File.Copy(path, copyPath, overwrite: true);
        Log.Warning("Settings file copied to {CopyPath}", copyPath);
    }

    private static void TryPreserveCopy(string path)
    {
        try
        {
            PreserveCopy(path);
        }
        catch (Exception ex)
        {
            // Not fatal here: Save() needs the copy before it overwrites the file, and tries again
            Log.Warning(ex, "Failed to copy settings file: {Path}", path);
        }
    }

    private bool TrySave(AppSettings settings)
    {
        try
        {
            Save(settings);
            return true;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Loaded settings could not be saved, continuing with the values in memory");
            return false;
        }
    }

    public void Save(AppSettings settings)
    {
        lock (_ioLock)
        {
            SaveCore(settings);
        }
    }

    private void SaveCore(AppSettings settings)
    {
        var tmpPath = _settingsFilePath + ".tmp";
        try
        {
            // Encrypt a copy, so the caller's object never holds encrypted values
            var copy = JsonSerializer.Deserialize<AppSettings>(
                JsonSerializer.Serialize(settings, _jsonOptions), _jsonOptions)!;
            CredentialProtector.ProtectSensitiveFields(copy);

            var json = JsonSerializer.Serialize(copy, _jsonOptions);

            // Atomic write: write to .tmp, fsync, then replace target. A crash mid-write
            // leaves either the original settings.json untouched OR a leftover .tmp,
            // never a half-written settings.json that Load() would treat as corrupt.
            using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(fs))
            {
                writer.Write(json);
                writer.Flush();
                fs.Flush(flushToDisk: true);
            }

            var currentStatus = TryRead(_settingsFilePath, out _);
            if (currentStatus == ReadStatus.Unreadable)
                throw new IOException($"The existing settings file cannot be read and will not be overwritten: {_settingsFilePath}");

            // The caller never saw the content that is about to be replaced
            if (currentStatus == ReadStatus.Invalid || (settings.IsLoadFallback && currentStatus == ReadStatus.Ok))
                PreserveCopy(_settingsFilePath);

            // This save or the next one replaces the backup as well
            if (settings.IsLoadFallback && File.Exists(BackupFilePath))
                PreserveCopy(BackupFilePath);

            if (currentStatus == ReadStatus.Ok)
            {
                ReplaceWithBackup(tmpPath);
            }
            else
            {
                // An invalid settings.json must not replace the good .bak
                File.Move(tmpPath, _settingsFilePath, overwrite: true);
            }

            settings.IsLoadFallback = false;
            Log.Information("設定已儲存: {Path}", _settingsFilePath);
        }
        catch (Exception ex)
        {
            // Best-effort cleanup of orphan tmp, unless it is the only copy of the new settings
            try { if (File.Exists(_settingsFilePath)) File.Delete(tmpPath); } catch { /* ignore */ }
            Log.Error(ex, "儲存設定檔時發生錯誤");
            throw;
        }
    }

    private void ReplaceWithBackup(string tmpPath)
    {
        try
        {
            // File.Replace is atomic on NTFS and ext4. ignoreMetadataErrors=true
            // tolerates ACL/attribute mismatches between tmp and target.
            File.Replace(tmpPath, _settingsFilePath, BackupFilePath, ignoreMetadataErrors: true);
        }
        catch (Exception ex) when (!File.Exists(_settingsFilePath) && File.Exists(tmpPath))
        {
            // Replace can fail after it has already renamed settings.json to .bak
            Log.Warning(ex, "Settings file replace stopped half-way, moving the new file into place");
            File.Move(tmpPath, _settingsFilePath);
        }
    }
}
