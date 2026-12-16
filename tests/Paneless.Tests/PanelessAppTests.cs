using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Paneless.App;
using Paneless.App.Assistants;
using Paneless.App.Localization;
using Paneless.App.Platform;
using Paneless.App.Services;
using Paneless.App.ViewModels;
using Paneless.Core;
using Xunit;

namespace Paneless.Tests;

public sealed class PanelessAppTests
{
    static int GetFreeLoopbackPort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }

    [Fact]
    public async Task BrowserBridgeServer_EnforcesSecurityHeadersHostOriginAndToken()
    {
        var services = new AppServices(demo: true);
        var port = GetFreeLoopbackPort();
        services.Data.Settings.BrowserServerPort = port;
        var main = new MainViewModel(services);
        await using var bridge = new BrowserBridgeServer(services, main);

        var err = await bridge.EnsureStartedAsync();
        Assert.Null(err);
        var baseUrl = bridge.BaseUrl;

        using var http = new HttpClient();
        var hubResp = await http.GetAsync(baseUrl + "/");
        Assert.Equal(HttpStatusCode.OK, hubResp.StatusCode);
        Assert.Equal("DENY", hubResp.Headers.GetValues("X-Frame-Options").Single());
        Assert.Equal("same-origin", hubResp.Headers.GetValues("Cross-Origin-Resource-Policy").Single());
        var csp = hubResp.Headers.GetValues("Content-Security-Policy").Single();
        Assert.Contains("frame-ancestors 'none'", csp);
        Assert.Contains("'nonce-", csp);

        var html = await http.GetStringAsync(baseUrl + "/mirror/demo-pixel");
        Assert.Contains("id=\"btnShot\"", html);
        Assert.Contains("id=\"btnScrollShot\"", html);
        var tokMatch = Regex.Match(html, @"""token"":""([0-9a-f]+)""");
        Assert.True(tokMatch.Success);
        var token = tokMatch.Groups[1].Value;

        // Invalid Host header must be rejected with 403.
        using (var rawTcp = new TcpClient())
        {
            await rawTcp.ConnectAsync(IPAddress.Loopback, port);
            await using var ns = rawTcp.GetStream();
            var rawReq = Encoding.ASCII.GetBytes("GET / HTTP/1.1\r\nHost: evil.example\r\nConnection: close\r\n\r\n");
            await ns.WriteAsync(rawReq);
            using var reader = new StreamReader(ns, Encoding.ASCII);
            var statusLine = await reader.ReadLineAsync();
            Assert.Contains("403", statusLine);
        }

        // Traversal in app icon route must be rejected with 404.
        var travResp = await http.GetAsync(baseUrl + "/icon/app/..%2F..%2Fsecret.png");
        Assert.Equal(HttpStatusCode.NotFound, travResp.StatusCode);

        // Missing token on WebSocket upgrade must be rejected.
        using (var unauthWs = new ClientWebSocket())
        {
            unauthWs.Options.SetRequestHeader("Origin", baseUrl);
            var wsUri = new Uri(baseUrl.Replace("http://", "ws://") + "/ws/session?kind=mirror&id=demo-pixel");
            await Assert.ThrowsAnyAsync<WebSocketException>(() => unauthWs.ConnectAsync(wsUri, CancellationToken.None));
        }

        // Missing Origin on WebSocket upgrade with valid token must be rejected.
        using (var noOriginWs = new ClientWebSocket())
        {
            var wsUri = new Uri(baseUrl.Replace("http://", "ws://") + $"/ws/session?kind=mirror&id=demo-pixel&token={token}");
            await Assert.ThrowsAnyAsync<WebSocketException>(() => noOriginWs.ConnectAsync(wsUri, CancellationToken.None));
        }

        // Foreign Origin on WebSocket upgrade with valid token must be rejected.
        using (var badOriginWs = new ClientWebSocket())
        {
            badOriginWs.Options.SetRequestHeader("Origin", "https://evil.example");
            var wsUri = new Uri(baseUrl.Replace("http://", "ws://") + $"/ws/session?kind=mirror&id=demo-pixel&token={token}");
            await Assert.ThrowsAnyAsync<WebSocketException>(() => badOriginWs.ConnectAsync(wsUri, CancellationToken.None));
        }

        // Valid token + loopback Origin receives initial demo status and metadata frames.
        using (var okWs = new ClientWebSocket())
        {
            okWs.Options.SetRequestHeader("Origin", baseUrl);
            var wsUri = new Uri(baseUrl.Replace("http://", "ws://") + $"/ws/session?kind=mirror&id=demo-pixel&token={token}");
            await okWs.ConnectAsync(wsUri, CancellationToken.None);
            var buf = new byte[4096];
            var r1 = await okWs.ReceiveAsync(buf, CancellationToken.None);
            var msg1 = Encoding.UTF8.GetString(buf, 0, r1.Count);
            Assert.Contains("\"type\":\"status\"", msg1);

            var r2 = await okWs.ReceiveAsync(buf, CancellationToken.None);
            var msg2 = Encoding.UTF8.GetString(buf, 0, r2.Count);
            Assert.Contains("\"type\":\"meta\"", msg2);
        }

        await bridge.DisposeAsync();
    }

    [Fact]
    public void Updates_AllowsOnlyHttpsOrExistingLocalDirectories()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"paneless-upd-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            Assert.True(Updates.IsAllowedUpdateSource("https://updates.example.com/paneless"));
            Assert.True(Updates.IsAllowedUpdateSource(tempDir));
            Assert.False(Updates.IsAllowedUpdateSource("http://insecure.example.com/feed"));
            Assert.False(Updates.IsAllowedUpdateSource("file:///C:/Temp/feed"));
            Assert.False(Updates.IsAllowedUpdateSource(@"\\server\share\releases"));
            Assert.False(Updates.IsAllowedUpdateSource(Path.Combine(tempDir, "does-not-exist")));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Loc_ResetsCultureOnEnglishHandlesFrenchZeroAndLoadsTranslations()
    {
        try
        {
            Loc.Init("de");
            Assert.Equal("de", Loc.Language);
            Assert.Equal("de", CultureInfo.CurrentUICulture.TwoLetterISOLanguageName);

            Loc.Init("en");
            Assert.Equal("en", Loc.Language);
            Assert.Equal("en", CultureInfo.CurrentUICulture.TwoLetterISOLanguageName);
            Assert.Equal("0 devices", Loc.Count(0, "{0} device", "{0} devices"));

            Loc.Init("fr");
            Assert.Equal("0 appareil", Loc.Count(0, "{0} device", "{0} devices"));
        }
        finally
        {
            Loc.Init("en");
        }
    }

    [Fact]
    public void AssistantTools_EnforcesClipboardLevelAndMcpBomStripping()
    {
        var services = new AppServices(demo: true);
        var vm = new MainViewModel(services);
        var tools = new AssistantTools(services, vm);

        var listed = tools.ListJson();
        var clipTool = listed.OfType<JsonObject>().First(t => t["name"]?.ToString() == "get_clipboard");
        Assert.Contains("Needs the device permission \"Screen\"", clipTool["description"]!.ToString());

        Assert.Equal("{\"jsonrpc\":\"2.0\"}", McpConfig.Message("\uFEFF  {\"jsonrpc\":\"2.0\"}  "));
    }

    [Fact]
    public void ShellLinks_CreateShortcutGeneratesValidLnkOnWindows()
    {
        if (!OperatingSystem.IsWindows()) return;

        var lnk = Path.Combine(Path.GetTempPath(), $"paneless-xunit-{Guid.NewGuid():N}.lnk");
        try
        {
            var target = typeof(ShellLinks).Assembly.Location;
            ShellLinks.CreateShortcut(lnk, target, "--demo", target, "Paneless test shortcut", "Stiviemain.Paneless.Test");
            Assert.True(File.Exists(lnk));
            var bytes = File.ReadAllBytes(lnk);
            Assert.True(bytes.Length >= 76);
            // Windows Shell Link header size is always 0x0000004C little-endian.
            Assert.Equal((byte)0x4C, bytes[0]);
            Assert.Equal((byte)0x00, bytes[1]);
            Assert.Equal((byte)0x00, bytes[2]);
            Assert.Equal((byte)0x00, bytes[3]);
        }
        finally
        {
            try { if (File.Exists(lnk)) File.Delete(lnk); } catch { }
        }
    }
}
