using System.Windows;
using DriveCopy.App.Resources;
using DriveCopy.App.Services;
using DriveCopy.App.ViewModels;
using DriveCopy.Core.Diagnostics;
using DriveCopy.Core.Security;

namespace DriveCopy.App.Views;

public partial class LogViewerWindow : Window
{
    public LogViewerWindow(LogViewerViewModel viewModel, CrashLogService? crashLogger = null)
    {
        InitializeComponent();
        ThemeWindowHelper.Attach(this);
        DataContext = viewModel;
        viewModel.RequestClose += _ => Close();
        Loaded += async (_, _) =>
        {
            try
            {
                await viewModel.RefreshAsync().ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                crashLogger?.WriteCrashLog("LogViewerWindow.Loaded", ex, isTerminating: false, isUiThread: true);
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
