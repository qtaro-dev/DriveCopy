namespace DriveCopy.Core.Security;

/// <summary>
/// Exception thrown when DPAPI protection or unprotection fails.
/// DriveCopy strictly fails closed and never falls back to plaintext storage.
/// </summary>
public sealed class SecretProtectionException : Exception
{
    public SecretProtectionException(string message) : base(message)
    {
    }

    public SecretProtectionException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
