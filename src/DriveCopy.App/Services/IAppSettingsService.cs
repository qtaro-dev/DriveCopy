using DriveCopy.Core.Transfer;

namespace DriveCopy.App.Services;

public sealed record AppUiSettings(
    AppThemeMode ThemeMode = AppThemeMode.System,
    int DownloadParallelism = TransferOptions.DefaultStageParallelism,
    int UploadParallelism = TransferOptions.DefaultStageParallelism,
    int VerifyParallelism = TransferOptions.DefaultStageParallelism);

public interface IAppSettingsService
{
    AppUiSettings Load();
    void Save(AppUiSettings settings);
}
