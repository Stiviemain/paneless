namespace Paneless.Core;

/// <summary>Top-down RGBA8888 pixel buffer (4 bytes per pixel).</summary>
public sealed record RgbaImage(int Width, int Height, byte[] Pixels);

public enum ScrollStepStatus
{
    Initial,
    Added,
    EndOfContent,
    DimensionMismatch,
    NoOverlap,
    HeightLimitReached,
}

public sealed record ScrollStepResult(ScrollStepStatus Status, int ShiftY, int TotalHeight, int StickyTop, int StickyBottom);

/// <summary>Pure-.NET vertical scrolling screenshot stitcher. Detects sticky top/bottom bars, finds the vertical
/// shift between consecutive frames using coarse-to-fine row-signature MAD matching, trims duplicated sticky footers,
/// and builds a single continuous RGBA image.</summary>
public sealed class ScrollStitcher
{
    sealed record Slice(RgbaImage Image, int SrcY, int Height);

    const int SampleColumns = 36;
    const double StickyRowThreshold = 2.5;
    const double EndOfContentThreshold = 2.0;
    const double MaxOverlapMad = 15.0;

    readonly int _maxHeight;
    readonly List<Slice> _slices = [];
    RgbaImage? _prev;
    byte[]? _prevSig;
    int _totalHeight;

    public ScrollStitcher(int maxHeight = 24_000)
    {
        _maxHeight = Math.Max(1024, maxHeight);
    }

    public int FramesCaptured { get; private set; }
    public int FramesStitched { get; private set; }
    public int TotalHeight => _totalHeight;
    public int Width { get; private set; }

    public ScrollStepResult AddFrame(RgbaImage frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (frame.Width <= 0 || frame.Height <= 0 || frame.Pixels.Length < frame.Width * frame.Height * 4)
            throw new ArgumentException("Invalid RGBA image dimensions or buffer length.", nameof(frame));

        FramesCaptured++;
        if (_prev == null)
        {
            Width = frame.Width;
            var initialH = Math.Min(frame.Height, _maxHeight);
            _slices.Add(new Slice(frame, 0, initialH));
            _prev = frame;
            _prevSig = ComputeSignatures(frame);
            _totalHeight = initialH;
            FramesStitched = 1;
            return new ScrollStepResult(ScrollStepStatus.Initial, 0, _totalHeight, 0, 0);
        }

        if (frame.Width != _prev.Width || frame.Height != _prev.Height)
            return new ScrollStepResult(ScrollStepStatus.DimensionMismatch, 0, _totalHeight, 0, 0);

        var h = frame.Height;
        var currSig = ComputeSignatures(frame);
        var prevSig = _prevSig!;

        var maxTop = (int)(h * 0.35);
        var stickyTop = 0;
        while (stickyTop < maxTop && RowMad(prevSig, stickyTop, currSig, stickyTop) <= StickyRowThreshold)
            stickyTop++;

        var maxBottom = (int)(h * 0.30);
        var stickyBottom = 0;
        while (stickyBottom < maxBottom && RowMad(prevSig, h - 1 - stickyBottom, currSig, h - 1 - stickyBottom) <= StickyRowThreshold)
            stickyBottom++;

        var bandTop = stickyTop;
        var bandBottom = h - stickyBottom;
        var bandH = bandBottom - bandTop;
        if (bandH < Math.Max(64, h / 5))
        {
            stickyTop = 0;
            stickyBottom = 0;
            bandTop = 0;
            bandBottom = h;
            bandH = h;
        }

        // End-of-content check (dy == 0 across the scrollable band).
        if (SampleBandMad(prevSig, bandTop, currSig, bandTop, bandH, 28) <= EndOfContentThreshold)
            return new ScrollStepResult(ScrollStepStatus.EndOfContent, 0, _totalHeight, stickyTop, stickyBottom);

        var minShift = Math.Max(8, bandH / 40);
        var minOverlap = Math.Max(32, bandH / 6);
        var maxShift = bandH - minOverlap;
        if (maxShift < minShift)
            return new ScrollStepResult(ScrollStepStatus.NoOverlap, 0, _totalHeight, stickyTop, stickyBottom);

        // Coarse pass: step by 2 px across 24 evenly-spaced rows.
        Span<(int Dy, double Mad)> top = stackalloc (int, double)[8];
        var topCount = 0;
        for (var dy = minShift; dy <= maxShift; dy += 2)
        {
            var overlap = bandH - dy;
            var mad = SampleBandMad(prevSig, bandTop + dy, currSig, bandTop, overlap, 24);
            if (topCount < top.Length)
            {
                top[topCount++] = (dy, mad);
            }
            else
            {
                var worstIdx = 0;
                for (var k = 1; k < top.Length; k++)
                    if (top[k].Mad > top[worstIdx].Mad) worstIdx = k;
                if (mad < top[worstIdx].Mad)
                    top[worstIdx] = (dy, mad);
            }
        }

        // Fine pass: evaluate dy +/- 3 around the best coarse candidates every 2nd row across the overlap.
        var bestDy = -1;
        var bestMad = double.MaxValue;
        var evaluated = new HashSet<int>();
        var candidates = new List<(int Dy, double Mad)>(topCount * 7);

        for (var c = 0; c < topCount; c++)
        {
            for (var delta = -3; delta <= 3; delta++)
            {
                var dy = Math.Clamp(top[c].Dy + delta, minShift, maxShift);
                if (!evaluated.Add(dy)) continue;
                var overlap = bandH - dy;
                var mad = DenseOverlapMad(prevSig, bandTop + dy, currSig, bandTop, overlap);
                candidates.Add((dy, mad));
                if (mad < bestMad)
                {
                    bestMad = mad;
                    bestDy = dy;
                }
            }
        }

        if (bestDy < 0 || bestMad > MaxOverlapMad)
            return new ScrollStepResult(ScrollStepStatus.NoOverlap, 0, _totalHeight, stickyTop, stickyBottom);

        // Among candidates essentially tied with bestMad, prefer smaller dy (larger overlap) to resist flat strips.
        foreach (var (dy, mad) in candidates)
        {
            if (mad <= bestMad + 0.5 && dy < bestDy)
                bestDy = dy;
        }

        // Trim the previous frame's sticky footer before appending the new content + new footer.
        var footerTrim = h - bandBottom;
        if (footerTrim > 0 && _slices.Count > 0)
        {
            var last = _slices[^1];
            var trim = Math.Min(footerTrim, last.Height);
            if (trim > 0)
            {
                if (trim == last.Height)
                    _slices.RemoveAt(_slices.Count - 1);
                else
                    _slices[^1] = last with { Height = last.Height - trim };
                _totalHeight -= trim;
            }
        }

        var srcY = bandBottom - bestDy;
        var addH = h - srcY;
        var hitLimit = false;
        if (_totalHeight + addH > _maxHeight)
        {
            addH = Math.Max(0, _maxHeight - _totalHeight);
            hitLimit = true;
            if (addH == 0)
                return new ScrollStepResult(ScrollStepStatus.HeightLimitReached, 0, _totalHeight, stickyTop, stickyBottom);
        }

        _slices.Add(new Slice(frame, srcY, addH));
        _totalHeight += addH;
        _prev = frame;
        _prevSig = currSig;
        FramesStitched++;

        return new ScrollStepResult(
            hitLimit ? ScrollStepStatus.HeightLimitReached : ScrollStepStatus.Added,
            bestDy,
            _totalHeight,
            stickyTop,
            stickyBottom);
    }

    public RgbaImage Build()
    {
        if (_prev == null || _totalHeight <= 0)
            return new RgbaImage(0, 0, []);

        var stride = Width * 4;
        var output = new byte[stride * _totalHeight];
        var dstRow = 0;
        foreach (var slice in _slices)
        {
            var bytes = slice.Height * stride;
            Buffer.BlockCopy(slice.Image.Pixels, slice.SrcY * stride, output, dstRow * stride, bytes);
            dstRow += slice.Height;
        }
        return new RgbaImage(Width, _totalHeight, output);
    }

    static byte[] ComputeSignatures(RgbaImage img)
    {
        var sig = new byte[img.Height * SampleColumns * 3];
        var xStart = Math.Max(0, (int)Math.Round(img.Width * 0.03));
        var xEnd = Math.Max(xStart + 1, (int)Math.Round(img.Width * 0.95));
        var xSpan = Math.Max(1, xEnd - xStart);
        var stride = img.Width * 4;
        Span<int> cols = stackalloc int[SampleColumns];
        for (var i = 0; i < SampleColumns; i++)
            cols[i] = Math.Clamp(xStart + i * xSpan / Math.Max(1, SampleColumns - 1), 0, img.Width - 1);

        for (var y = 0; y < img.Height; y++)
        {
            var rowBase = y * stride;
            var sigBase = y * SampleColumns * 3;
            for (var i = 0; i < SampleColumns; i++)
            {
                var px = rowBase + cols[i] * 4;
                var s = sigBase + i * 3;
                sig[s] = img.Pixels[px];
                sig[s + 1] = img.Pixels[px + 1];
                sig[s + 2] = img.Pixels[px + 2];
            }
        }
        return sig;
    }

    static double RowMad(byte[] sigA, int rowA, byte[] sigB, int rowB)
    {
        const int rowWidth = SampleColumns * 3;
        var aOff = rowA * rowWidth;
        var bOff = rowB * rowWidth;
        long sum = 0;
        for (var i = 0; i < rowWidth; i++)
            sum += Math.Abs(sigA[aOff + i] - sigB[bOff + i]);
        return (double)sum / rowWidth;
    }

    static double SampleBandMad(byte[] sigA, int startA, byte[] sigB, int startB, int height, int samples)
    {
        if (height <= 0) return double.MaxValue;
        var count = Math.Min(height, samples);
        double total = 0;
        for (var i = 0; i < count; i++)
        {
            var off = count == 1 ? 0 : i * (height - 1) / (count - 1);
            total += RowMad(sigA, startA + off, sigB, startB + off);
        }
        return total / count;
    }

    static double DenseOverlapMad(byte[] sigA, int startA, byte[] sigB, int startB, int height)
    {
        if (height <= 0) return double.MaxValue;
        double total = 0;
        var count = 0;
        for (var i = 0; i < height; i += 2)
        {
            total += RowMad(sigA, startA + i, sigB, startB + i);
            count++;
        }
        return count > 0 ? total / count : double.MaxValue;
    }
}
