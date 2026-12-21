using System.Windows;
using DriveCopy.App.Services;
using DriveCopy.App.ViewModels;

namespace DriveCopy.App.Views;

public partial class UserManualWindow : Window
{
    public UserManualWindow(UserManualViewModel viewModel)
    {
        InitializeComponent();
        ThemeWindowHelper.Attach(this);
        DataContext = viewModel;
        viewModel.ScrollToSectionRequested += section =>
        {
            if (section.AnchorElement is not null)
            {
                section.AnchorElement.BringIntoView();
            }
        };
        viewModel.RequestClose += Close;
    }
}
