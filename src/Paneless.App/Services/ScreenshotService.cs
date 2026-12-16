using System.Runtime.InteropServices;
using Paneless.App.Localization;
using Paneless.App.Platform;
using Paneless.Core;
using SkiaSharp;

namespace Paneless.App.Services;

/// <summary>Captures single and vertical scrolling screenshots for device mirrors, second screens, and remote apps.</summary>
public static class ScreenshotService
{
    public sealed record ScrollCaptureResult(byte[]? Png, int Pages, bool ReachedEnd, bool ReachedLimit, bool Cancelled, string? Error);

    internal static RgbaImage? DecodePng(byte[] png)
    {
        if (png.Length == 0) return null;
        using var data = SKData.CreateCopy(png);
        using var img = SKImage.FromEncodedData(data);
        if (img == null || img.Width <= 0 || img.Height <= 0) return null;

        var info = new SKImageInfo(img.Width, img.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        var pixels = new byte[info.BytesSize];
        var handle = GCHandle.Alloc(pixels, GCHandleType.Pinned);
        try
        {
            if (!img.ReadPixels(info, handle.AddrOfPinnedObject(), info.RowBytes, 0, 0))
                return null;
        }
        finally
        {
            handle.Free();
        }
        return new RgbaImage(info.Width, info.Height, pixels);
    }

    internal static byte[] EncodePng(RgbaImage image)
    {
        var info = new SKImageInfo(image.Width, image.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        using var data = SKData.CreateCopy(image.Pixels);
        using var skImg = SKImage.FromPixels(info, data, info.RowBytes);
        using var encoded = skImg.Encode(SKEncodedImageFormat.Png, 100);
        return encoded.ToArray();
    }

    public static async Task<(byte[]? Png, RgbaImage? Rgba, string? Error)> CaptureSingleAsync(
        AdbClient adb,
        string serial,
        int? displayId,
        Func<nint>? fallbackWindow = null,
        CancellationToken ct = default)
    {
        try
        {
            var png = await adb.ScreencapAsync(serial, displayId, ct);
            if (png != null) return (png, null, null);
        }
        catch (OperationCanceledException) { throw; }
        catch { }

        if (OperatingSystem.IsWindows() && fallbackWindow != null)
        {
            var hwnd = fallbackWindow();
            if (hwnd != 0 && Win32.CaptureClientRgba(hwnd) is { } rgba)
                return (EncodePng(rgba), rgba, null);
        }

        return (null, null, Loc.T("Screenshot failed: the device didn't send an image."));
    }

    public static async Task<ScrollCaptureResult> CaptureScrollingAsync(
        AdbClient adb,
        string serial,
        int? displayId,
        DeviceControl? control,
        Func<nint>? fallbackWindow = null,
        Action<int, int>? onProgress = null,
        int maxSteps = 25,
        int maxHeight = 24_000,
        CancellationToken ct = default)
    {
        var first = await CaptureSingleAsync(adb, serial, displayId, fallbackWindow, ct);
        if (first.Error != null)
            return new ScrollCaptureResult(null, 0, false, false, false, first.Error);

        var firstRgba = first.Rgba ?? (first.Png != null ? DecodePng(first.Png) : null);
        if (firstRgba == null)
            return new ScrollCaptureResult(null, 0, false, false, false, Loc.T("Screenshot failed: couldn't read the captured image."));

        var stitcher = new ScrollStitcher(maxHeight);
        stitcher.AddFrame(firstRgba);
        onProgress?.Invoke(1, stitcher.TotalHeight);

        var reachedEnd = false;
        var reachedLimit = false;
        var cancelled = false;

        try
        {
            for (var step = 1; step <= maxSteps; step++)
            {
                ct.ThrowIfCancellationRequested();

                var w = stitcher.Width;
                var h = firstRgba.Height;
                var x = w / 2;
                var y1 = (int)(h * 0.76);
                var y2 = (int)(h * 0.28);

                if (control is { IsConnected: true })
                    await control.DragAsync(x, y1, x, y2, w, h, durationMs: 550, holdMs: 80, ct: ct);
                else
                    await adb.SwipeAsync(serial, x, y1, x, y2, durationMs: 650, displayId: displayId, ct: ct);

                await Task.Delay(380, ct);

                var nextCap = await CaptureSingleAsync(adb, serial, displayId, fallbackWindow, ct);
                if (nextCap.Error != null) break;

                var nextRgba = nextCap.Rgba ?? (nextCap.Png != null ? DecodePng(nextCap.Png) : null);
                if (nextRgba == null) break;

                var stepRes = stitcher.AddFrame(nextRgba);
                if (stepRes.Status == ScrollStepStatus.Added)
                {
                    onProgress?.Invoke(stitcher.FramesStitched, stepRes.TotalHeight);
                }
                else if (stepRes.Status == ScrollStepStatus.EndOfContent)
                {
                    reachedEnd = true;
                    break;
                }
                else if (stepRes.Status == ScrollStepStatus.HeightLimitReached)
                {
                    if (stitcher.FramesStitched > 1)
                        onProgress?.Invoke(stitcher.FramesStitched, stepRes.TotalHeight);
                    reachedLimit = true;
                    break;
                }
                else
                {
                    // NoOverlap or DimensionMismatch: stop cleanly and keep stitched result so far.
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }

        var stitched = stitcher.Build();
        var png = stitched.Width > 0 && stitched.Height > 0 ? EncodePng(stitched) : first.Png;
        return new ScrollCaptureResult(png, stitcher.FramesStitched, reachedEnd, reachedLimit, cancelled, null);
    }

    public static async Task<string> SaveAsync(string baseName, byte[] png, bool scrolling = false)
    {
        Directory.CreateDirectory(ScriptRunner.OutputDir);
        var clean = string.Concat(baseName.Select(ch => char.IsLetterOrDigit(ch) ? ch : '-')).Trim('-');
        while (clean.Contains("--", StringComparison.Ordinal))
            clean = clean.Replace("--", "-", StringComparison.Ordinal);
        if (clean.Length == 0) clean = "device";
        var suffix = scrolling ? "-scroll" : "";
        var file = Path.Combine(ScriptRunner.OutputDir, $"{clean}{suffix}-{DateTime.Now:yyyyMMdd-HHmmss}.png");
        await File.WriteAllBytesAsync(file, png);
        return file;
    }
}
