namespace DriveCopy.App.Services;

public interface IThemeService : IDisposable
{
    AppThemeMode CurrentMode { get; }
    bool IsDarkMode { get; }
    event EventHandler? ThemeChanged;
    void Initialize();
    void SetThemeMode(AppThemeMode mode);
    void ApplyTransientOverride(AppThemeMode mode);
}
