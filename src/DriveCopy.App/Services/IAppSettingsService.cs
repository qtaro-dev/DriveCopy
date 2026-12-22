using DriveCopy.Core.Transfer;

namespace DriveCopy.App.Services;

public enum TransferBackendMode
{
    LocalFolder = 0,
    GoogleDriveOAuth = 1
}

public sealed record AppUiSettings(
    AppThemeMode ThemeMode = AppThemeMode.System,
    int DownloadParallelism = TransferOptions.DefaultStageParallelism,
    int UploadParallelism = TransferOptions.DefaultStageParallelism,
    int VerifyParallelism = TransferOptions.DefaultStageParallelism,
    string? LastSourceFolderId = null,
    string? LastSourceFolderName = null,
    string? LastSourceFolderPath = null,
    string? LastSourceAccountEmail = null,
    string? LastDestFolderId = null,
    string? LastDestFolderName = null,
    string? LastDestFolderPath = null,
    string? LastDestAccountEmail = null,
    DateTimeOffset? LastFolderUpdatedAtUtc = null,
    string? LastTempFolderPath = null,
    DateTimeOffset? LastTempFolderUpdatedAtUtc = null,
    TransferBackendMode BackendMode = TransferBackendMode.LocalFolder,
    string? LastLocalSourceFolderPath = null,
    string? LastLocalDestFolderPath = null,
    bool HasExplicitBackendModePreference = false,
    string? LastLocalSourceMountPath = null,
    string? LastLocalDestMountPath = null);

public interface IAppSettingsService
{
    AppUiSettings Load();
    void Save(AppUiSettings settings);
}
