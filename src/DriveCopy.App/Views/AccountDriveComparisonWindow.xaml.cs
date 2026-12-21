using System.Windows;
using DriveCopy.App.Resources;
using DriveCopy.App.Services;
using DriveCopy.App.ViewModels;
using DriveCopy.Core.Diagnostics;
using DriveCopy.Core.Security;

namespace DriveCopy.App.Views;

public partial class AccountDriveComparisonWindow : Window
{
    private readonly AccountDriveComparisonViewModel _viewModel;

    public AccountDriveComparisonWindow(AccountDriveComparisonViewModel viewModel, CrashLogService? crashLogger = null)
    {
        InitializeComponent();
        ThemeWindowHelper.Attach(this);
        _viewModel = viewModel;
        DataContext = viewModel;
        viewModel.RequestClose += _ => Close();
        Closed += (_, _) => _viewModel.NotifyDialogClosed();
        Loaded += async (_, _) =>
        {
            try
            {
                await _viewModel.InitializeAsync().ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                crashLogger?.WriteCrashLog("AccountDriveComparisonWindow.Loaded", ex, isTerminating: false, isUiThread: true);
                MessageBox.Show(
                    this,
                    UiStrings.Format(UiStrings.ErrorWindowLoadFormat, SecretRedactor.RedactException(ex)),
                    UiStrings.DialogErrorTitle,
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
        };
    }
}
