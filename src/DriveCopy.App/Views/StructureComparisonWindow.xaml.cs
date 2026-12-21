using System.Windows;
using DriveCopy.App.Services;
using DriveCopy.App.ViewModels;

namespace DriveCopy.App.Views;

public partial class StructureComparisonWindow : Window
{
    public StructureComparisonWindow(StructureComparisonViewModel viewModel)
    {
        InitializeComponent();
        ThemeWindowHelper.Attach(this);
        DataContext = viewModel;
        viewModel.RequestClose += result =>
        {
            DialogResult = result;
            Close();
        };
    }
}
