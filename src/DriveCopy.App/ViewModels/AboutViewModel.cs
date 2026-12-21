using System.Collections.ObjectModel;
using System.Windows.Input;
using DriveCopy.App.Commands;
using DriveCopy.App.Resources;
using DriveCopy.App.Services;

namespace DriveCopy.App.ViewModels;

public sealed class AboutViewModel : ViewModelBase
{
    public AboutViewModel(IAppInfoProvider? appInfoProvider = null)
    {
        var provider = appInfoProvider ?? new AppInfoProvider();
        var info = provider.GetAppInfo();

        AppName = info.AppName;
        VersionDisplay = UiStrings.Format(UiStrings.AboutVersionFormat, info.Version);
        Summary = info.Summary;
        Developer = info.Developer;
        Copyright = info.Copyright;
        RuntimeDescription = info.RuntimeDescription;
        Libraries = new ObservableCollection<string>(
            info.Libraries.Select(l => UiStrings.Format(UiStrings.AboutLibraryEntryFormat, l.Name, l.Version, l.License)));

        CloseCommand = new RelayCommand(() => RequestClose?.Invoke());
    }

    public string AppName { get; }
    public string VersionDisplay { get; }
    public string Summary { get; }
    public string Developer { get; }
    public string Copyright { get; }
    public string RuntimeDescription { get; }
    public ObservableCollection<string> Libraries { get; }
    public ICommand CloseCommand { get; }

    public event Action? RequestClose;
}
