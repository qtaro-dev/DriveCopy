using DriveCopy.Core.Transfer;

namespace DriveCopy.App.Services;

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
    DateTimeOffset? LastTempFolderUpdatedAtUtc = null);

public interface IAppSettingsService
{
    AppUiSettings Load();
    void Save(AppUiSettings settings);
}
