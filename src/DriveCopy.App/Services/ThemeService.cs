using System.Windows;

namespace DriveCopy.App.Services;

public sealed class ThemeService : IThemeService
{
    private const string LightPaletteUri = "pack://application:,,,/DriveCopy;component/Themes/LightPalette.xaml";
    private const string DarkPaletteUri = "pack://application:,,,/DriveCopy;component/Themes/DarkPalette.xaml";

    private readonly IAppSettingsService _settingsService;
    private readonly ISystemThemeDetector _systemThemeDetector;
    private readonly bool _applyToWpfApplication;
    private bool _disposed;

    public ThemeService()
        : this(new AppSettingsService(), new WindowsSystemThemeDetector(), applyToWpfApplication: true)
    {
    }

    public ThemeService(IAppSettingsService settingsService, ISystemThemeDetector systemThemeDetector)
        : this(settingsService, systemThemeDetector, applyToWpfApplication: true)
    {
    }

    internal ThemeService(IAppSettingsService settingsService, ISystemThemeDetector systemThemeDetector, bool applyToWpfApplication)
    {
        _settingsService = settingsService ?? throw new ArgumentNullException(nameof(settingsService));
        _systemThemeDetector = systemThemeDetector ?? throw new ArgumentNullException(nameof(systemThemeDetector));
        _applyToWpfApplication = applyToWpfApplication;
        _systemThemeDetector.SystemThemeChanged += OnSystemThemeChanged;
        if (_applyToWpfApplication)
        {
            ThemeWindowHelper.CurrentIsDarkProvider = () => IsDarkMode;
        }
    }

    public AppThemeMode CurrentMode { get; private set; } = AppThemeMode.System;
    public bool IsDarkMode { get; private set; }

    public event EventHandler? ThemeChanged;

    public void Initialize()
    {
        var settings = _settingsService.Load();
        ApplyMode(settings.ThemeMode);
    }

    public void SetThemeMode(AppThemeMode mode)
    {
        var current = _settingsService.Load();
        _settingsService.Save(current with { ThemeMode = mode });
        ApplyMode(mode);
    }

    public void ApplyTransientOverride(AppThemeMode mode)
    {
        ApplyMode(mode);
    }

    private void OnSystemThemeChanged(object? sender, EventArgs e)
    {
        if (CurrentMode != AppThemeMode.System)
        {
            return;
        }

        var dispatcher = _applyToWpfApplication ? Application.Current?.Dispatcher : null;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            _ = dispatcher.BeginInvoke(() =>
            {
                if (CurrentMode == AppThemeMode.System)
                {
                    ApplyMode(AppThemeMode.System);
                }
            });
            return;
        }

        ApplyMode(AppThemeMode.System);
    }

    private void ApplyMode(AppThemeMode mode)
    {
        CurrentMode = mode;
        IsDarkMode = mode switch
        {
            AppThemeMode.Dark => true,
            AppThemeMode.Light => false,
            _ => _systemThemeDetector.IsSystemDarkMode()
        };

        if (_applyToWpfApplication)
        {
            ApplyResourcesAndWindows(IsDarkMode);
        }
        ThemeChanged?.Invoke(this, EventArgs.Empty);
    }

    private static void ApplyResourcesAndWindows(bool isDark)
    {
        var app = Application.Current;
        if (app is null || app.Dispatcher.HasShutdownStarted || app.Dispatcher.HasShutdownFinished)
        {
            return;
        }

        if (!app.Dispatcher.CheckAccess())
        {
            app.Dispatcher.Invoke(() => ApplyResourcesAndWindowsOnDispatcher(app, isDark));
            return;
        }

        ApplyResourcesAndWindowsOnDispatcher(app, isDark);
    }

    private static void ApplyResourcesAndWindowsOnDispatcher(Application app, bool isDark)
    {
        var targetUriString = isDark ? DarkPaletteUri : LightPaletteUri;
        var targetUri = new Uri(targetUriString, UriKind.Absolute);
        var dictionaries = app.Resources.MergedDictionaries;

        var existingIndex = -1;
        for (var i = 0; i < dictionaries.Count; i++)
        {
            var src = dictionaries[i].Source?.OriginalString;
            if (!string.IsNullOrWhiteSpace(src) &&
                (src.EndsWith("LightPalette.xaml", StringComparison.OrdinalIgnoreCase) ||
                 src.EndsWith("DarkPalette.xaml", StringComparison.OrdinalIgnoreCase)))
            {
                existingIndex = i;
                break;
            }
        }

        var newDict = new ResourceDictionary { Source = targetUri };
        if (existingIndex >= 0)
        {
            dictionaries[existingIndex] = newDict;
        }
        else
        {
            dictionaries.Insert(0, newDict);
        }

        foreach (Window win in app.Windows)
        {
            ThemeWindowHelper.ApplyTitleBarTheme(win, isDark);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _systemThemeDetector.SystemThemeChanged -= OnSystemThemeChanged;
        _systemThemeDetector.Dispose();
    }
}
