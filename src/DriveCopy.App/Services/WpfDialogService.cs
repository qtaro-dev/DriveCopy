using System.IO;
using System.Windows;
using DriveCopy.App.Resources;
using DriveCopy.App.ViewModels;
using DriveCopy.App.Views;
using DriveCopy.Core.Auth;
using DriveCopy.Core.Drive;
using DriveCopy.Core.Scanning;
using Microsoft.Win32;

namespace DriveCopy.App.Services;

public sealed class WpfDialogService : IDialogService
{
    public void ShowError(string message) =>
        ShowMessageDialog(UiStrings.DialogErrorTitle, message, MessageDialogSeverity.Error);

    public void ShowInfo(string message) =>
        ShowMessageDialog(UiStrings.DialogInfoTitle, message, MessageDialogSeverity.Info);

    public void ShowWarning(string message) =>
        ShowMessageDialog(UiStrings.DialogWarningTitle, message, MessageDialogSeverity.Warning);

    private static void ShowMessageDialog(string title, string message, MessageDialogSeverity severity)
    {
        var vm = new MessageDialogViewModel(title, message, severity);
        var win = new MessageDialogWindow(vm)
        {
            Owner = GetActiveOwner()
        };
        win.ShowDialog();
    }

    public OAuthClientConfig? ShowOAuthSetupDialog(OAuthClientConfig? existingConfig)
    {
        var vm = new OAuthSetupViewModel(this, existingConfig);
        var win = new OAuthSetupWindow(vm)
        {
            Owner = GetActiveOwner()
        };
        return win.ShowDialog() == true ? vm.ResultConfig : null;
    }

    public ResolvedFolderInfo? ShowFolderPickerDialog(IGoogleDriveClient client) =>
        ShowFolderPickerDialog(client, AccountRole.Destination);

    public ResolvedFolderInfo? ShowFolderPickerDialog(IGoogleDriveClient client, AccountRole role) =>
        ShowFolderPickerDialog(client, role, initialFolderId: null);

    public ResolvedFolderInfo? ShowFolderPickerDialog(IGoogleDriveClient client, AccountRole role, string? initialFolderId)
    {
        var vm = new FolderPickerViewModel(client, role, dialogService: this, initialFolderId: initialFolderId);
        var win = new FolderPickerWindow(vm)
        {
            Owner = GetActiveOwner()
        };
        return win.ShowDialog() == true ? vm.SelectedResolvedFolder : null;
    }

    public bool ShowPreStartConfirmationDialog(PreStartConfirmViewModel viewModel)
    {
        var win = new PreStartConfirmWindow(viewModel)
        {
            Owner = GetActiveOwner()
        };
        return win.ShowDialog() == true;
    }

    public void ShowLogViewerDialog(LogViewerViewModel viewModel)
    {
        var win = new LogViewerWindow(viewModel)
        {
            Owner = GetActiveOwner()
        };
        win.ShowDialog();
    }

    public void ShowStructureComparisonDialog(StructureComparisonViewModel viewModel)
    {
        var win = new StructureComparisonWindow(viewModel)
        {
            Owner = GetActiveOwner()
        };
        win.ShowDialog();
    }

    public void ShowAccountDriveComparisonDialog(AccountDriveComparisonViewModel viewModel)
    {
        var win = new AccountDriveComparisonWindow(viewModel)
        {
            Owner = GetActiveOwner()
        };
        win.ShowDialog();
    }

    public void ShowUserManualDialog(UserManualViewModel viewModel)
    {
        var win = new UserManualWindow(viewModel)
        {
            Owner = GetActiveOwner()
        };
        win.ShowDialog();
    }

    public void ShowAboutDialog(AboutViewModel viewModel)
    {
        var win = new AboutWindow(viewModel)
        {
            Owner = GetActiveOwner()
        };
        win.ShowDialog();
    }

    public string? SelectLocalFolder(string? initialPath) =>
        SelectLocalFolder(initialPath, title: null);

    public string? SelectLocalFolder(string? initialPath, string? title)
    {
        var dialog = new OpenFolderDialog
        {
            Title = string.IsNullOrWhiteSpace(title) ? UiStrings.DialogSelectTempFolderTitle : title,
            InitialDirectory = !string.IsNullOrWhiteSpace(initialPath) && Directory.Exists(initialPath)
                ? initialPath
                : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
        };

        return dialog.ShowDialog(GetActiveOwner()) == true ? dialog.FolderName : null;
    }

    public string? SelectOpenFile(string filter)
    {
        var dialog = new OpenFileDialog
        {
            Filter = filter
        };

        return dialog.ShowDialog(GetActiveOwner()) == true ? dialog.FileName : null;
    }

    public string? SelectSaveFile(string filter, string defaultFileName)
    {
        var dialog = new SaveFileDialog
        {
            Filter = filter,
            FileName = defaultFileName
        };

        return dialog.ShowDialog(GetActiveOwner()) == true ? dialog.FileName : null;
    }

    private static Window? GetActiveOwner() =>
        Application.Current?.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive)
        ?? Application.Current?.MainWindow;
}
