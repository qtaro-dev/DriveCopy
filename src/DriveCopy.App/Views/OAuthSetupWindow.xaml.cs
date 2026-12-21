using System.Windows;
using DriveCopy.App.Services;
using DriveCopy.App.ViewModels;

namespace DriveCopy.App.Views;

public partial class OAuthSetupWindow : Window
{
    public OAuthSetupWindow(OAuthSetupViewModel viewModel)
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
