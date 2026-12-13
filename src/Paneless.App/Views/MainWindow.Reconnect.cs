using Paneless.App.Localization;
using Paneless.App.Platform;
using Paneless.App.ViewModels;
using Paneless.Core;

namespace Paneless.App.Views;

public partial class MainWindow
{
    readonly List<LaunchStatusWindow> _launchPills = [];
    readonly List<PendingReconnect> _pendingReconnects = [];

    sealed class PendingReconnect
    {
        public required SessionKind Kind { get; init; }
        public required string DeviceId { get; init; }
        public string? RemoteAppId { get; init; }
        public required string DisplayName { get; init; }
        public (int X, int Y, int W, int H)? LastWindow { get; init; }
        public required LaunchStatusWindow Pill { get; init; }
        public DateTime ExpiresAt { get; init; }
        public DateTime NextAttemptAt { get; set; }
        public bool InFlight { get; set; }
    }

    void CaptureSessionBounds(MirrorSession s)
    {
        if (!OperatingSystem.IsWindows() || _services?.Mirrors is not { } mm) return;
        try { s.Process.Refresh(); } catch { return; }
        if (s.Process.MainWindowHandle is not (var h and not 0) || Platform.Win32.IsIconic(h) || Platform.Win32.IsZoomed(h)) return;
        if (Platform.Win32.ClientBounds(h) is not { } c || c.Right - c.Left <= 100 || c.Bottom - c.Top <= 100) return;

        var rect = (c.Left, c.Top, c.Right - c.Left, c.Bottom - c.Top);
        mm.LastWindow[s] = rect;
        if (s.RemoteAppId != null && _services.RemoteApps.Get(s.RemoteAppId) is { } app && rect.Item3 >= 320 && rect.Item4 >= 320)
        {
            app.Window = new WindowPlace { X = rect.Left, Y = rect.Top, W = rect.Item3, H = rect.Item4 };
            _services.RemoteApps.Save();
        }
    }

    bool IsSessionAlreadyOpen(SessionKind kind, string deviceId, string? remoteAppId)
    {
        if (_services?.Mirrors is not { } mm) return false;
        if (kind == SessionKind.App && remoteAppId != null) return mm.RemoteAppSession(remoteAppId) != null;
        return mm.Sessions.Any(s => s.IsRunning && !s.StoppedByUs && s.Kind == kind && s.DeviceId == deviceId);
    }

    void QueueNetworkReconnect(MirrorSession s)
    {
        if (_services == null || _services.Demo || Vm == null || _services.Mirrors is not { } mm) return;
        if (string.IsNullOrEmpty(s.DeviceId)) return;
        if (IsSessionAlreadyOpen(s.Kind, s.DeviceId, s.RemoteAppId)) return;
        if (_pendingReconnects.Any(p => p.Kind == s.Kind && p.DeviceId == s.DeviceId && p.RemoteAppId == s.RemoteAppId)) return;

        mm.LastWindow.TryGetValue(s, out var lastWindow);
        (int X, int Y, int W, int H)? place = lastWindow.W > 100 && lastWindow.H > 100 ? lastWindow : null;

        RemoteApp? app = s.RemoteAppId != null ? _services.RemoteApps.Get(s.RemoteAppId) : null;
        if (s.RemoteAppId != null && app == null) return;

        var displayName = app?.Name ?? _services.KnownFor(s.DeviceId)?.Name ?? s.Name;
        var icon = app != null
            ? (RemoteAppIcons.Load(app.Id) ?? RemoteAppIcons.LetterTile(app.Name, 64))
            : RemoteAppIcons.FromPng(RemoteAppIcons.PanelessPng(64));

        var pill = new LaunchStatusWindow(displayName, icon, Loc.T("Connection lost — waiting to reconnect…"), _launchPills.Count);
        var entry = new PendingReconnect
        {
            Kind = s.Kind,
            DeviceId = s.DeviceId,
            RemoteAppId = s.RemoteAppId,
            DisplayName = displayName,
            LastWindow = place,
            Pill = pill,
            ExpiresAt = DateTime.UtcNow.AddMinutes(30),
            NextAttemptAt = DateTime.UtcNow,
        };

        _launchPills.Add(pill);
        _pendingReconnects.Add(entry);
        pill.Closed += (_, _) => _launchPills.Remove(pill);
        pill.DismissedByUser += () => _pendingReconnects.Remove(entry);
        pill.Show();
        Vm.Report(Loc.F("{0} left the network — will reconnect when it's back.", displayName), StatusKind.Warn);
    }

    void TryProcessPendingReconnects()
    {
        if (Vm == null || _pendingReconnects.Count == 0) return;
        var now = DateTime.UtcNow;
        foreach (var p in _pendingReconnects.ToList())
        {
            if (now >= p.ExpiresAt || IsSessionAlreadyOpen(p.Kind, p.DeviceId, p.RemoteAppId))
            {
                _pendingReconnects.Remove(p);
                p.Pill.CloseSafe();
                continue;
            }
            if (p.InFlight || now < p.NextAttemptAt) continue;
            if (Vm.NetworkRows.Any(r => r.GroupId == p.DeviceId && r.CanMirror))
                _ = ReconnectPendingAsync(p);
        }
    }

    async Task ReconnectPendingAsync(PendingReconnect p)
    {
        if (Vm == null) return;
        p.InFlight = true;
        try
        {
            p.Pill.SetStage(Loc.F("Reconnecting to {0}…", p.DisplayName));
            var err = await Vm.ReconnectSessionAsync(p.Kind, p.DeviceId, p.RemoteAppId, p.LastWindow,
                onStage: st => p.Pill.SetStage(st));
            if (!_pendingReconnects.Contains(p)) return;

            if (err == null)
            {
                await WaitUntilSessionVisibleAsync(p.Kind, p.DeviceId, p.RemoteAppId, TimeSpan.FromSeconds(12));
                _pendingReconnects.Remove(p);
                p.Pill.CloseSafe();
                Vm.Report(Loc.F("Reconnected to {0}.", p.DisplayName), StatusKind.Ok);
            }
            else
            {
                p.NextAttemptAt = DateTime.UtcNow.AddSeconds(4);
                p.Pill.SetStage(Loc.T("Connection lost — waiting to reconnect…"));
            }
        }
        finally
        {
            p.InFlight = false;
        }
    }

    async Task WaitUntilSessionVisibleAsync(SessionKind kind, string deviceId, string? remoteAppId, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var session = kind == SessionKind.App && remoteAppId != null
                ? _services?.Mirrors?.RemoteAppSession(remoteAppId)
                : _services?.Mirrors?.Sessions.FirstOrDefault(s => s.IsRunning && !s.StoppedByUs && s.Kind == kind && s.DeviceId == deviceId);
            if (session == null || !session.IsRunning) return;
            if (OperatingSystem.IsWindows())
            {
                nint h = 0;
                try { session.Process.Refresh(); h = session.Process.MainWindowHandle; } catch { }
                if (h != 0 && Platform.Win32.IsWindowVisible(h)) return;
            }
            else if (session.DisplayId != null)
            {
                return;
            }
            await Task.Delay(120);
        }
    }

    async Task WaitUntilRemoteAppWindowVisibleAsync(string appId, TimeSpan timeout)
        => await WaitUntilSessionVisibleAsync(SessionKind.App, "", appId, timeout);

    /// <summary>A shortcut asked for a remote app (Paneless may have just started hidden).</summary>
    public async Task OpenRemoteAppFromShortcutAsync(string id)
    {
        if (Vm == null) return;
        string? why;
        if (_services?.Mirrors?.RemoteAppSession(id) != null || _services?.RemoteApps.Get(id) is not { } app)
        {
            why = await Vm.OpenRemoteAppByIdAsync(id);
        }
        else if (app.OpenInBrowser && _services?.BrowserBridge != null)
        {
            why = await _services.BrowserBridge.OpenTargetInBrowserAsync(ExportEntryKind.RemoteApp, app.Id);
        }
        else
        {
            var icon = RemoteAppIcons.Load(app.Id) ?? RemoteAppIcons.LetterTile(app.Name, 64);
            var pill = new LaunchStatusWindow(app.Name, icon, Loc.F("Looking for {0}…", Vm.DeviceNameFor(app)), _launchPills.Count);
            _launchPills.Add(pill);
            pill.Closed += (_, _) => _launchPills.Remove(pill);
            pill.Show();
            try
            {
                why = await Vm.OpenRemoteAppByIdAsync(id, onStage: s => pill.SetStage(s));
                if (why == null && _services is { Demo: false })
                {
                    pill.SetStage(Loc.T("Opening window…"));
                    await WaitUntilRemoteAppWindowVisibleAsync(id, TimeSpan.FromSeconds(12));
                }
            }
            finally
            {
                _launchPills.Remove(pill);
                pill.CloseSafe();
            }
        }
        if (why == null) return;
        if (IsVisible) { Vm.Page = "RemoteApps"; return; }
        Toast.Show("Paneless", why);
    }

    /// <summary>A shortcut asked to mirror a device (Paneless may have just started hidden).</summary>
    public async Task OpenMirrorFromShortcutAsync(string deviceId)
    {
        if (Vm == null) return;
        for (var i = 0; i < 20 && !Vm.NetworkRows.Any(r => (r.GroupId == deviceId || r.Serial == deviceId) && r.CanMirror); i++)
            await Task.Delay(1000);
        await Vm.MirrorByIdAsync(deviceId);
    }

}
