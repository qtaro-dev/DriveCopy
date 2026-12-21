using System.Runtime.InteropServices;

namespace DriveCopy.Core.Storage;

/// <summary>
/// Reports available disk space and cluster size for a target directory.
/// </summary>
public interface IDiskSpaceProvider
{
    long GetAvailableFreeBytes(string directoryPath);
    long ClusterSizeBytes { get; }
}

public sealed class WindowsDiskSpaceProvider : IDiskSpaceProvider
{
    public long ClusterSizeBytes => 4096;

    public long GetAvailableFreeBytes(string directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath))
        {
            throw new ArgumentException("Directory path must not be empty.", nameof(directoryPath));
        }

        var fullPath = Path.GetFullPath(directoryPath);
        Directory.CreateDirectory(fullPath);

        if (GetDiskFreeSpaceExW(fullPath, out var freeBytesAvailable, out _, out _))
        {
            return (long)Math.Min(freeBytesAvailable, (ulong)long.MaxValue);
        }

        var root = Path.GetPathRoot(fullPath)
            ?? throw new IOException($"Unable to determine drive root for '{fullPath}'.");
        return new DriveInfo(root).AvailableFreeSpace;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceExW(
        string lpDirectoryName,
        out ulong lpFreeBytesAvailable,
        out ulong lpTotalNumberOfBytes,
        out ulong lpTotalNumberOfFreeBytes);
}

public sealed class TestDiskSpaceProvider : IDiskSpaceProvider
{
    private long _availableFreeBytes;

    public TestDiskSpaceProvider(long availableFreeBytes, long clusterSizeBytes = 4096)
    {
        _availableFreeBytes = availableFreeBytes;
        ClusterSizeBytes = clusterSizeBytes > 0 ? clusterSizeBytes : throw new ArgumentOutOfRangeException(nameof(clusterSizeBytes));
    }

    public long AvailableFreeBytes
    {
        get => Interlocked.Read(ref _availableFreeBytes);
        set => Interlocked.Exchange(ref _availableFreeBytes, value);
    }

    public long ClusterSizeBytes { get; }

    public long GetAvailableFreeBytes(string directoryPath) => AvailableFreeBytes;
}
