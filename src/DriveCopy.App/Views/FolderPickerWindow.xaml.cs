using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using DriveCopy.App.Resources;
using DriveCopy.App.Services;
using DriveCopy.App.ViewModels;
using DriveCopy.Core.Diagnostics;
using DriveCopy.Core.Drive;
using DriveCopy.Core.Security;

namespace DriveCopy.App.Views;

public partial class FolderPickerWindow : Window
{
    private readonly FolderPickerViewModel _viewModel;

    public FolderPickerWindow(FolderPickerViewModel viewModel, CrashLogService? crashLogger = null)
    {
        InitializeComponent();
        ThemeWindowHelper.Attach(this);
        _viewModel = viewModel;
        DataContext = viewModel;
        viewModel.RequestClose += ok =>
        {
            try
            {
                DialogResult = ok;
            }
            catch (InvalidOperationException)
            {
                // Non-modal test host window
            }

            Close();
        };
        Closed += (_, _) => _viewModel.NotifyDialogClosed();
        Loaded += async (_, _) =>
        {
            try
            {
                await _viewModel.InitializeAsync().ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                crashLogger?.WriteCrashLog("FolderPickerWindow.Loaded", ex, isTerminating: false, isUiThread: true);
                MessageBox.Show(
                    this,
                    UiStrings.Format(UiStrings.ErrorWindowLoadFormat, SecretRedactor.RedactException(ex)),
                    UiStrings.DialogErrorTitle,
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
        };
    }

    private void FoldersListBox_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject source)
        {
            return;
        }

        var visualSource = FindVisualAncestor(source);
        if (visualSource is null)
        {
            return;
        }

        if (ItemsControl.ContainerFromElement(FoldersListBox, visualSource) is ListBoxItem item &&
            item.DataContext is DriveFileMetadata folder &&
            _viewModel.OpenChildCommand.CanExecute(folder))
        {
            _viewModel.OpenChildCommand.Execute(folder);
            e.Handled = true;
        }
    }

    private void FoldersListBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
        {
            return;
        }

        if (_viewModel.SelectedChildFolder is { } folder &&
            _viewModel.OpenChildCommand.CanExecute(folder))
        {
            _viewModel.OpenChildCommand.Execute(folder);
            e.Handled = true;
        }
    }

    private static DependencyObject? FindVisualAncestor(DependencyObject current)
    {
        var node = current;
        while (node is not null && node is not Visual && node is not Visual3D)
        {
            node = LogicalTreeHelper.GetParent(node);
        }

        return node;
    }
}
