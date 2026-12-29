using SendAlerts.Services;

namespace SendAlerts.Tests;

[Collection(GlobalStateCollection.Name)]
public sealed class CredentialProtectorTests : IDisposable
{
    private const int KeyFileSize = 64;

    private readonly TempDirectory _dir = new();
    private readonly string _keyPath;

    public CredentialProtectorTests()
    {
        _keyPath = _dir.File(".credentials.key");
        CredentialProtector.SetKeyDirectory(_dir.Path);
    }

    public void Dispose()
    {
        CredentialProtector.SetKeyDirectory(null);
        _dir.Dispose();
    }

    // Forgets the cached keys, like an app restart
    private void Restart() => CredentialProtector.SetKeyDirectory(_dir.Path);

    private static string EncryptedOf(string plainText)
    {
        var encrypted = CredentialProtector.Encrypt(plainText);
        Assert.NotNull(encrypted);
        Assert.StartsWith("ENC:", encrypted);
        return encrypted;
    }

    [Theory]
    [InlineData("a")]
    [InlineData("exactly-16-bytes")]
    [InlineData("123456:ABC-token with spaces")]
    [InlineData("密碼 パスワード 🚨")]
    public void Encrypt_ThenDecryptAfterRestart_ReturnsPlainText(string plainText)
    {
        var encrypted = EncryptedOf(plainText);
        Restart();

        Assert.Equal(plainText, CredentialProtector.Decrypt(encrypted));
    }

    [Fact]
    public void Encrypt_SameValueTwice_UsesDifferentIv()
    {
        Assert.NotEqual(EncryptedOf("secret"), EncryptedOf("secret"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("ENC:already-encrypted")]
    public void Encrypt_NothingToEncrypt_ReturnsInputWithoutCreatingKey(string? value)
    {
        Assert.Equal(value, CredentialProtector.Encrypt(value));
        Assert.False(File.Exists(_keyPath));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("plain text from an old version")]
    [InlineData("enc:lower case is not the prefix")]
    public void Decrypt_NotEncrypted_ReturnsInput(string? value)
    {
        Assert.Equal(value, CredentialProtector.Decrypt(value));
    }

    [Theory]
    [InlineData("ENC:")]
    [InlineData("ENC:not base64!")]
    [InlineData("ENC:AAAA")]
    public void Decrypt_MalformedValue_KeepsValue(string value)
    {
        EncryptedOf("creates the key file");

        Assert.Equal(value, CredentialProtector.Decrypt(value));
    }

    [Theory]
    [InlineData(0)]  // IV
    [InlineData(16)] // Cipher text
    [InlineData(63)] // HMAC
    public void Decrypt_TamperedValue_KeepsValue(int index)
    {
        var data = Convert.FromBase64String(EncryptedOf("secret")["ENC:".Length..]);
        Assert.Equal(64, data.Length);
        data[index] ^= 1;
        var tampered = "ENC:" + Convert.ToBase64String(data);

        Assert.Equal(tampered, CredentialProtector.Decrypt(tampered));
    }

    [Fact]
    public void Decrypt_KeyFileMissing_KeepsValueAndCreatesNoKey()
    {
        var encrypted = EncryptedOf("secret");
        var backup = File.ReadAllBytes(_keyPath);
        File.Delete(_keyPath);
        Restart();

        Assert.Equal(encrypted, CredentialProtector.Decrypt(encrypted));
        Assert.False(File.Exists(_keyPath));

        // Once the user restores the key file, the value is readable without a restart
        File.WriteAllBytes(_keyPath, backup);
        Assert.Equal("secret", CredentialProtector.Decrypt(encrypted));
    }

    [Fact]
    public void Decrypt_OtherKey_KeepsValue()
    {
        var encrypted = EncryptedOf("secret");
        File.Delete(_keyPath);
        Restart();
        EncryptedOf("creates another key file");

        Assert.Equal(encrypted, CredentialProtector.Decrypt(encrypted));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(65)]
    public void Decrypt_KeyFileHasWrongSize_KeepsValueAndKeyFile(int size)
    {
        var encrypted = EncryptedOf("secret");
        var invalidKey = Enumerable.Repeat((byte)7, size).ToArray();
        File.WriteAllBytes(_keyPath, invalidKey);
        Restart();

        Assert.Equal(encrypted, CredentialProtector.Decrypt(encrypted));
        Assert.Equal(invalidKey, File.ReadAllBytes(_keyPath));
        Assert.Single(Directory.GetFiles(_dir.Path));
    }

    [Fact]
    public void Encrypt_KeyFileHasWrongSize_PreservesItAndCreatesNewKey()
    {
        byte[] invalidKey = [1, 2, 3];
        File.WriteAllBytes(_keyPath, invalidKey);

        var encrypted = EncryptedOf("secret");

        var preserved = Assert.Single(Directory.GetFiles(_dir.Path, ".credentials.key.invalid-*"));
        Assert.Equal(invalidKey, File.ReadAllBytes(preserved));
        Assert.Equal(KeyFileSize, new FileInfo(_keyPath).Length);
        Restart();
        Assert.Equal("secret", CredentialProtector.Decrypt(encrypted));
    }

    [Fact]
    public void Encrypt_KeyFileDeletedWhileRunning_WritesKeyInUseAgain()
    {
        var first = EncryptedOf("first");
        File.Delete(_keyPath);

        var second = EncryptedOf("second");
        Restart();

        Assert.Equal("first", CredentialProtector.Decrypt(first));
        Assert.Equal("second", CredentialProtector.Decrypt(second));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Encrypt_KeyFileCannotBeWritten_ReturnsPlainTextUntilItCan(bool invalidKeyFileExists)
    {
        if (invalidKeyFileExists) File.WriteAllBytes(_keyPath, [1, 2, 3]);

        // A directory with the name of the temp file makes the write fail on every platform
        var obstacle = Directory.CreateDirectory(_keyPath + ".tmp");

        Assert.Equal("secret", CredentialProtector.Encrypt("secret"));
        // A key that was never written must not be used from the cache either
        Assert.Equal("secret", CredentialProtector.Encrypt("secret"));

        obstacle.Delete();
        Thread.Sleep(20); // The name of the invalid key's copy has millisecond resolution
        var encrypted = EncryptedOf("secret");
        Restart();
        Assert.Equal("secret", CredentialProtector.Decrypt(encrypted));
    }

    [Fact]
    public void Encrypt_NewKey_LeavesOnlyTheKeyFile()
    {
        EncryptedOf("secret");

        Assert.Equal(_keyPath, Assert.Single(Directory.GetFiles(_dir.Path)));
        Assert.Equal(KeyFileSize, new FileInfo(_keyPath).Length);
    }
}
