using System;
using System.IO;
using System.Security.Cryptography;
using Serilog;

namespace SendAlerts.Services;

/// <summary>
/// Encrypts/decrypts sensitive credential fields using AES-CBC + HMAC-SHA256.
/// Key is stored in a local file alongside settings.json.
/// Encrypted values are prefixed with "ENC:" for detection.
/// A value that cannot be decrypted keeps its "ENC:" text, so a later save does not destroy it.
/// </summary>
public static class CredentialProtector
{
    private const string EncryptedPrefix = "ENC:";
    private const string KeyFileName = ".credentials.key";
    private const int KeySize = 32; // 256-bit AES key
    private const int HmacKeySize = 32; // 256-bit HMAC key
    private const int IvSize = 16; // AES block size

    private static byte[]? _cachedAesKey;
    private static byte[]? _cachedHmacKey;
    private static string? _keyDirectory;
    private static readonly object _keyLock = new();

    /// <summary>
    /// Set the directory of the key file (null = default) and forget the cached keys
    /// </summary>
    internal static void SetKeyDirectory(string? directory)
    {
        lock (_keyLock)
        {
            _keyDirectory = directory;
            _cachedAesKey = null;
            _cachedHmacKey = null;
        }
    }

    /// <summary>
    /// Check if a value is already encrypted (has ENC: prefix)
    /// </summary>
    public static bool IsEncrypted(string? value)
    {
        return value != null && value.StartsWith(EncryptedPrefix, StringComparison.Ordinal);
    }

    /// <summary>
    /// Encrypt a plaintext value. Returns "ENC:base64data" format.
    /// Returns the original value if null/empty.
    /// </summary>
    public static string? Encrypt(string? plainText)
    {
        if (string.IsNullOrEmpty(plainText)) return plainText;
        if (IsEncrypted(plainText)) return plainText; // Already encrypted

        try
        {
            var (aesKey, hmacKey) = LoadOrCreateKeys();

            // Generate random IV
            var iv = new byte[IvSize];
            RandomNumberGenerator.Fill(iv);

            // Encrypt with AES-CBC
            byte[] cipherText;
            using (var aes = Aes.Create())
            {
                aes.Key = aesKey;
                aes.IV = iv;
                aes.Mode = CipherMode.CBC;
                aes.Padding = PaddingMode.PKCS7;

                using var encryptor = aes.CreateEncryptor();
                var plainBytes = System.Text.Encoding.UTF8.GetBytes(plainText);
                cipherText = encryptor.TransformFinalBlock(plainBytes, 0, plainBytes.Length);
            }

            // Compute HMAC-SHA256 over IV + cipherText
            byte[] hmac;
            using (var hmacAlg = new HMACSHA256(hmacKey))
            {
                var dataToMac = new byte[iv.Length + cipherText.Length];
                Buffer.BlockCopy(iv, 0, dataToMac, 0, iv.Length);
                Buffer.BlockCopy(cipherText, 0, dataToMac, iv.Length, cipherText.Length);
                hmac = hmacAlg.ComputeHash(dataToMac);
            }

            // Format: IV (16) + CipherText (N) + HMAC (32)
            var result = new byte[iv.Length + cipherText.Length + hmac.Length];
            Buffer.BlockCopy(iv, 0, result, 0, iv.Length);
            Buffer.BlockCopy(cipherText, 0, result, iv.Length, cipherText.Length);
            Buffer.BlockCopy(hmac, 0, result, iv.Length + cipherText.Length, hmac.Length);

            return EncryptedPrefix + Convert.ToBase64String(result);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "[CredentialProtector] Failed to encrypt value");
            return plainText; // Return original on failure to avoid data loss
        }
    }

    /// <summary>
    /// Decrypt an encrypted value. Detects "ENC:" prefix.
    /// Returns plaintext values as-is (backward compatibility).
    /// Returns the original "ENC:" text when decryption fails; check with IsEncrypted().
    /// </summary>
    public static string? Decrypt(string? encryptedText)
    {
        if (string.IsNullOrEmpty(encryptedText)) return encryptedText;
        if (!IsEncrypted(encryptedText)) return encryptedText; // Not encrypted, return as-is

        try
        {
            if (LoadKeys() is not var (aesKey, hmacKey))
            {
                Log.Warning("[CredentialProtector] No usable key file, encrypted value kept as is");
                return encryptedText;
            }

            var data = Convert.FromBase64String(encryptedText[EncryptedPrefix.Length..]);

            // Minimum size: IV (16) + at least 1 block (16) + HMAC (32) = 64
            if (data.Length < IvSize + 16 + 32)
            {
                Log.Warning("[CredentialProtector] Encrypted data too short, value kept as is");
                return encryptedText;
            }

            // Extract parts
            var iv = new byte[IvSize];
            var hmacLength = 32;
            var cipherTextLength = data.Length - IvSize - hmacLength;
            var cipherText = new byte[cipherTextLength];
            var storedHmac = new byte[hmacLength];

            Buffer.BlockCopy(data, 0, iv, 0, IvSize);
            Buffer.BlockCopy(data, IvSize, cipherText, 0, cipherTextLength);
            Buffer.BlockCopy(data, IvSize + cipherTextLength, storedHmac, 0, hmacLength);

            // Verify HMAC
            byte[] computedHmac;
            using (var hmacAlg = new HMACSHA256(hmacKey))
            {
                var dataToMac = new byte[IvSize + cipherTextLength];
                Buffer.BlockCopy(iv, 0, dataToMac, 0, IvSize);
                Buffer.BlockCopy(cipherText, 0, dataToMac, IvSize, cipherTextLength);
                computedHmac = hmacAlg.ComputeHash(dataToMac);
            }

            if (!CryptographicOperations.FixedTimeEquals(storedHmac, computedHmac))
            {
                Log.Warning("[CredentialProtector] HMAC verification failed - data may have been tampered with");
                return encryptedText;
            }

            // Decrypt
            using var aes = Aes.Create();
            aes.Key = aesKey;
            aes.IV = iv;
            aes.Mode = CipherMode.CBC;
            aes.Padding = PaddingMode.PKCS7;

            using var decryptor = aes.CreateDecryptor();
            var plainBytes = decryptor.TransformFinalBlock(cipherText, 0, cipherText.Length);
            return System.Text.Encoding.UTF8.GetString(plainBytes);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "[CredentialProtector] Failed to decrypt value");
            return encryptedText;
        }
    }

    /// <summary>
    /// Protect all sensitive fields in settings before saving
    /// </summary>
    public static void ProtectSensitiveFields(AppSettings settings)
    {
        // AppSettings legacy fields
        settings.TelegramBotToken = Encrypt(settings.TelegramBotToken) ?? string.Empty;
        settings.LineNotifyAccessToken = Encrypt(settings.LineNotifyAccessToken) ?? string.Empty;
        settings.HttpApiKey = Encrypt(settings.HttpApiKey) ?? string.Empty;

        // AlertActionConfig sensitive fields
        foreach (var action in settings.AlertActions)
        {
            action.TelegramBotToken = Encrypt(action.TelegramBotToken);
            action.DiscordWebhookUrl = Encrypt(action.DiscordWebhookUrl);
            action.SmtpPassword = Encrypt(action.SmtpPassword);
            action.WebhookUrl = Encrypt(action.WebhookUrl);
        }
    }

    /// <summary>
    /// Unprotect all sensitive fields in settings after loading
    /// </summary>
    public static void UnprotectSensitiveFields(AppSettings settings)
    {
        // AppSettings legacy fields
        settings.TelegramBotToken = Decrypt(settings.TelegramBotToken) ?? string.Empty;
        settings.LineNotifyAccessToken = Decrypt(settings.LineNotifyAccessToken) ?? string.Empty;
        settings.HttpApiKey = Decrypt(settings.HttpApiKey) ?? string.Empty;

        // AlertActionConfig sensitive fields
        foreach (var action in settings.AlertActions)
        {
            action.TelegramBotToken = Decrypt(action.TelegramBotToken);
            action.DiscordWebhookUrl = Decrypt(action.DiscordWebhookUrl);
            action.SmtpPassword = Decrypt(action.SmtpPassword);
            action.WebhookUrl = Decrypt(action.WebhookUrl);
        }
    }

    /// <summary>
    /// Load existing keys. Returns null when there is no valid key file; never creates one.
    /// </summary>
    private static (byte[] aesKey, byte[] hmacKey)? LoadKeys()
    {
        lock (_keyLock)
        {
            if (_cachedAesKey != null && _cachedHmacKey != null)
                return (_cachedAesKey, _cachedHmacKey);

            var keyFilePath = GetKeyFilePath();
            if (!File.Exists(keyFilePath)) return null;

            var keyData = File.ReadAllBytes(keyFilePath);
            if (keyData.Length != KeySize + HmacKeySize)
            {
                Log.Warning("[CredentialProtector] Key file has invalid size: {Path}", keyFilePath);
                return null;
            }

            _cachedAesKey = keyData[..KeySize];
            _cachedHmacKey = keyData[KeySize..];
            Log.Debug("[CredentialProtector] Loaded encryption keys from {Path}", keyFilePath);
            return (_cachedAesKey, _cachedHmacKey);
        }
    }

    private static (byte[] aesKey, byte[] hmacKey) LoadOrCreateKeys()
    {
        lock (_keyLock)
        {
            var keyFilePath = GetKeyFilePath();

            if (LoadKeys() is var (aesKey, hmacKey))
            {
                // The key file was deleted while the app is running: write the keys in use again
                if (!File.Exists(keyFilePath))
                    WriteKeyFile(keyFilePath, [.. aesKey, .. hmacKey], overwrite: false);
                return (aesKey, hmacKey);
            }

            var replaceInvalid = File.Exists(keyFilePath);
            if (replaceInvalid)
            {
                var invalidPath = $"{keyFilePath}.invalid-{DateTime.UtcNow:yyyyMMddHHmmssfff}";
                File.Copy(keyFilePath, invalidPath);
                Log.Warning("[CredentialProtector] Invalid key file copied to {Path}, regenerating", invalidPath);
            }

            var combinedKey = RandomNumberGenerator.GetBytes(KeySize + HmacKeySize);
            try
            {
                WriteKeyFile(keyFilePath, combinedKey, replaceInvalid);
            }
            catch (IOException) when (!replaceInvalid && LoadKeys() != null)
            {
                // Another process (desktop app or CLI) created the key file first
                return LoadKeys()!.Value;
            }
            Log.Information("[CredentialProtector] Generated new encryption keys at {Path}", keyFilePath);

            // Cache only after the write: a key that exists only in memory makes unreadable data
            _cachedAesKey = combinedKey[..KeySize];
            _cachedHmacKey = combinedKey[KeySize..];
            return (_cachedAesKey, _cachedHmacKey);
        }
    }

    /// <summary>
    /// Write the key file through a temp file, so a crash never leaves a partial key
    /// </summary>
    private static void WriteKeyFile(string keyFilePath, byte[] combinedKey, bool overwrite)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(keyFilePath)!);

        var tmpPath = keyFilePath + ".tmp";
        try
        {
            using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                fs.Write(combinedKey);
                fs.Flush(flushToDisk: true);
            }

            File.Move(tmpPath, keyFilePath, overwrite);
        }
        catch
        {
            try { File.Delete(tmpPath); } catch { /* ignore */ }
            throw;
        }
    }

    private static string GetKeyFilePath()
    {
        var directory = _keyDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SendAlerts");
        return Path.Combine(directory, KeyFileName);
    }
}
