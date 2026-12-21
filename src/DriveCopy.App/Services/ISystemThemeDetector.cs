namespace DriveCopy.App.Services;

public interface ISystemThemeDetector : IDisposable
{
    bool IsSystemDarkMode();
    event EventHandler? SystemThemeChanged;
}
