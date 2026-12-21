using System.Globalization;

namespace DriveCopy.App.Services;

public static class ByteSizeFormatter
{
    private static readonly string[] s_units = ["B", "KB", "MB", "GB", "TB"];

    public static string FormatDecimal(long bytes)
    {
        if (bytes < 0)
        {
            return "-";
        }

        double value = bytes;
        var unitIdx = 0;
        while (value >= 1000.0 && unitIdx < s_units.Length - 1)
        {
            value /= 1000.0;
            unitIdx++;
        }

        return unitIdx == 0
            ? string.Format(CultureInfo.CurrentUICulture, "{0:N0} {1}", bytes, s_units[0])
            : string.Format(CultureInfo.CurrentUICulture, "{0:F2} {1}", value, s_units[unitIdx]);
    }

    public static string FormatDuration(TimeSpan duration)
    {
        if (duration.TotalHours >= 1)
        {
            return string.Format(CultureInfo.InvariantCulture, "{0:D2}:{1:D2}:{2:D2}", (int)duration.TotalHours, duration.Minutes, duration.Seconds);
        }

        return string.Format(CultureInfo.InvariantCulture, "{0:D2}:{1:D2}", duration.Minutes, duration.Seconds);
    }

    public static string FormatDurationMs(double? durationMs)
    {
        if (!durationMs.HasValue || durationMs.Value < 0)
        {
            return "-";
        }

        if (durationMs.Value < 1000.0)
        {
            return string.Format(CultureInfo.InvariantCulture, "{0:F0} ms", durationMs.Value);
        }

        return string.Format(CultureInfo.InvariantCulture, "{0:F2} s", durationMs.Value / 1000.0);
    }
}
