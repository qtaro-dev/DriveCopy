using System.Windows;
using DriveCopy.App.Services;
using DriveCopy.App.ViewModels;
using DriveCopy.Core.Diagnostics;

namespace DriveCopy.App;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;
    private readonly CrashLogService? _crashLogger;

    public MainWindow(MainViewModel viewModel, bool autoInitialize = true, CrashLogService? crashLogger = null)
    {
        InitializeComponent();
        ThemeWindowHelper.Attach(this);
        _viewModel = viewModel;
        _crashLogger = crashLogger;
        DataContext = viewModel;

        if (autoInitialize)
        {
            Loaded += async (_, _) =>
            {
                try
                {
                    await _viewModel.InitializeAsync().ConfigureAwait(true);
                }
                catch (Exception ex)
                {
                    _crashLogger?.WriteCrashLog("MainWindow.Loaded", ex, isTerminating: false, isUiThread: true);
                    _viewModel.ReportWindowLoadFailure(ex);
                }
            };
        }
    }
}
