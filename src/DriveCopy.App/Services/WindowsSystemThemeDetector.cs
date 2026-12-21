using Microsoft.Win32;

namespace DriveCopy.App.Services;

public sealed class WindowsSystemThemeDetector : ISystemThemeDetector
{
    private const string PersonalizeSubKey = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    private const string AppsUseLightThemeValue = "AppsUseLightTheme";
    private bool _disposed;

    public WindowsSystemThemeDetector()
    {
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
    }

    public event EventHandler? SystemThemeChanged;

    public bool IsSystemDarkMode()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(PersonalizeSubKey, writable: false);
            var raw = key?.GetValue(AppsUseLightThemeValue);
            if (raw is int intValue)
            {
                return intValue == 0;
            }
        }
        catch
        {
            // Default to light mode if registry access fails
        }

        return false;
    }

    private void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category is UserPreferenceCategory.General or UserPreferenceCategory.VisualStyle)
        {
            SystemThemeChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
    }
}
