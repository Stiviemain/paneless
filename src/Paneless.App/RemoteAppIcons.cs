using System.Globalization;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Paneless.Core;

namespace Paneless.App;

/// <summary>A remote app's pictures: its own icon (id.png, from the device or a letter tile) and the shortcut icon
/// (id.ico: the app's icon with a small Paneless logo in the bottom-right corner, so you can tell where it came from;
/// the bottom-left stays free for Windows' shortcut arrow). Must run on the UI thread (it draws with Avalonia).</summary>
public static class RemoteAppIcons
{
    static readonly int[] IcoSizes = [16, 24, 32, 48, 64, 256];
    static Bitmap? _logo;
    static Bitmap Logo => _logo ??= new Bitmap(Avalonia.Platform.AssetLoader.Open(new Uri("avares://Paneless/Assets/Paneless.png")));

    /// <summary>Writes both pictures. <paramref name="png"/> is the app's icon from the device, or null for a letter tile.</summary>
    public static void Save(RemoteApp app, byte[]? png)
    {
        Directory.CreateDirectory(RemoteAppStore.IconDir);
        using var own = png != null ? TryLoad(png) : null;
        using var baseBmp = own ?? LetterTile(app.Name, 256);
        using var badged = app.UserId > 0 ? ProfileBadged(baseBmp, app.ProfileKind, 256) : null;
        var ownPng = Encode(badged ?? baseBmp);
        File.WriteAllBytes(RemoteAppStore.IconPng(app.Id), ownPng);
        WriteIco(app);
        _cache.Remove(app.Id);
    }

    /// <summary>Rewrites the shortcut icons (.ico for Windows and 256 px badged .png for Linux) from the saved app icon.</summary>
    public static void WriteIco(RemoteApp app)
    {
        using var source = Load(app.Id, cached: false) ?? LetterTile(app.Name, 256);
        var frames = IcoSizes.Select(s => (s, Encode(Badged(source, s)))).ToList();
        File.WriteAllBytes(RemoteAppStore.IconIco(app.Id), IcoFile.FromPngs(frames));
        File.WriteAllBytes(RemoteAppStore.IconBadgedPng(app.Id), frames[^1].Item2);
    }

    static readonly Dictionary<string, Bitmap?> _cache = new();

    /// <summary>The app's own icon for the list (null if there is none yet).</summary>
    public static Bitmap? Load(string id, bool cached = true)
    {
        if (cached && _cache.TryGetValue(id, out var b)) return b;
        Bitmap? bmp = null;
        try { if (File.Exists(RemoteAppStore.IconPng(id))) bmp = new Bitmap(RemoteAppStore.IconPng(id)); } catch { }
        if (cached) _cache[id] = bmp;
        return bmp;
    }

    public static Bitmap? FromPng(byte[] png) => TryLoad(png);

    static Bitmap? TryLoad(byte[] png)
    {
        try { return new Bitmap(new MemoryStream(png)); } catch { return null; }
    }

    /// <summary>Testing aid: a letter tile with the badge, as the shortcut icon would look at one size.</summary>
    public static Bitmap BadgedPreview(string name, int size)
    {
        using var tile = LetterTile(name, 256);
        return Badged(tile, size);
    }

    /// <summary>PNG bytes of a remote app's icon with the Paneless corner badge (e.g. for exported connection entries).</summary>
    public static byte[] BadgedPng(RemoteApp app, int size = 48)
    {
        using var source = Load(app.Id, cached: false) ?? LetterTile(app.Name, 256);
        using var badged = Badged(source, size);
        return Encode(badged);
    }

    /// <summary>PNG bytes of the Paneless logo scaled to <paramref name="size"/> px (e.g. for exported mirror entries).</summary>
    public static byte[] PanelessPng(int size = 48)
    {
        using var rtb = new RenderTargetBitmap(new PixelSize(size, size), new Vector(96, 96));
        using (var ctx = rtb.CreateDrawingContext())
            ctx.DrawImage(Logo, new Rect(0, 0, size, size));
        return Encode(rtb);
    }

    /// <summary>Draws a top-right profile badge (work briefcase, clone overlap, or private lock) on an app icon,
    /// leaving bottom-right free for the Paneless badge and bottom-left free for Windows' shortcut arrow.</summary>
    public static RenderTargetBitmap ProfileBadged(Bitmap icon, string? profileKind, int size)
    {
        var rtb = new RenderTargetBitmap(new PixelSize(size, size), new Vector(96, 96));
        using (var ctx = rtb.CreateDrawingContext())
        {
            ctx.DrawImage(icon, new Rect(0, 0, size, size));
            var b = Math.Round(size * (size <= 32 ? 0.44 : 0.38));
            var r = new Rect(size - b, 0, b, b);
            var ring = Math.Max(1.0, size / 40.0);
            ctx.DrawRectangle(Brushes.White, null, r, b * 0.28, b * 0.28);
            var inner = r.Deflate(ring);
            var fill = profileKind switch
            {
                "clone" => Color.Parse("#0D9488"),
                "private" => Color.Parse("#7C3AED"),
                _ => Color.Parse("#E8710A"),
            };
            ctx.DrawRectangle(new SolidColorBrush(fill), null, inner, b * 0.22, b * 0.22);

            var stroke = Math.Max(1.0, inner.Width * 0.10);
            var whitePen = new Pen(Brushes.White, stroke);
            if (profileKind == "clone")
            {
                var sq = inner.Width * 0.40;
                var off = inner.Width * 0.16;
                var x0 = inner.X + (inner.Width - sq - off) / 2;
                var y0 = inner.Y + (inner.Height - sq - off) / 2;
                ctx.DrawRectangle(null, whitePen, new Rect(x0, y0, sq, sq), sq * 0.2, sq * 0.2);
                ctx.DrawRectangle(Brushes.White, null, new Rect(x0 + off, y0 + off, sq, sq), sq * 0.2, sq * 0.2);
            }
            else if (profileKind == "private")
            {
                var bw = inner.Width * 0.52;
                var bh = inner.Height * 0.38;
                var bx = inner.X + (inner.Width - bw) / 2;
                var by = inner.Y + inner.Height * 0.46;
                ctx.DrawRectangle(Brushes.White, null, new Rect(bx, by, bw, bh), bw * 0.16, bw * 0.16);
                var sw = bw * 0.62;
                var sh = inner.Height * 0.26;
                ctx.DrawRectangle(null, whitePen, new Rect(bx + (bw - sw) / 2, by - sh * 0.72, sw, sh), sw * 0.45, sw * 0.45);
            }
            else
            {
                var pad = inner.Width * 0.22;
                var bw = inner.Width - 2 * pad;
                var bh = bw * 0.68;
                var bx = inner.X + pad;
                var by = inner.Y + (inner.Height - bh) * 0.60;
                ctx.DrawRectangle(Brushes.White, null, new Rect(bx, by, bw, bh), bw * 0.14, bw * 0.14);
                var hw = bw * 0.44;
                var hh = bh * 0.36;
                ctx.DrawRectangle(null, whitePen, new Rect(bx + (bw - hw) / 2, by - hh * 0.72, hw, hh), hw * 0.2, hw * 0.2);
            }
        }
        return rtb;
    }

    static RenderTargetBitmap Badged(Bitmap icon, int size)
    {
        var rtb = new RenderTargetBitmap(new PixelSize(size, size), new Vector(96, 96));
        using (var ctx = rtb.CreateDrawingContext())
        {
            ctx.DrawImage(icon, new Rect(0, 0, size, size));
            // Small sizes get a bigger badge, or it would be a speck.
            var b = Math.Round(size * (size <= 32 ? 0.56 : 0.42));
            var r = new Rect(size - b, size - b, b, b);
            var ring = Math.Max(1, size / 40.0);
            ctx.DrawRectangle(Brushes.White, null, r, b * 0.24, b * 0.24);
            ctx.DrawImage(Logo, r.Deflate(ring));
        }
        return rtb;
    }

    /// <summary>A coloured rounded square with the name's first letter.</summary>
    public static RenderTargetBitmap LetterTile(string name, int size)
    {
        var letter = name.Trim().FirstOrDefault(char.IsLetterOrDigit);
        var text = letter == default ? "?" : char.ToUpper(letter, CultureInfo.CurrentCulture).ToString();
        Color[] colours = [Color.Parse("#4f8cff"), Color.Parse("#2bb673"), Color.Parse("#f5a524"), Color.Parse("#e5484d"), Color.Parse("#8e6cef"), Color.Parse("#12a5b8")];
        var colour = colours[(int)((uint)name.Aggregate(17, (h, c) => h * 31 + c) % colours.Length)];
        var rtb = new RenderTargetBitmap(new PixelSize(size, size), new Vector(96, 96));
        using (var ctx = rtb.CreateDrawingContext())
        {
            ctx.DrawRectangle(new SolidColorBrush(colour), null, new Rect(0, 0, size, size), size * 0.22, size * 0.22);
            var ft = new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                new Typeface(FontFamily.Default, FontStyle.Normal, FontWeight.SemiBold), size * 0.56, Brushes.White);
            ctx.DrawText(ft, new Point((size - ft.Width) / 2, (size - ft.Height) / 2));
        }
        return rtb;
    }

    static byte[] Encode(Bitmap bmp)
    {
        using var ms = new MemoryStream();
#pragma warning disable CS0618   // PNG is what the old overload writes, and what an icon file needs
        bmp.Save(ms);
#pragma warning restore CS0618
        return ms.ToArray();
    }

    /// <summary>Deletes its pictures (when the remote app is removed).</summary>
    public static void Delete(string id)
    {
        _cache.Remove(id);
        try { File.Delete(RemoteAppStore.IconPng(id)); } catch { }
        try { File.Delete(RemoteAppStore.IconIco(id)); } catch { }
        try { File.Delete(RemoteAppStore.IconBadgedPng(id)); } catch { }
    }
}
