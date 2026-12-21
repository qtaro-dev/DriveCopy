namespace DriveCopy.Core.Security;

/// <summary>
/// Abstraction for encrypted storage of sensitive credentials, tokens, and upload session URIs.
/// </summary>
public interface ISecretStore
{
    Task SaveSecretAsync(string key, string secretJson, CancellationToken cancellationToken = default);
    Task<string?> LoadSecretAsync(string key, CancellationToken cancellationToken = default);
    Task DeleteSecretAsync(string key, CancellationToken cancellationToken = default);
    Task<bool> ExistsAsync(string key, CancellationToken cancellationToken = default);
}
