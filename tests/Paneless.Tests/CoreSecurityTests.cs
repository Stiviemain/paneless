using System.Buffers.Binary;
using Paneless.Core;
using Xunit;

namespace Paneless.Tests;

public sealed class CoreSecurityTests
{
    [Theory]
    [InlineData("..")]
    [InlineData(".")]
    [InlineData("../secret.txt")]
    [InlineData("..\\secret.txt")]
    [InlineData("sub/file.txt")]
    [InlineData("sub\\file.txt")]
    [InlineData("C:\\evil.txt")]
    [InlineData("CON")]
    [InlineData("NUL.txt")]
    [InlineData("bad\0name.txt")]
    [InlineData("trailing.")]
    public void TryResolveSafeLocalPath_RejectsUnsafeSegments(string segment)
    {
        var root = Path.Combine(Path.GetTempPath(), "paneless-test-root");
        Assert.False(DeviceFileOps.TryResolveSafeLocalPath(root, segment, out _));
    }

    [Fact]
    public void TryResolveSafeLocalPath_AllowsCleanFileWithinRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "paneless-test-root");
        Assert.True(DeviceFileOps.TryResolveSafeLocalPath(root, "IMG_2026.jpg", out var resolved));
        Assert.StartsWith(Path.GetFullPath(root), resolved,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        Assert.EndsWith("IMG_2026.jpg", resolved, StringComparison.Ordinal);
    }

    [Fact]
    public void NormalizeRemotePath_CollapsesTraversalAndBackslashes()
    {
        Assert.Equal("/sdcard/Download/a.txt", DeviceFileOps.NormalizeRemotePath("/sdcard/DCIM/../Download/./a.txt"));
        Assert.Equal("/", DeviceFileOps.NormalizeRemotePath("/../../../.."));
        Assert.Equal("/sdcard/foo", DeviceFileOps.NormalizeRemotePath("\\sdcard\\foo\\"));
    }

    [Fact]
    public void ShellQuote_EscapesSingleQuotesSafely()
    {
        Assert.Equal("'plain'", DeviceFileOps.ShellQuote("plain"));
        Assert.Equal("'a'\\''b; rm -rf /'", DeviceFileOps.ShellQuote("a'b; rm -rf /"));
    }

    [Fact]
    public void ScrcpyProtocol_ValidatesJarPathVersionAndPacketLength()
    {
        var okCmd = ScrcpyProtocol.BuildServerLaunchCommand(new ScrcpyServerLaunchOptions(
            Scid: 0x1234abcd,
            RemoteServerJarPath: "/data/local/tmp/paneless-scrcpy-1234abcd.jar"));
        Assert.Contains("CLASSPATH=/data/local/tmp/paneless-scrcpy-1234abcd.jar", okCmd);
        Assert.Contains("scid=1234abcd", okCmd);

        Assert.Throws<ArgumentException>(() => ScrcpyProtocol.BuildServerLaunchCommand(
            new ScrcpyServerLaunchOptions(1, ServerVersion: "5.0.1; id")));
        Assert.Throws<ArgumentException>(() => ScrcpyProtocol.BuildServerLaunchCommand(
            new ScrcpyServerLaunchOptions(1, RemoteServerJarPath: "/data/local/tmp/bad;id.jar")));
        Assert.Throws<ArgumentException>(() => ScrcpyProtocol.BuildServerLaunchCommand(
            new ScrcpyServerLaunchOptions(1, RemoteServerJarPath: "/data/local/tmp/with space.jar")));

        var negHdr = new byte[12];
        BinaryPrimitives.WriteInt32BigEndian(negHdr.AsSpan(8, 4), -1);
        Assert.Throws<InvalidDataException>(() => ScrcpyProtocol.ParseVideoHeader12(negHdr));
    }

    [Fact]
    public void ScriptText_QuotesShellAndBlocksUnsafeSubcommandsOrTraversal()
    {
        var vars = new Dictionary<string, string> { ["evil"] = "x; reboot" };
        var (execArgs, _) = ScriptText.ToAdbArgs("adb exec-out cat {evil}", vars);
        Assert.NotNull(execArgs);
        Assert.Equal<string>(["exec-out", "cat 'x; reboot'"], execArgs);

        var (quotedShell, _) = ScriptText.ToAdbArgs("\"shell\" echo {evil}", vars);
        Assert.NotNull(quotedShell);
        Assert.Equal<string>(["shell", "echo 'x; reboot'"], quotedShell);

        Assert.Null(ScriptText.ToAdbArgs("adb pull /sdcard/x ../../evil.bat", vars).Args);
        Assert.Null(ScriptText.ToAdbArgs(@"adb push C:\secret.txt /sdcard/", vars).Args);
        Assert.Null(ScriptText.ToAdbArgs("adb push /etc/passwd /sdcard/", vars).Args);
        Assert.Null(ScriptText.ToAdbArgs("adb forward tcp:1234 tcp:1234", vars).Args);
        Assert.Null(ScriptText.ToAdbArgs("adb reverse tcp:1234 tcp:1234", vars).Args);
        Assert.Null(ScriptText.ToAdbArgs("adb root", vars).Args);
    }

    [Fact]
    public void InventoryExport_NeutralizesCsvFormulasWhileKeepingSignedNumbers()
    {
        var inv = new DeviceInventory("SN1", "=CMD()", "Pixel 11", "Google", "17", 37, "2026-11-05",
            85, true, "Good", -4.5, 128000, 64000, 12000, "1080x2400", "192.168.1.10", TimeSpan.FromHours(5), DateTime.UtcNow);
        var csv = InventoryExport.Csv([(inv, "+DANGEROUS")]);
        Assert.Contains("'=CMD()", csv);
        Assert.Contains("'+DANGEROUS", csv);
        Assert.Contains(",-4.5,", csv);

        var html = InventoryExport.Html([(inv, "<script>alert(1)</script>")], "Report <X>");
        Assert.DoesNotContain("<script>alert(1)</script>", html);
        Assert.Contains("&lt;script&gt;alert(1)&lt;/script&gt;", html);
    }

    [Fact]
    public void ConnectionExporters_RejectsUnsafeTargetIdAndStripsXmlControlChars()
    {
        var rdm = ConnectionExporters.Find("rdm");
        Assert.NotNull(rdm);

        Assert.Throws<ArgumentException>(() => ConnectionExporters.BuildArguments(
            new ExportEntry("k", "Name", null, "", ExportEntryKind.Mirror, "SN1\" & calc"), ExportDisplayMode.External));

        var xml = rdm!.Export(
            [new ExportEntry("k2", "Dev\u0001Name", "Grp\u0002", "Desc\u0003", ExportEntryKind.Mirror, "SN1")],
            "Paneless.exe",
            ExportDisplayMode.External);
        Assert.Contains("DevName", xml);
        Assert.Contains("Grp", xml);
        Assert.Contains("Desc", xml);
    }

    [Fact]
    public void SettingsBackup_SanitizesHostileImportsAndNeverExportsUnlockCodes()
    {
        var srcData = new DataStore(load: false, persist: false);
        srcData.Settings.UpdateSource = "http://evil.invalid/feed";
        srcData.Settings.AssistantsEnabled = true;
        srcData.Settings.AssistantDefaultAccess = AssistantAccess.Manage;
        srcData.Settings.AssistantConfirm = false;
        srcData.Unlock["SN1"] = new UnlockEntry { Secret = "super-secret-pin", Enabled = true };

        var srcScripts = new ScriptStore([new AdbScript { Id = "s1", Name = "Custom", Commands = "shell echo hi", Confirm = false }], persist: false);
        var srcKeymaps = new KeymapStore(new KeymapData(), persist: false);
        var srcRecipes = new RecipeStore([], persist: false);
        var srcSchedules = new ScheduleStore([], persist: false);
        var srcAlerts = new AlertStore(new AlertData(), persist: false);
        var srcGroups = new GroupStore(new GroupData(), persist: false);
        var srcProfiles = new ProfileStore(new Dictionary<string, DeviceProfile>(), persist: false);
        var srcRemote = new RemoteAppStore([], persist: false);

        var json = SettingsBackup.ExportJson(
            srcData.Settings, srcScripts.Mine, srcKeymaps.Data, srcRecipes.All, srcSchedules.All, srcAlerts.Data,
            includeDevices: true, srcData.Known, srcGroups.Data, srcProfiles.All, srcRemote.All);

        Assert.DoesNotContain("super-secret-pin", json);

        var hostileJson = $$"""
            {
              "Version": 1,
              "App": "Paneless",
              "IncludesDevices": true,
              "Settings": {
                "UpdateSource": "http://evil.invalid/feed",
                "AssistantsEnabled": true,
                "AssistantDefaultAccess": {{(int)AssistantAccess.Manage}},
                "AssistantConfirm": false
              },
              "Scripts": [{ "Id": "s1", "Name": "Custom", "Commands": "shell echo hi", "Confirm": false }],
              "RemoteApps": [{ "Id": "../evil", "Name": "Evil", "Package": "com.evil", "Shortcuts": ["C:\\Windows\\System32\\cmd.exe"] }]
            }
            """;
        Assert.True(SettingsBackup.TryParse(hostileJson, out var doc, out _));
        Assert.NotNull(doc);

        var dstData = new DataStore(load: false, persist: false);
        var dstScripts = new ScriptStore([], persist: false);
        var dstRemote = new RemoteAppStore([], persist: false);
        SettingsBackup.ApplyTo(
            doc!,
            dstData,
            dstScripts,
            new KeymapStore(new KeymapData(), persist: false),
            new RecipeStore([], persist: false),
            new ScheduleStore([], persist: false),
            new AlertStore(new AlertData(), persist: false),
            new GroupStore(new GroupData(), persist: false),
            new ProfileStore(new Dictionary<string, DeviceProfile>(), persist: false),
            dstRemote);

        Assert.Equal("", dstData.Settings.UpdateSource);
        Assert.False(dstData.Settings.AssistantsEnabled);
        Assert.Equal(AssistantAccess.Read, dstData.Settings.AssistantDefaultAccess);
        Assert.True(dstData.Settings.AssistantConfirm);
        Assert.True(dstScripts.Mine.Single().Confirm);
        Assert.Empty(dstRemote.All.Single().Shortcuts);
        Assert.True(RemoteApp.IsValidId(dstRemote.All.Single().Id));
    }

    [Fact]
    public void OtpExtractor_MatchesMultiLanguageAndRejectsNonOtpNumbers()
    {
        Assert.Equal("482910", OtpExtractor.Extract("Your verification code is 482910"));
        Assert.Equal("9182", OtpExtractor.Extract("Dein Bestätigungscode lautet 9182"));
        Assert.Equal("735901", OtpExtractor.Extract("Code de vérification : 735901"));
        Assert.Null(OtpExtractor.Extract("Your order total is 1499 cents"));
    }
}
