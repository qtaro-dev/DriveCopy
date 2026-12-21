using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using DriveCopy.Core.Transfer;

namespace DriveCopy.App.Services;

public sealed class AppSettingsService : IAppSettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string _settingsFilePath;

    public AppSettingsService(string? settingsFilePath = null)
    {
        if (!string.IsNullOrWhiteSpace(settingsFilePath))
        {
            _settingsFilePath = settingsFilePath;
        }
        else
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            _settingsFilePath = Path.Combine(appData, "DriveCopy", "ui-settings.json");
        }
    }

    public AppUiSettings Load()
    {
        try
        {
            if (!File.Exists(_settingsFilePath))
            {
                return new AppUiSettings(AppThemeMode.System);
            }

            var json = File.ReadAllText(_settingsFilePath, Encoding.UTF8);
            var parsed = JsonSerializer.Deserialize<AppUiSettings>(json, JsonOptions);
            if (parsed is null)
            {
                return new AppUiSettings();
            }

            return parsed with
            {
                DownloadParallelism = NormalizeParallelism(parsed.DownloadParallelism),
                UploadParallelism = NormalizeParallelism(parsed.UploadParallelism),
                VerifyParallelism = NormalizeParallelism(parsed.VerifyParallelism)
            };
        }
        catch
        {
            return new AppUiSettings();
        }
    }

    private static int NormalizeParallelism(int value) =>
        value <= 0
            ? TransferOptions.DefaultStageParallelism
            : Math.Clamp(value, TransferOptions.MinParallelism, TransferOptions.MaxAllowedStageParallelism);

    public void Save(AppUiSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var dir = Path.GetDirectoryName(_settingsFilePath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var tempPath = $"{_settingsFilePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            var json = JsonSerializer.Serialize(settings, JsonOptions);
            File.WriteAllText(tempPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tempPath, _settingsFilePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { }
            }
        }
    }
}

public sealed class InMemoryAppSettingsService : IAppSettingsService
{
    private AppUiSettings _settings;

    public InMemoryAppSettingsService(AppUiSettings? initialSettings = null)
    {
        _settings = initialSettings ?? new AppUiSettings();
    }

    public AppUiSettings Load() => _settings;

    public void Save(AppUiSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _settings = settings;
    }
}
