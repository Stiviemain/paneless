using System.Xml.Linq;
using Paneless.Core;
using Xunit;

namespace Paneless.Tests;

public sealed class StorePackagingTests
{
    static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Paneless.slnx")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate repo root (Paneless.slnx).");
    }

    [Fact]
    public void IsWindowsPackaged_IsFalse_InUnpackagedTestRunner()
    {
        Assert.False(AppPaths.IsWindowsPackaged);
    }

    [Fact]
    public void ResolveExecutablePath_PrefersWindowsAppsAlias_WhenPackagedAndPresent()
    {
        var localAppData = @"C:\Users\Test\AppData\Local";
        var expectedAlias = Path.Combine(localAppData, "Microsoft", "WindowsApps", "paneless.exe");
        var fallback = @"C:\Program Files\WindowsApps\Stiviemain.Paneless_1.0.0.0_x64__abc\Paneless.exe";

        var resolved = AppPaths.ResolveExecutablePath(
            isWindowsPackaged: true,
            localAppData: localAppData,
            fallback: fallback,
            fileExists: p => string.Equals(p, expectedAlias, StringComparison.OrdinalIgnoreCase));

        Assert.Equal(expectedAlias, resolved);
    }

    [Fact]
    public void ResolveExecutablePath_FallsBack_WhenUnpackagedOrAliasMissing()
    {
        var localAppData = @"C:\Users\Test\AppData\Local";
        var fallback = @"C:\Program Files\Paneless\Paneless.exe";

        Assert.Equal(
            fallback,
            AppPaths.ResolveExecutablePath(
                isWindowsPackaged: false,
                localAppData: localAppData,
                fallback: fallback,
                fileExists: _ => true));

        Assert.Equal(
            fallback,
            AppPaths.ResolveExecutablePath(
                isWindowsPackaged: true,
                localAppData: localAppData,
                fallback: fallback,
                fileExists: _ => false));
    }

    [Fact]
    public void AppxManifestTemplate_IsValidXml_AndHasRequiredStoreEntries()
    {
        var msixDir = Path.Combine(FindRepoRoot(), "packaging", "msix");
        var manifestPath = Path.Combine(msixDir, "AppxManifest.template.xml");
        Assert.True(File.Exists(manifestPath), $"Missing {manifestPath}");

        var doc = XDocument.Load(manifestPath);
        XNamespace rescap = "http://schemas.microsoft.com/appx/manifest/foundation/windows10/restrictedcapabilities";
        XNamespace uap5 = "http://schemas.microsoft.com/appx/manifest/uap/windows10/5";
        XNamespace uap10 = "http://schemas.microsoft.com/appx/manifest/uap/windows10/10";
        XNamespace desktop = "http://schemas.microsoft.com/appx/manifest/desktop/windows10";
        XNamespace uap = "http://schemas.microsoft.com/appx/manifest/uap/windows10";
        XNamespace win10 = "http://schemas.microsoft.com/appx/manifest/foundation/windows10";

        var cap = doc.Descendants(rescap + "Capability").SingleOrDefault();
        Assert.NotNull(cap);
        Assert.Equal("runFullTrust", (string?)cap.Attribute("Name"));

        var alias = doc.Descendants(uap5 + "ExecutionAlias").SingleOrDefault();
        Assert.NotNull(alias);
        Assert.Equal("paneless.exe", (string?)alias.Attribute("Alias"));

        var startupExt = doc.Descendants(desktop + "Extension")
            .SingleOrDefault(e => string.Equals((string?)e.Attribute("Category"), "windows.startupTask", StringComparison.Ordinal));
        Assert.NotNull(startupExt);
        Assert.Equal("--tray", (string?)startupExt.Attribute(uap10 + "Parameters"));

        var startup = startupExt.Descendants(desktop + "StartupTask").SingleOrDefault();
        Assert.NotNull(startup);
        Assert.Equal("PanelessStartup", (string?)startup.Attribute("TaskId"));
        Assert.Equal("false", (string?)startup.Attribute("Enabled"));

        var languages = doc.Descendants(win10 + "Resource")
            .Select(r => (string?)r.Attribute("Language"))
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Contains("en-us", languages);
        Assert.Contains("de-de", languages);
        Assert.Contains("fr-fr", languages);

        var logoPaths = new List<string?>
        {
            doc.Descendants(win10 + "Logo").FirstOrDefault()?.Value,
            (string?)doc.Descendants(uap + "VisualElements").FirstOrDefault()?.Attribute("Square150x150Logo"),
            (string?)doc.Descendants(uap + "VisualElements").FirstOrDefault()?.Attribute("Square44x44Logo"),
            (string?)doc.Descendants(uap + "DefaultTile").FirstOrDefault()?.Attribute("Wide310x150Logo"),
            (string?)doc.Descendants(uap + "SplashScreen").FirstOrDefault()?.Attribute("Image"),
        };

        foreach (var rel in logoPaths)
        {
            Assert.False(string.IsNullOrWhiteSpace(rel));
            var full = Path.Combine(msixDir, rel!.Replace('\\', Path.DirectorySeparatorChar));
            Assert.True(File.Exists(full), $"Missing referenced MSIX visual asset: {full}");
        }
    }
}
