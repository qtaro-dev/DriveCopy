using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;

namespace DriveCopy.App.Services;

public static class ThemeWindowHelper
{
    private const int DwmwaUseImmutableDarkMode = 20;
    private const int DwmwaUseImmutableDarkModeBefore20H1 = 19;

    public static Func<bool>? CurrentIsDarkProvider { get; set; }

    public static void Attach(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);

        window.SetResourceReference(Control.BackgroundProperty, "AppBackgroundBrush");
        window.SetResourceReference(Control.ForegroundProperty, "PrimaryTextBrush");

        void ApplyCurrent()
        {
            var isDark = CurrentIsDarkProvider?.Invoke() ?? false;
            ApplyTitleBarTheme(window, isDark);
        }

        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd != IntPtr.Zero)
        {
            ApplyCurrent();
        }
        else
        {
            window.SourceInitialized += (_, _) => ApplyCurrent();
        }
    }

    public static void ApplyTitleBarTheme(Window window, bool isDarkMode)
    {
        ArgumentNullException.ThrowIfNull(window);

        try
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero)
            {
                return;
            }

            var useDark = isDarkMode ? 1 : 0;
            var hr = DwmSetWindowAttribute(hwnd, DwmwaUseImmutableDarkMode, ref useDark, sizeof(int));
            if (hr != 0)
            {
                _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmutableDarkModeBefore20H1, ref useDark, sizeof(int));
            }
        }
        catch
        {
            // Ignore on unsupported older Windows builds
        }
    }

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(
        IntPtr hwnd,
        int attr,
        ref int attrValue,
        int attrSize);
}
