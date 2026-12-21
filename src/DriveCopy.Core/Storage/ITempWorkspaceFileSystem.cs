namespace DriveCopy.Core.Storage;

/// <summary>
/// Abstraction over temporary workspace file operations so production code uses real NTFS storage
/// while large-scale (800GB/20GB) simulation tests can verify quota reservation invariants without 800GB SSD I/O.
/// </summary>
public interface ITempWorkspaceFileSystem
{
    void EnsureDirectory(string directoryPath);
    IEnumerable<(string FullPath, long Length)> EnumerateFiles(string directoryPath);
    bool FileExists(string filePath);
    long GetFileLength(string filePath);
    void DeleteFile(string filePath);
    Stream OpenWriteStream(string filePath);
    Stream OpenReadStream(string filePath);
}

public sealed class PhysicalTempWorkspaceFileSystem : ITempWorkspaceFileSystem
{
    public static PhysicalTempWorkspaceFileSystem Instance { get; } = new();

    private PhysicalTempWorkspaceFileSystem()
    {
    }

    public void EnsureDirectory(string directoryPath) => Directory.CreateDirectory(directoryPath);

    public IEnumerable<(string FullPath, long Length)> EnumerateFiles(string directoryPath)
    {
        if (!Directory.Exists(directoryPath))
        {
            yield break;
        }

        foreach (var filePath in Directory.EnumerateFiles(directoryPath, "*", SearchOption.AllDirectories))
        {
            long length;
            try
            {
                length = new FileInfo(filePath).Length;
            }
            catch (FileNotFoundException)
            {
                continue;
            }

            yield return (Path.GetFullPath(filePath), length);
        }
    }

    public bool FileExists(string filePath) => File.Exists(filePath);

    public long GetFileLength(string filePath) => new FileInfo(filePath).Length;

    public void DeleteFile(string filePath)
    {
        if (File.Exists(filePath))
        {
            File.Delete(filePath);
        }
    }

    public Stream OpenWriteStream(string filePath) =>
        new FileStream(
            filePath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 262_144,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

    public Stream OpenReadStream(string filePath) =>
        new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 262_144,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
}
