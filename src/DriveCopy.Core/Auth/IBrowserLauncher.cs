using System.Diagnostics;

namespace DriveCopy.Core.Auth;

/// <summary>
/// Launches the system browser for OAuth 2.0 user authorization.
/// </summary>
public interface IBrowserLauncher
{
    Task LaunchAsync(Uri authorizationUri, CancellationToken cancellationToken = default);
}

public sealed class SystemBrowserLauncher : IBrowserLauncher
{
    public Task LaunchAsync(Uri authorizationUri, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(authorizationUri);
        cancellationToken.ThrowIfCancellationRequested();

        var psi = new ProcessStartInfo
        {
            FileName = authorizationUri.AbsoluteUri,
            UseShellExecute = true
        };
        Process.Start(psi);
        return Task.CompletedTask;
    }
}
