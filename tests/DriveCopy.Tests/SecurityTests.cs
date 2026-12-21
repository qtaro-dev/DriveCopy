using System.Security.Cryptography;
using System.Text;
using DriveCopy.Core.Security;
using Xunit;

namespace DriveCopy.Tests;

public sealed class SecurityTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "DriveCopyTests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task DpapiSecretStore_EncryptsAndDecrypts_WithoutPlaintextOnDisk()
    {
        var store = new DpapiSecretStore(_tempDir);
        const string secretPayload = """{"access_token":"ya29.super-secret-token","refresh_token":"1//super-refresh"}""";

        await store.SaveSecretAsync("oauth_token_source", secretPayload);

        Assert.True(await store.ExistsAsync("oauth_token_source"));
        var loaded = await store.LoadSecretAsync("oauth_token_source");
        Assert.Equal(secretPayload, loaded);

        var files = Directory.GetFiles(_tempDir);
        Assert.Single(files);
        var rawBytes = await File.ReadAllBytesAsync(files[0]);
        var rawText = Encoding.UTF8.GetString(rawBytes);

        Assert.DoesNotContain("ya29.super-secret-token", rawText, StringComparison.Ordinal);
        Assert.DoesNotContain("1//super-refresh", rawText, StringComparison.Ordinal);
        Assert.DoesNotContain("access_token", rawText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DpapiSecretStore_WhenProtectFails_ThrowsSecretProtectionException_AndWritesNoPlaintextFile()
    {
        var store = new DpapiSecretStore(
            _tempDir,
            (_, _, _) => throw new CryptographicException("Simulated DPAPI failure"),
            ProtectedData.Unprotect);

        await Assert.ThrowsAsync<SecretProtectionException>(() =>
            store.SaveSecretAsync("oauth_token_source", """{"access_token":"plain-leak"}"""));

        Assert.False(await store.ExistsAsync("oauth_token_source"));
        if (Directory.Exists(_tempDir))
        {
            Assert.Empty(Directory.GetFiles(_tempDir));
        }
    }

    [Fact]
    public async Task DpapiSecretStore_WhenUnprotectFails_ThrowsSecretProtectionException()
    {
        var workingStore = new DpapiSecretStore(_tempDir);
        await workingStore.SaveSecretAsync("test_key", "secret-value");

        var failingReadStore = new DpapiSecretStore(
            _tempDir,
            ProtectedData.Protect,
            (_, _, _) => throw new CryptographicException("Simulated DPAPI unprotect failure"));

        await Assert.ThrowsAsync<SecretProtectionException>(() => failingReadStore.LoadSecretAsync("test_key"));
    }

    [Theory]
    [InlineData("../escape")]
    [InlineData("sub/dir")]
    [InlineData("..\\escape")]
    [InlineData("")]
    public async Task DpapiSecretStore_InvalidKey_ThrowsArgumentException(string invalidKey)
    {
        var store = new DpapiSecretStore(_tempDir);
        await Assert.ThrowsAsync<ArgumentException>(() => store.SaveSecretAsync(invalidKey, "x"));
    }

    [Fact]
    public void SecretRedactor_RedactsTokensSecretsAuthCodesAndUploadSessionUris()
    {
        var input =
            "Auth header Bearer ya29.a0AfH6SMBxSecretToken failed; " +
            "json={\"access_token\":\"ya29.abc\",\"refresh_token\":\"1//xyz\",\"client_secret\":\"GOCSPX-secret\"}; " +
            "callback=/callback?code=4/0AeaYSHA_secret&state=ok; " +
            "session=https://www.googleapis.com/upload/drive/v3/files?uploadType=resumable&upload_id=ABg5-Ux12345";

        var redacted = SecretRedactor.Redact(input);

        Assert.DoesNotContain("ya29.a0AfH6SMBxSecretToken", redacted);
        Assert.DoesNotContain("ya29.abc", redacted);
        Assert.DoesNotContain("1//xyz", redacted);
        Assert.DoesNotContain("GOCSPX-secret", redacted);
        Assert.DoesNotContain("4/0AeaYSHA_secret", redacted);
        Assert.DoesNotContain("ABg5-Ux12345", redacted);
        Assert.DoesNotContain("/upload/drive/v3/files", redacted);
        Assert.Contains("Bearer [REDACTED]", redacted);
        Assert.Contains("[REDACTED_UPLOAD_URI]", redacted);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }
}
