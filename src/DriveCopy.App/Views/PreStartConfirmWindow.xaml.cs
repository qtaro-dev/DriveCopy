using System.Windows;
using DriveCopy.App.Services;
using DriveCopy.App.ViewModels;

namespace DriveCopy.App.Views;

public partial class PreStartConfirmWindow : Window
{
    public PreStartConfirmWindow(PreStartConfirmViewModel viewModel)
    {
        InitializeComponent();
        ThemeWindowHelper.Attach(this);
        DataContext = viewModel;
        viewModel.RequestClose += ok =>
        {
            DialogResult = ok;
            Close();
        };
    }
}
