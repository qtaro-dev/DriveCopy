using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using DriveCopy.Core.Resources;

namespace DriveCopy.Core.Security;

/// <summary>
/// Stores secrets encrypted with Windows DPAPI (DataProtectionScope.CurrentUser).
/// Fails closed with <see cref="SecretProtectionException"/> if DPAPI fails; never writes plaintext.
/// </summary>
public sealed partial class DpapiSecretStore : ISecretStore
{
    private static readonly byte[] s_entropy = "DriveCopy.DPAPI.v1"u8.ToArray();

    private readonly string _directoryPath;
    private readonly Func<byte[], byte[]?, DataProtectionScope, byte[]> _protectFunc;
    private readonly Func<byte[], byte[]?, DataProtectionScope, byte[]> _unprotectFunc;
    private readonly SemaphoreSlim _ioLock = new(1, 1);

    public DpapiSecretStore(string? directoryPath = null)
        : this(
            directoryPath ?? GetDefaultDirectory(),
            ProtectedData.Protect,
            ProtectedData.Unprotect)
    {
    }

    internal DpapiSecretStore(
        string directoryPath,
        Func<byte[], byte[]?, DataProtectionScope, byte[]> protectFunc,
        Func<byte[], byte[]?, DataProtectionScope, byte[]> unprotectFunc)
    {
        if (string.IsNullOrWhiteSpace(directoryPath))
        {
            throw new ArgumentException("Directory path must not be empty.", nameof(directoryPath));
        }

        _directoryPath = Path.GetFullPath(directoryPath);
        _protectFunc = protectFunc ?? throw new ArgumentNullException(nameof(protectFunc));
        _unprotectFunc = unprotectFunc ?? throw new ArgumentNullException(nameof(unprotectFunc));
    }

    public string DirectoryPath => _directoryPath;

    public static string GetDefaultDirectory()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "DriveCopy", "secrets");
    }

    public async Task SaveSecretAsync(string key, string secretJson, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(secretJson);
        var filePath = GetValidatedFilePath(key);

        byte[] plaintextBytes = Encoding.UTF8.GetBytes(secretJson);
        byte[]? protectedBytes = null;

        try
        {
            try
            {
                protectedBytes = _protectFunc(plaintextBytes, s_entropy, DataProtectionScope.CurrentUser);
                if (protectedBytes is null || protectedBytes.Length == 0)
                {
                    throw new SecretProtectionException(CoreStrings.SecretProtectionFailed);
                }
            }
            catch (SecretProtectionException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new SecretProtectionException(CoreStrings.SecretProtectionFailed, ex);
            }

            await _ioLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                Directory.CreateDirectory(_directoryPath);
                var tempPath = $"{filePath}.tmp.{Guid.NewGuid():N}";
                try
                {
                    await using (var fs = new FileStream(
                        tempPath,
                        FileMode.CreateNew,
                        FileAccess.Write,
                        FileShare.None,
                        bufferSize: 4096,
                        useAsync: true))
                    {
                        await fs.WriteAsync(protectedBytes, cancellationToken).ConfigureAwait(false);
                        await fs.FlushAsync(cancellationToken).ConfigureAwait(false);
                    }

                    File.Move(tempPath, filePath, overwrite: true);
                }
                finally
                {
                    if (File.Exists(tempPath))
                    {
                        try { File.Delete(tempPath); } catch { /* Best-effort temp cleanup */ }
                    }
                }
            }
            finally
            {
                _ioLock.Release();
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintextBytes);
            if (protectedBytes is not null)
            {
                CryptographicOperations.ZeroMemory(protectedBytes);
            }
        }
    }

    public async Task<string?> LoadSecretAsync(string key, CancellationToken cancellationToken = default)
    {
        var filePath = GetValidatedFilePath(key);

        byte[]? protectedBytes = null;
        byte[]? plaintextBytes = null;

        await _ioLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!File.Exists(filePath))
            {
                return null;
            }

            protectedBytes = await File.ReadAllBytesAsync(filePath, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _ioLock.Release();
        }

        try
        {
            plaintextBytes = _unprotectFunc(protectedBytes, s_entropy, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(plaintextBytes);
        }
        catch (SecretProtectionException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new SecretProtectionException(CoreStrings.SecretUnprotectionFailed, ex);
        }
        finally
        {
            if (protectedBytes is not null)
            {
                CryptographicOperations.ZeroMemory(protectedBytes);
            }

            if (plaintextBytes is not null)
            {
                CryptographicOperations.ZeroMemory(plaintextBytes);
            }
        }
    }

    public async Task DeleteSecretAsync(string key, CancellationToken cancellationToken = default)
    {
        var filePath = GetValidatedFilePath(key);

        await _ioLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (File.Exists(filePath))
            {
                File.Delete(filePath);
            }
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task<bool> ExistsAsync(string key, CancellationToken cancellationToken = default)
    {
        var filePath = GetValidatedFilePath(key);

        await _ioLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return File.Exists(filePath);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    private string GetValidatedFilePath(string key)
    {
        if (string.IsNullOrWhiteSpace(key) || !ValidKeyRegex().IsMatch(key) || key.Contains("..", StringComparison.Ordinal))
        {
            throw new ArgumentException(CoreStrings.SecretInvalidKey, nameof(key));
        }

        var fullPath = Path.GetFullPath(Path.Combine(_directoryPath, $"{key}.dpapi"));
        if (!fullPath.StartsWith(_directoryPath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(CoreStrings.SecretInvalidKey, nameof(key));
        }

        return fullPath;
    }

    [GeneratedRegex("^[A-Za-z0-9_.-]{1,128}$")]
    private static partial Regex ValidKeyRegex();
}
