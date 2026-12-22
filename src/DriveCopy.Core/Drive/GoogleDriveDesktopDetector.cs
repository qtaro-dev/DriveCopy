using System.Diagnostics;
using System.Runtime.InteropServices;
using DriveCopy.Core.Resources;

namespace DriveCopy.Core.Drive;

public sealed record MountedGoogleDriveInfo(
    string Id,
    string DriveRoot,
    string MyDriveRootPath,
    string VolumeLabel,
    string DisplayName,
    bool IsCustomFolder = false,
    bool IsUnselected = false)
{
    public override string ToString() => DisplayName;

    public static MountedGoogleDriveInfo CreateUnselected(string displayName) =>
        new(string.Empty, string.Empty, string.Empty, string.Empty, displayName, IsCustomFolder: false, IsUnselected: true);
}

public interface IGoogleDriveDesktopDetector
{
    bool IsGoogleDriveDesktopInstalled(out string? executablePath);
    IReadOnlyList<MountedGoogleDriveInfo> DetectMountedGoogleDrives();
    bool TryLaunchGoogleDriveDesktop();
}

/// <summary>
/// Detects Google Drive for desktop ("Drive File Stream") installation and mounted drives
/// strictly via documented Windows file-system and DriveInfo APIs (never accesses DriveFS internal DBs/tokens).
/// </summary>
public sealed class GoogleDriveDesktopDetector : IGoogleDriveDesktopDetector
{
    private const string DriveFileStreamRelativePath = @"Google\Drive File Stream";
    private const string ExecutableName = "GoogleDriveFS.exe";

    public bool IsGoogleDriveDesktopInstalled(out string? executablePath)
    {
        executablePath = null;
        var candidateBaseDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddBase(string? programFilesDir)
        {
            if (!string.IsNullOrWhiteSpace(programFilesDir))
            {
                candidateBaseDirs.Add(Path.Combine(programFilesDir, DriveFileStreamRelativePath));
            }
        }

        AddBase(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));
        AddBase(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86));
        AddBase(@"C:\Program Files");
        AddBase(@"C:\Program Files (x86)");

        var candidates = new List<(Version? ParsedVersion, string DirName, string ExePath)>();
        foreach (var baseDir in candidateBaseDirs)
        {
            try
            {
                if (!Directory.Exists(baseDir))
                {
                    continue;
                }

                var directExe = Path.Combine(baseDir, ExecutableName);
                if (File.Exists(directExe))
                {
                    candidates.Add((new Version(0, 0), string.Empty, directExe));
                }

                foreach (var subDir in Directory.EnumerateDirectories(baseDir))
                {
                    var exe = Path.Combine(subDir, ExecutableName);
                    if (!File.Exists(exe))
                    {
                        continue;
                    }

                    var dirName = Path.GetFileName(subDir);
                    _ = Version.TryParse(dirName, out var ver);
                    candidates.Add((ver, dirName, exe));
                }
            }
            catch
            {
                // Ignore inaccessible install roots safely
            }
        }

        if (candidates.Count == 0)
        {
            return false;
        }

        executablePath = candidates
            .OrderByDescending(c => c.ParsedVersion is not null)
            .ThenByDescending(c => c.ParsedVersion)
            .ThenByDescending(c => c.DirName, StringComparer.OrdinalIgnoreCase)
            .Select(c => c.ExePath)
            .First();

        return true;
    }

    public IReadOnlyList<MountedGoogleDriveInfo> DetectMountedGoogleDrives()
    {
        var results = new List<MountedGoogleDriveInfo>();
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        DriveInfo[] drives;
        try
        {
            drives = DriveInfo.GetDrives();
        }
        catch
        {
            drives = [];
        }

        foreach (var drive in drives)
        {
            try
            {
                if (!drive.IsReady)
                {
                    continue;
                }

                var driveRoot = drive.RootDirectory.FullName;
                var label = drive.VolumeLabel ?? string.Empty;
                var labelMatches =
                    label.Contains("Google Drive", StringComparison.OrdinalIgnoreCase) ||
                    label.Contains("Google ドライブ", StringComparison.OrdinalIgnoreCase);

                var myDriveJa = Path.Combine(driveRoot, "マイドライブ");
                var myDriveEn = Path.Combine(driveRoot, "My Drive");
                var hasJa = Directory.Exists(myDriveJa);
                var hasEn = Directory.Exists(myDriveEn);

                if (drive.DriveType == DriveType.Fixed &&
                    string.Equals(drive.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase) &&
                    !labelMatches)
                {
                    continue;
                }

                if (!labelMatches && !hasJa && !hasEn)
                {
                    continue;
                }

                var myDriveRoot = hasJa ? myDriveJa : (hasEn ? myDriveEn : driveRoot);
                var normalizedId = NormalizeMountPath(myDriveRoot);
                if (!seenPaths.Add(normalizedId))
                {
                    continue;
                }

                var driveRootShort = driveRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                var effectiveLabel = string.IsNullOrWhiteSpace(label) ? CoreStrings.DesktopDriveDefaultLabel : label;
                var displayName = TryGetShellDisplayName(driveRoot)
                    ?? CoreStrings.Format(CoreStrings.DesktopDriveDisplayNameFormat, effectiveLabel, driveRootShort);

                results.Add(new MountedGoogleDriveInfo(
                    Id: normalizedId,
                    DriveRoot: driveRoot,
                    MyDriveRootPath: normalizedId,
                    VolumeLabel: effectiveLabel,
                    DisplayName: displayName,
                    IsCustomFolder: false));
            }
            catch
            {
                // Ignore disconnected or unresponsive drives safely
            }
        }

        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            string[] profileSubDirs = ["Google Drive", "My Drive", "マイドライブ"];
            foreach (var sub in profileSubDirs)
            {
                try
                {
                    var candidate = Path.Combine(userProfile, sub);
                    if (!Directory.Exists(candidate))
                    {
                        continue;
                    }

                    var jaSub = Path.Combine(candidate, "マイドライブ");
                    var enSub = Path.Combine(candidate, "My Drive");
                    var myDriveRoot = Directory.Exists(jaSub)
                        ? jaSub
                        : (Directory.Exists(enSub) ? enSub : candidate);

                    var normalizedId = NormalizeMountPath(myDriveRoot);
                    if (!seenPaths.Add(normalizedId))
                    {
                        continue;
                    }

                    var rootPart = Path.GetPathRoot(normalizedId)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) ?? string.Empty;
                    var displayName = CoreStrings.Format(
                        CoreStrings.DesktopDriveDisplayNameFormat,
                        CoreStrings.DesktopDriveDefaultLabel,
                        rootPart);

                    results.Add(new MountedGoogleDriveInfo(
                        Id: normalizedId,
                        DriveRoot: Path.GetPathRoot(normalizedId) ?? normalizedId,
                        MyDriveRootPath: normalizedId,
                        VolumeLabel: CoreStrings.DesktopDriveDefaultLabel,
                        DisplayName: displayName,
                        IsCustomFolder: false));
                }
                catch
                {
                    // Ignore inaccessible profile folder
                }
            }
        }

        return results
            .OrderBy(r => r.DriveRoot, StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => r.MyDriveRootPath, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public bool TryLaunchGoogleDriveDesktop()
    {
        if (!IsGoogleDriveDesktopInstalled(out var exePath) || string.IsNullOrWhiteSpace(exePath))
        {
            return false;
        }

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = exePath,
                UseShellExecute = true
            });
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static MountedGoogleDriveInfo CreateCustomFolderMount(string folderPath)
    {
        var normalized = NormalizeMountPath(folderPath);
        var root = Path.GetPathRoot(normalized) ?? normalized;
        var displayName = CoreStrings.Format(CoreStrings.DesktopCustomFolderDisplayFormat, normalized);
        return new MountedGoogleDriveInfo(
            Id: normalized,
            DriveRoot: root,
            MyDriveRootPath: normalized,
            VolumeLabel: displayName,
            DisplayName: displayName,
            IsCustomFolder: true);
    }

    private static string NormalizeMountPath(string path)
    {
        var full = Path.GetFullPath(path.Trim());
        var root = Path.GetPathRoot(full) ?? string.Empty;
        return full.Length > root.Length
            ? full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            : full;
    }

    private const uint ShgfiDisplayName = 0x00000200;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShFileInfo
    {
        public nint hIcon;
        public int iIcon;
        public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
        public string szTypeName;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "SHGetFileInfoW")]
    private static extern nint SHGetFileInfoW(
        string pszPath,
        uint dwFileAttributes,
        ref ShFileInfo psfi,
        uint cbFileInfo,
        uint uFlags);

    private static string? TryGetShellDisplayName(string driveRoot)
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        try
        {
            var shfi = new ShFileInfo();
            var hr = SHGetFileInfoW(driveRoot, 0, ref shfi, (uint)Marshal.SizeOf<ShFileInfo>(), ShgfiDisplayName);
            if (hr != nint.Zero && !string.IsNullOrWhiteSpace(shfi.szDisplayName))
            {
                return shfi.szDisplayName.Trim();
            }
        }
        catch
        {
            // Best-effort shell display name lookup only
        }

        return null;
    }
}
