using System.Windows;
using DriveCopy.App.Services;
using DriveCopy.App.ViewModels;

namespace DriveCopy.App.Views;

public partial class MessageDialogWindow : Window
{
    public MessageDialogWindow(MessageDialogViewModel viewModel)
    {
        InitializeComponent();
        ThemeWindowHelper.Attach(this);
        DataContext = viewModel;
        viewModel.RequestClose += Close;
    }
}
