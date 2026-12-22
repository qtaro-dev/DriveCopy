using DriveCopy.App.ViewModels;
using DriveCopy.Core.Auth;
using DriveCopy.Core.Drive;
using DriveCopy.Core.Scanning;

namespace DriveCopy.App.Services;

public interface IDialogService
{
    void ShowError(string message);
    void ShowInfo(string message);
    void ShowWarning(string message);
    OAuthClientConfig? ShowOAuthSetupDialog(OAuthClientConfig? existingConfig);
    ResolvedFolderInfo? ShowFolderPickerDialog(IGoogleDriveClient client);
    ResolvedFolderInfo? ShowFolderPickerDialog(IGoogleDriveClient client, AccountRole role) => ShowFolderPickerDialog(client);
    ResolvedFolderInfo? ShowFolderPickerDialog(IGoogleDriveClient client, AccountRole role, string? initialFolderId) => ShowFolderPickerDialog(client, role);
    bool ShowPreStartConfirmationDialog(PreStartConfirmViewModel viewModel);
    void ShowLogViewerDialog(LogViewerViewModel viewModel);
    void ShowStructureComparisonDialog(StructureComparisonViewModel viewModel) { }
    void ShowAccountDriveComparisonDialog(AccountDriveComparisonViewModel viewModel) { }
    void ShowUserManualDialog(UserManualViewModel viewModel);
    void ShowAboutDialog(AboutViewModel viewModel);
    string? SelectLocalFolder(string? initialPath);
    string? SelectLocalFolder(string? initialPath, string? title) => SelectLocalFolder(initialPath);
    string? SelectOpenFile(string filter);
    string? SelectSaveFile(string filter, string defaultFileName);
}
