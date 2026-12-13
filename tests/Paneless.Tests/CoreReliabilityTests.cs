using System.Text.Json.Nodes;
using System.Threading.Channels;
using Paneless.Core;
using Xunit;

namespace Paneless.Tests;

public sealed class CoreReliabilityTests
{
    [Fact]
    public async Task ProcessRunner_SeparatesUntrimmedStdoutFromStderr()
    {
        var r = OperatingSystem.IsWindows()
            ? await ProcessRunner.RunAsync("cmd.exe", ["/c", "(echo  raw-out)& (echo raw-err 1>&2)"], TimeSpan.FromSeconds(5))
            : await ProcessRunner.RunAsync("/bin/sh", ["-c", "printf ' raw-out'; printf 'raw-err' >&2"], TimeSpan.FromSeconds(5));

        Assert.True(r.Ok);
        Assert.StartsWith(" raw-out", r.Stdout);
        Assert.DoesNotContain("raw-err", r.Stdout);
        Assert.Contains("raw-err", r.Stderr);
    }

    [Fact]
    public void JsonFile_BacksUpCorruptFileAndReturnsDefaults()
    {
        var name = $"paneless-xunit-corrupt-{Guid.NewGuid():N}.json";
        var path = Path.Combine(AppPaths.DataDir, name);
        try
        {
            AppPaths.EnsurePrivateDirectory(AppPaths.DataDir);
            File.WriteAllText(path, "{ invalid json");
            var loaded = JsonFile.Load<AppSettings>(name);
            Assert.NotNull(loaded);
            Assert.Equal(8, loaded.BitrateMbps);
            Assert.False(File.Exists(path));
            var backups = Directory.GetFiles(AppPaths.DataDir, name + ".corrupt-*");
            Assert.Single(backups);
        }
        finally
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
            try { foreach (var b in Directory.GetFiles(AppPaths.DataDir, name + ".corrupt-*")) File.Delete(b); } catch { }
        }
    }

    [Fact]
    public async Task UnlockService_ParsesDisplay0AndRemoveAllClearsVault()
    {
        const string dumpsysSample = """
            deviceLocked=1 (current)
            Display: mDisplayId=2
              mCurrentFocus=null
              isKeyguardShowing=false
            Display: mDisplayId=0
              mCurrentFocus=Window{abc u0 com.android.systemui/NotificationShade}
              isKeyguardShowing=true
            """;
        var info = UnlockService.ParseLockInfo(dumpsysSample);
        Assert.Equal(true, info.Locked);
        Assert.True(info.OnLockScreen);

        var vault = new RecordingVault();
        var data = new DataStore(load: false, persist: false);
        data.Unlock["SN1"] = new UnlockEntry { Secret = "tok1", Enabled = true };
        data.Unlock["SN2"] = new UnlockEntry { Secret = "tok2", Enabled = false };
        var svc = new UnlockService(new AdbClient("adb"), data, vault);

        await svc.RemoveAllCodesAsync();

        Assert.Equal(2, vault.Forgotten.Count);
        Assert.Contains(("SN1", "tok1"), vault.Forgotten);
        Assert.Contains(("SN2", "tok2"), vault.Forgotten);
        Assert.Empty(data.Unlock);
    }

    [Fact]
    public async Task DeviceHelperClient_HandlesFramingAndRejectsDownloadTraversal()
    {
        var c2s = Channel.CreateUnbounded<byte[]>();
        var s2c = Channel.CreateUnbounded<byte[]>();
        using var serverStream = new MemoryDuplexStream(c2s.Reader, s2c.Writer);
        using var clientStream = new MemoryDuplexStream(s2c.Reader, c2s.Writer);

        var serverTask = Task.Run(async () =>
        {
            while (true)
            {
                var frame = await HelperProtocol.ReadFrameAsync(serverStream, CancellationToken.None);
                if (frame == null) break;
                var id = frame.Header["id"]!.GetValue<long>();
                var cmd = frame.Header["cmd"]!.ToString();
                switch (cmd)
                {
                    case "ping":
                        await HelperProtocol.WriteFrameAsync(serverStream, new JsonObject
                        {
                            ["id"] = id,
                            ["ok"] = true,
                            ["version"] = HelperProtocol.ProtocolVersion,
                            ["sdk"] = 37,
                            ["commands"] = new JsonArray("ping", "files_ls"),
                        }, null, CancellationToken.None);
                        break;
                    case "files_ls":
                        await HelperProtocol.WriteFrameAsync(serverStream, new JsonObject
                        {
                            ["id"] = id,
                            ["ok"] = true,
                            ["entries"] = new JsonArray(new JsonObject
                            {
                                ["name"] = "..\\..\\evil.bat",
                                ["path"] = "/sdcard/../../evil.bat",
                                ["isDir"] = false,
                                ["size"] = 10,
                                ["modifiedMs"] = 1700000000000L,
                                ["kind"] = "doc",
                            }),
                        }, null, CancellationToken.None);
                        break;
                    default:
                        await HelperProtocol.WriteFrameAsync(serverStream, new JsonObject { ["id"] = id, ["ok"] = true }, null, CancellationToken.None);
                        break;
                }
            }
        });

        await using var client = await DeviceHelperClient.FromStreamAsync("SN-TEST", clientStream);
        Assert.Equal(HelperProtocol.ProtocolVersion, client.ProtocolVersion);

        var root = Path.Combine(Path.GetTempPath(), $"paneless-xunit-dl-{Guid.NewGuid():N}");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.BuildDownloadPlanAsync(
                [new DeviceFileEntry("Folder", "/sdcard/Folder", true, 0, DateTime.UtcNow, "dir")],
                root));

        c2s.Writer.TryComplete();
        await serverTask;
    }

    [Fact]
    public void EffectiveProfile_ResolvesDeviceOverGroupOverGlobal()
    {
        var global = new AppSettings { VideoCodec = "h264", Audio = true, ClipboardSync = true };
        var group = new DeviceProfile { VideoCodec = "h265", Audio = false, ClipboardSync = false };
        var device = new DeviceProfile { VideoCodec = "av1" };

        var resolved = EffectiveProfile.Resolve(global, group, device);
        Assert.Equal("av1", resolved.VideoCodec);
        Assert.False(resolved.Audio);
        Assert.False(resolved.ClipboardSync);
    }

    sealed class RecordingVault : ISecretVault
    {
        public List<(string Sn, string Token)> Forgotten { get; } = [];
        public string Description => "test vault";
        public bool IsAvailable => true;
        public Task<string> ProtectAsync(string sn, string code) => Task.FromResult("tok");
        public Task<string?> RevealAsync(string sn, string token) => Task.FromResult<string?>(null);
        public Task ForgetAsync(string sn, string token)
        {
            Forgotten.Add((sn, token));
            return Task.CompletedTask;
        }
    }

    sealed class MemoryDuplexStream(ChannelReader<byte[]> reader, ChannelWriter<byte[]> writer) : Stream
    {
        byte[] _buf = [];
        int _pos;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override void Write(byte[] buffer, int offset, int count) => writer.TryWrite(buffer.AsSpan(offset, count).ToArray());
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            writer.TryWrite(buffer.ToArray());
            return ValueTask.CompletedTask;
        }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            while (_pos >= _buf.Length)
            {
                if (!await reader.WaitToReadAsync(cancellationToken)) return 0;
                if (reader.TryRead(out var next) && next.Length > 0) { _buf = next; _pos = 0; }
            }
            var n = Math.Min(buffer.Length, _buf.Length - _pos);
            _buf.AsSpan(_pos, n).CopyTo(buffer.Span);
            _pos += n;
            return n;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            writer.TryComplete();
            base.Dispose(disposing);
        }
    }
}
