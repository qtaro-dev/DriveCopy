using DriveCopy.Core.Auth;
using DriveCopy.Core.Drive;
using DriveCopy.Core.Resources;
using DriveCopy.Core.Scanning;
using DriveCopy.Core.Security;
using DriveCopy.Tests.Infrastructure;
using Xunit;

namespace DriveCopy.Tests;

public sealed class ScanningTests : IAsyncLifetime
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "DriveCopyScanTests", Guid.NewGuid().ToString("N"));
    private MockGoogleServer _server = null!;

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_tempDir);
        _server = new MockGoogleServer();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _server.DisposeAsync();
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Theory]
    [InlineData("root", "root")]
    [InlineData("1AbCdEfGhIjKlMnOpQr", "1AbCdEfGhIjKlMnOpQr")]
    [InlineData("https://drive.google.com/drive/folders/1FolderId_ABC-123", "1FolderId_ABC-123")]
    [InlineData("https://drive.google.com/drive/u/0/folders/1UserFolder99?usp=sharing&resourcekey=0-abc", "1UserFolder99")]
    [InlineData("https://drive.google.com/open?id=1OpenQueryId_777", "1OpenQueryId_777")]
    [InlineData("id=1ExplicitId_555", "1ExplicitId_555")]
    public void DriveFolderInputParser_ExtractsExpectedFolderId(string input, string expectedId)
    {
        var extracted = DriveFolderInputParser.ExtractFolderId(input);
        Assert.Equal(expectedId, extracted);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("https://drive.google.com/drive/my-drive")]
    [InlineData("not valid / id with spaces")]
    public void DriveFolderInputParser_RejectsInvalidInput(string invalid)
    {
        Assert.Throws<ArgumentException>(() => DriveFolderInputParser.ExtractFolderId(invalid));
    }

    [Fact]
    public async Task DriveFolderResolver_ReconstructsFullPathFromParents()
    {
        _server.AddFolder("folder-work", "Work", "root");
        _server.AddFolder("folder-sub", "Sub", "folder-work");

        var client = await CreateAuthenticatedSourceClientAsync();
        var resolver = new DriveFolderResolver();

        var resolved = await resolver.ResolveFolderAsync(client, "https://drive.google.com/drive/folders/folder-sub");

        Assert.Equal("folder-sub", resolved.Id);
        Assert.Equal("Sub", resolved.Name);
        Assert.Equal($"{CoreStrings.MyDriveRootName} / Work / Sub", resolved.FullPath);
    }

    [Fact]
    public async Task DriveTreeScanner_PreservesEmptyFoldersDuplicateNamesAndCategorizesHolds()
    {
        _server.AddFolder("src-root", "ProjectBackup", "root");
        _server.AddFolder("sub-empty", "EmptyFolder", "src-root");
        _server.AddFolder("sub-dup-1", "DupFolder", "src-root");
        _server.AddFolder("sub-dup-2", "DupFolder", "src-root");

        _server.AddFile("bin-1", "report.bin", [1, 2, 3, 4], "src-root");
        _server.AddFile("bin-dup-1", "same.txt", [10, 20], "sub-dup-1");
        _server.AddFile("bin-dup-2", "same.txt", [30, 40, 50], "sub-dup-2");
        _server.AddFile("bin-same-parent-dup-a", "dup.dat", [1], "src-root");
        _server.AddFile("bin-same-parent-dup-b", "dup.dat", [2, 3], "src-root");

        _server.AddGoogleDoc("gdoc-1", "Notes", "src-root");
        _server.AddShortcut("shortcut-1", "LinkToBin", "bin-1", "src-root");
        _server.AddRestrictedFile("restricted-1", "locked.pdf", [9, 9, 9], "src-root");
        _server.AddUnknownSizeFile("unknown-1", "nosize.raw", "src-root");

        var trashed = _server.AddFile("trashed-1", "deleted.bin", [7, 7], "src-root");
        trashed.Trashed = true;

        var client = await CreateAuthenticatedSourceClientAsync();
        var scanner = new DriveTreeScanner();
        var summary = await scanner.ScanAsync(client, "src-root");

        Assert.Equal(4, summary.TotalFolderCount); // src-root + EmptyFolder + 2x DupFolder
        Assert.Equal(5, summary.TotalBinaryFileCount);
        Assert.Equal(4 + 2 + 3 + 1 + 2, summary.TotalBinaryBytes);
        Assert.Equal(4, summary.TotalHoldCount);

        Assert.Contains(summary.Items, i => i.Metadata.Id == "sub-empty" && i.Kind == ItemTransferKind.Folder);
        Assert.Contains(summary.Items, i => i.Metadata.Id == "bin-same-parent-dup-a" && i.Kind == ItemTransferKind.BinaryFile);
        Assert.Contains(summary.Items, i => i.Metadata.Id == "bin-same-parent-dup-b" && i.Kind == ItemTransferKind.BinaryFile);

        var gdoc = Assert.Single(summary.Items, i => i.Metadata.Id == "gdoc-1");
        Assert.Equal(ItemTransferKind.OnHoldGoogleWorkspaceFormat, gdoc.Kind);
        Assert.Equal(CoreStrings.HoldReasonGoogleNativeFormat, gdoc.HoldReason);

        var shortcut = Assert.Single(summary.Items, i => i.Metadata.Id == "shortcut-1");
        Assert.Equal(ItemTransferKind.OnHoldShortcut, shortcut.Kind);
        Assert.Equal(CoreStrings.HoldReasonShortcut, shortcut.HoldReason);

        var restricted = Assert.Single(summary.Items, i => i.Metadata.Id == "restricted-1");
        Assert.Equal(ItemTransferKind.OnHoldDownloadRestricted, restricted.Kind);
        Assert.Equal(CoreStrings.HoldReasonCannotDownload, restricted.HoldReason);

        var unknown = Assert.Single(summary.Items, i => i.Metadata.Id == "unknown-1");
        Assert.Equal(ItemTransferKind.OnHoldUnknownSize, unknown.Kind);
        Assert.Equal(CoreStrings.HoldReasonUnknownSize, unknown.HoldReason);

        Assert.DoesNotContain(summary.Items, i => i.Metadata.Id == "trashed-1");
    }

    private async Task<GoogleDriveApiClient> CreateAuthenticatedSourceClientAsync()
    {
        var store = new DpapiSecretStore(Path.Combine(_tempDir, "secrets"));
        var oauth = new GoogleOAuthService(store, new HttpClient(), new ImmediateLoopbackLauncher(), _server.OAuthEndpoints);
        var cfg = new OAuthClientConfig("client-id.apps.googleusercontent.com", "client-secret");
        await oauth.AuthenticateAsync(AccountRole.Source, cfg);
        return new GoogleDriveApiClient(AccountRole.Source, oauth, endpoints: _server.DriveEndpoints, clientConfig: cfg);
    }

    private sealed class ImmediateLoopbackLauncher : IBrowserLauncher
    {
        public Task LaunchAsync(Uri authorizationUri, CancellationToken cancellationToken = default)
        {
            _ = Task.Run(async () =>
            {
                using var handler = new HttpClientHandler { AllowAutoRedirect = true };
                using var http = new HttpClient(handler);
                using var _ = await http.GetAsync(authorizationUri, cancellationToken).ConfigureAwait(false);
            }, cancellationToken);
            return Task.CompletedTask;
        }
    }
}
