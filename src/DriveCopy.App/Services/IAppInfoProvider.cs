namespace DriveCopy.App.Services;

public sealed record LibraryLicenseInfo(string Name, string Version, string License);

public sealed record AppMetadataInfo(
    string AppName,
    string Version,
    string Summary,
    string Developer,
    string Copyright,
    string RuntimeDescription,
    IReadOnlyList<LibraryLicenseInfo> Libraries);

public interface IAppInfoProvider
{
    AppMetadataInfo GetAppInfo();
}
