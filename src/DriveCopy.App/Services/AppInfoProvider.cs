using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Windows;
using DriveCopy.App.Resources;
using Microsoft.Data.Sqlite;

namespace DriveCopy.App.Services;

public sealed class AppInfoProvider : IAppInfoProvider
{
    private readonly Assembly _entryAssembly;

    public AppInfoProvider(Assembly? entryAssembly = null)
    {
        _entryAssembly = entryAssembly ?? typeof(App).Assembly;
    }

    public AppMetadataInfo GetAppInfo()
    {
        var productAttr = _entryAssembly.GetCustomAttribute<AssemblyProductAttribute>()?.Product;
        var titleAttr = _entryAssembly.GetCustomAttribute<AssemblyTitleAttribute>()?.Title;
        var appName = !string.IsNullOrWhiteSpace(productAttr)
            ? productAttr
            : !string.IsNullOrWhiteSpace(titleAttr)
                ? titleAttr
                : _entryAssembly.GetName().Name ?? nameof(DriveCopy);

        var version = ResolveVersion(_entryAssembly);

        var descAttr = _entryAssembly.GetCustomAttribute<AssemblyDescriptionAttribute>()?.Description;
        var summary = !string.IsNullOrWhiteSpace(descAttr) ? descAttr : UiStrings.AppSummaryText;

        var companyAttr = _entryAssembly.GetCustomAttribute<AssemblyCompanyAttribute>()?.Company;
        var developer = !string.IsNullOrWhiteSpace(companyAttr) ? companyAttr : UiStrings.ValueNotDefined;

        var copyrightAttr = _entryAssembly.GetCustomAttribute<AssemblyCopyrightAttribute>()?.Copyright;
        var copyright = !string.IsNullOrWhiteSpace(copyrightAttr) ? copyrightAttr : UiStrings.ValueNotDefined;

        var runtime = UiStrings.Format(
            UiStrings.AboutRuntimeFormat,
            RuntimeInformation.FrameworkDescription,
            RuntimeInformation.OSDescription.Trim(),
            RuntimeInformation.ProcessArchitecture);

        var libraries = new List<LibraryLicenseInfo>
        {
            BuildLibraryInfo("WPF (.NET Desktop)", typeof(Application).Assembly, "MIT License"),
            BuildLibraryInfo("Microsoft.Data.Sqlite", typeof(SqliteConnection).Assembly, "MIT License"),
            BuildLibraryInfo("SQLitePCLRaw / e_sqlite3", typeof(SQLitePCL.raw).Assembly, "Apache-2.0 License"),
            BuildLibraryInfo("System.Security.Cryptography.ProtectedData", typeof(ProtectedData).Assembly, "MIT License")
        };

        return new AppMetadataInfo(appName, version, summary, developer, copyright, runtime, libraries);
    }

    private static string ResolveVersion(Assembly assembly)
    {
        var infoVer = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(infoVer))
        {
            var plusIdx = infoVer.IndexOf('+', StringComparison.Ordinal);
            return plusIdx > 0 ? infoVer[..plusIdx] : infoVer;
        }

        var fileVer = assembly.GetCustomAttribute<AssemblyFileVersionAttribute>()?.Version;
        if (!string.IsNullOrWhiteSpace(fileVer))
        {
            return fileVer;
        }

        return assembly.GetName().Version?.ToString(3) ?? UiStrings.ValueNotDefined;
    }

    private static LibraryLicenseInfo BuildLibraryInfo(string displayName, Assembly assembly, string license)
    {
        var ver = ResolveVersion(assembly);
        return new LibraryLicenseInfo(displayName, ver, license);
    }
}
