using Paneless.App.Services;
using Paneless.Core;
using Xunit;

namespace Paneless.Tests;

public sealed class ScrollScreenshotTests
{
    static RgbaImage MakeSyntheticFrame(
        int width,
        int height,
        int headerH,
        int footerH,
        int scrollOffsetY,
        bool scrollbarNoise = false)
    {
        var pixels = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var off = (y * width + x) * 4;
                byte r, g, b;
                if (y < headerH)
                {
                    r = (byte)(30 + (x * 7 + y * 3) % 40);
                    g = 60;
                    b = 140;
                }
                else if (y >= height - footerH)
                {
                    r = 40;
                    g = (byte)(90 + (x * 5 + (y - (height - footerH)) * 2) % 30);
                    b = 50;
                }
                else
                {
                    var docY = y - headerH + scrollOffsetY;
                    // Distinct non-periodic multi-frequency pattern per row and column.
                    var band = docY / 17;
                    r = (byte)((docY * 13 + band * 53 + x * 3) % 251);
                    g = (byte)((docY * 29 + (docY * docY) % 97 + x * 5) % 241);
                    b = (byte)((docY * 41 + band * 19 + x * 7) % 233);
                }

                if (scrollbarNoise && x >= width - Math.Max(2, width / 50))
                {
                    r = 250;
                    g = 250;
                    b = 250;
                }

                pixels[off] = r;
                pixels[off + 1] = g;
                pixels[off + 2] = b;
                pixels[off + 3] = 255;
            }
        }
        return new RgbaImage(width, height, pixels);
    }

    [Fact]
    public void ScrollStitcher_StitchesPagesWithStickyHeaderAndFooter()
    {
        const int w = 200, h = 300, header = 40, footer = 30, shift = 120;
        var f0 = MakeSyntheticFrame(w, h, header, footer, 0);
        var f1 = MakeSyntheticFrame(w, h, header, footer, shift);
        var f2 = MakeSyntheticFrame(w, h, header, footer, shift * 2);

        var stitcher = new ScrollStitcher();
        Assert.Equal(ScrollStepStatus.Initial, stitcher.AddFrame(f0).Status);

        var r1 = stitcher.AddFrame(f1);
        Assert.Equal(ScrollStepStatus.Added, r1.Status);
        Assert.Equal(shift, r1.ShiftY);
        Assert.Equal(header, r1.StickyTop);
        Assert.Equal(footer, r1.StickyBottom);

        var r2 = stitcher.AddFrame(f2);
        Assert.Equal(ScrollStepStatus.Added, r2.Status);
        Assert.Equal(shift, r2.ShiftY);
        Assert.Equal(3, stitcher.FramesStitched);
        Assert.Equal(h + shift * 2, stitcher.TotalHeight);

        var result = stitcher.Build();
        Assert.Equal(w, result.Width);
        Assert.Equal(h + shift * 2, result.Height);

        // Build exact expected stitched frame: header (0..header) + body (0..bodyH) + footer.
        var bodyH = result.Height - header - footer;
        for (var y = 0; y < result.Height; y++)
        {
            byte[] srcPixels;
            int srcY;
            if (y < header)
            {
                srcPixels = f0.Pixels;
                srcY = y;
            }
            else if (y < header + bodyH)
            {
                var docY = y - header;
                var expected = MakeSyntheticFrame(w, h, header, footer, docY);
                srcPixels = expected.Pixels;
                srcY = header;
            }
            else
            {
                srcPixels = f2.Pixels;
                srcY = h - footer + (y - (header + bodyH));
            }

            var outOff = (y * w + 50) * 4;
            var expOff = (srcY * w + 50) * 4;
            Assert.Equal(srcPixels[expOff], result.Pixels[outOff]);
            Assert.Equal(srcPixels[expOff + 1], result.Pixels[outOff + 1]);
            Assert.Equal(srcPixels[expOff + 2], result.Pixels[outOff + 2]);
        }
    }

    [Fact]
    public void ScrollStitcher_DetectsEndOfContentEvenWithScrollbarNoise()
    {
        var f0 = MakeSyntheticFrame(200, 300, 32, 24, 100, scrollbarNoise: false);
        var f1 = MakeSyntheticFrame(200, 300, 32, 24, 100, scrollbarNoise: true);

        var stitcher = new ScrollStitcher();
        Assert.Equal(ScrollStepStatus.Initial, stitcher.AddFrame(f0).Status);
        var res = stitcher.AddFrame(f1);
        Assert.Equal(ScrollStepStatus.EndOfContent, res.Status);
        Assert.Equal(1, stitcher.FramesStitched);
    }

    [Fact]
    public void ScrollStitcher_RejectsDimensionMismatchAndNoOverlap()
    {
        var f0 = MakeSyntheticFrame(200, 300, 20, 20, 0);
        var wrongSize = MakeSyntheticFrame(240, 300, 20, 20, 100);
        var farAway = MakeSyntheticFrame(200, 300, 20, 20, 950);

        var stitcher = new ScrollStitcher();
        stitcher.AddFrame(f0);
        Assert.Equal(ScrollStepStatus.DimensionMismatch, stitcher.AddFrame(wrongSize).Status);
        Assert.Equal(ScrollStepStatus.NoOverlap, stitcher.AddFrame(farAway).Status);
    }

    [Fact]
    public void ScrollStitcher_RespectsMaxHeightCap()
    {
        var stitcher = new ScrollStitcher(maxHeight: 1100);
        for (var i = 0; i < 10; i++)
        {
            var res = stitcher.AddFrame(MakeSyntheticFrame(200, 400, 24, 24, i * 160));
            if (res.Status == ScrollStepStatus.HeightLimitReached)
                break;
        }
        var built = stitcher.Build();
        Assert.True(built.Height <= 1100);
        Assert.True(built.Height > 400);
    }

    [Fact]
    public void ScreenshotService_PngEncodeDecodeRoundTrip()
    {
        var src = MakeSyntheticFrame(64, 48, 8, 8, 12);
        var png = ScreenshotService.EncodePng(src);
        Assert.True(png.Length > 16);
        Assert.Equal((byte)0x89, png[0]);
        Assert.Equal((byte)'P', png[1]);

        var decoded = ScreenshotService.DecodePng(png);
        Assert.NotNull(decoded);
        Assert.Equal(src.Width, decoded!.Width);
        Assert.Equal(src.Height, decoded.Height);
        Assert.Equal(src.Pixels, decoded.Pixels);
    }

    [Fact]
    public void AdbClient_ParseSurfaceFlingerDisplayId_ResolvesPhysicalAndVirtualDisplays()
    {
        const string dump = """
            Display 4619827259835644672 (HWC display 0):
              per-frame metadata: supported
              model name: "Built-in Screen"
              layerStack: 0
              orientation: 0

            Display 11529215050235899651 (HWC display 1):
              model name: "Virtual Display"
              layerStack: 2
              orientation: 0

            Virtual Display 9223372036854775809:
              layerStack=3
            """;

        Assert.Equal("4619827259835644672", AdbClient.ParseSurfaceFlingerDisplayId(dump, 0));
        Assert.Equal("11529215050235899651", AdbClient.ParseSurfaceFlingerDisplayId(dump, 2));
        Assert.Equal("9223372036854775809", AdbClient.ParseSurfaceFlingerDisplayId(dump, 3));
        Assert.Null(AdbClient.ParseSurfaceFlingerDisplayId(dump, 99));
    }
}
