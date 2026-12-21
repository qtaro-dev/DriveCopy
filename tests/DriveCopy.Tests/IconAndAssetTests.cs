using System.Security.Cryptography;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DriveCopy.App.Services;
using DriveCopy.App.ViewModels;
using Xunit;

namespace DriveCopy.Tests;

public sealed class IconAndAssetTests
{
    private const long ExpectedOriginalPngBytes = 3_948_722;
    private const string ExpectedOriginalPngSha256 = "453FC435BB82597B7C7C4ADCCFD4DA3CDDEDABB2DF3B37FE019E64E4688B70D0";

    [Fact]
    public void OriginalRootIconPng_RemainsCompletelyUntouched()
    {
        var repoRoot = FindRepoRoot();
        var originalPng = Path.Combine(repoRoot, "DriveCopy_icon_image.png");

        Assert.True(File.Exists(originalPng));
        var fi = new FileInfo(originalPng);
        Assert.Equal(ExpectedOriginalPngBytes, fi.Length);

        using var fs = File.OpenRead(originalPng);
        var sha = Convert.ToHexString(SHA256.HashData(fs));
        Assert.Equal(ExpectedOriginalPngSha256, sha);
    }

    [Fact]
    public void AppIconIco_HasAll7Resolutions_WithTransparentCornersAndOpaqueCenter()
    {
        var appDir = Path.Combine(FindRepoRoot(), "src", "DriveCopy.App");
        var icoPath = Path.Combine(appDir, "Assets", "DriveCopy.ico");

        Assert.True(File.Exists(icoPath));

        using var fs = File.OpenRead(icoPath);
        var decoder = BitmapDecoder.Create(fs, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);

        int[] expectedSizes = [16, 24, 32, 48, 64, 128, 256];
        var actualSizes = decoder.Frames.Select(f => f.PixelWidth).OrderBy(s => s).ToArray();
        Assert.Equal(expectedSizes, actualSizes);

        foreach (var frame in decoder.Frames)
        {
            Assert.Equal(frame.PixelWidth, frame.PixelHeight);

            BitmapSource bgra = frame.Format == PixelFormats.Bgra32
                ? frame
                : new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);

            var w = bgra.PixelWidth;
            var h = bgra.PixelHeight;
            var pixels = new byte[w * h * 4];
            bgra.CopyPixels(pixels, w * 4, 0);

            // Transparent corners
            Assert.Equal(0, pixels[3]);
            Assert.Equal(0, pixels[(w - 1) * 4 + 3]);
            Assert.Equal(0, pixels[((h - 1) * w) * 4 + 3]);
            Assert.Equal(0, pixels[((h - 1) * w + (w - 1)) * 4 + 3]);

            // Opaque artwork center
            var centerAlpha = pixels[((h / 2) * w + (w / 2)) * 4 + 3];
            Assert.True(centerAlpha > 0, $"Frame {w}x{h} center pixel should be non-transparent.");
        }
    }

    [Fact]
    public void AppIconPng_MatchesOriginalAndHasBgra32Transparency()
    {
        var repoRoot = FindRepoRoot();
        var originalPng = Path.Combine(repoRoot, "DriveCopy_icon_image.png");
        var assetPng = Path.Combine(repoRoot, "src", "DriveCopy.App", "Assets", "DriveCopy_icon.png");

        Assert.True(File.Exists(assetPng));
        Assert.Equal(new FileInfo(originalPng).Length, new FileInfo(assetPng).Length);

        using var fs = File.OpenRead(assetPng);
        var sha = Convert.ToHexString(SHA256.HashData(fs));
        Assert.Equal(ExpectedOriginalPngSha256, sha);

        fs.Position = 0;
        var decoder = BitmapDecoder.Create(fs, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        var frame = decoder.Frames[0];
        Assert.Equal(PixelFormats.Bgra32, frame.Format);
        Assert.Equal(2048, frame.PixelWidth);
        Assert.Equal(2048, frame.PixelHeight);
    }

    [Fact]
    public void AllEightWindowsAndAboutImage_ReferenceEmbeddedIconAssets()
    {
        var appDir = Path.Combine(FindRepoRoot(), "src", "DriveCopy.App");
        string[] windowFiles =
        [
            "MainWindow.xaml",
            Path.Combine("Views", "OAuthSetupWindow.xaml"),
            Path.Combine("Views", "FolderPickerWindow.xaml"),
            Path.Combine("Views", "PreStartConfirmWindow.xaml"),
            Path.Combine("Views", "LogViewerWindow.xaml"),
            Path.Combine("Views", "StructureComparisonWindow.xaml"),
            Path.Combine("Views", "AccountDriveComparisonWindow.xaml"),
            Path.Combine("Views", "MessageDialogWindow.xaml"),
            Path.Combine("Views", "UserManualWindow.xaml"),
            Path.Combine("Views", "AboutWindow.xaml")
        ];

        foreach (var rel in windowFiles)
        {
            var content = File.ReadAllText(Path.Combine(appDir, rel));
            Assert.Contains("Icon=\"pack://application:,,,/DriveCopy;component/Assets/DriveCopy.ico\"", content, StringComparison.Ordinal);
        }

        var aboutContent = File.ReadAllText(Path.Combine(appDir, "Views", "AboutWindow.xaml"));
        Assert.Contains("Source=\"pack://application:,,,/DriveCopy;component/Assets/DriveCopy_icon.png\"", aboutContent, StringComparison.Ordinal);
        Assert.Contains("Width=\"96\"", aboutContent, StringComparison.Ordinal);
        Assert.Contains("Height=\"96\"", aboutContent, StringComparison.Ordinal);
    }

    [Fact]
    public void AppInfoProvider_ReportsVersion1_1_7_Dynamically()
    {
        var info = new AppInfoProvider(typeof(MainViewModel).Assembly).GetAppInfo();
        Assert.Equal("1.1.7", info.Version);
        Assert.Equal("qtaro-dev", info.Developer);
        Assert.Equal("qtaro-dev", info.Copyright);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "DriveCopy.sln")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate DriveCopy.sln.");
    }
}
