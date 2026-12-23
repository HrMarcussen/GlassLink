using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace GlassLink.Capture;

/// <summary>
/// Shrinks a BGRA picture so that its longer side is at most <c>maxSize</c> pixels (a display's <c>max_size</c>).
/// Area averaging, as OpenCV's INTER_AREA: every source pixel contributes to the output in proportion
/// to the area it covers, so thin lines and small digits fade evenly instead of dropping out. Separable: the source rows
/// of one output row are summed first, then that one row is shrunk, so the work stays in the CPU's cache.
/// One object per display or viewer and one call at a time: it keeps its buffers and tables between pictures.
/// </summary>
public sealed class Downscale
{
    private (int Width, int Height, int MaxSize) _for;
    private (int W, int H) _to;
    private (int From, int To, float Weight)[] _xs = [], _ys = [];
    private float[] _sums = [];                              // the source rows of one output row, added up
    private byte[] _pixels = [];

    /// <summary>The scaled picture (tight stride), or null if the picture already fits. The buffer is used again by the
    /// next call.</summary>
    public (byte[] Pixels, int Width, int Height)? Fit(ReadOnlySpan<byte> bgra, int width, int height, int stride, int maxSize)
    {
        var longest = Math.Max(width, height);
        if (maxSize <= 0 || longest <= maxSize)
        {
            return null;
        }

        if (_for != (width, height, maxSize))
        {
            var scale = maxSize / (double)longest;
            // whole 16-pixel blocks: the DU's JPEG decoder refuses 4:2:0 pictures of other sizes (#27)
            // down, so the result never exceeds max_size (rounding 1080 up gave 1088, larger than a 1080p screen) (#62)
            _to = (Math.Max(16, (int)(width * scale / 16) * 16), Math.Max(16, (int)(height * scale / 16) * 16));
            (_xs, _ys) = (Weights(width, _to.W), Weights(height, _to.H));
            (_sums, _pixels) = (new float[width * 4], new byte[_to.W * _to.H * 4]);
            _for = (width, height, maxSize);
        }

        var next = 0;
        for (var y = 0; y < _to.H; y++)
        {
            Array.Clear(_sums);
            for (; next < _ys.Length && _ys[next].To == y; next++)
            {
                AddRow(bgra.Slice(_ys[next].From * stride, width * 4), _ys[next].Weight, _sums);
            }

            ShrinkRow(_sums, _xs, _pixels.AsSpan(y * _to.W * 4, _to.W * 4));
        }

        return (_pixels, _to.W, _to.H);
    }

    /// <summary>sums += row * weight, as many values at once as the CPU can.</summary>
    private static void AddRow(ReadOnlySpan<byte> row, float weight, Span<float> sums)
    {
        var i = 0;
        if (Vector.IsHardwareAccelerated)
        {
            var (step, n) = (Vector<byte>.Count, Vector<float>.Count);
            var by = new Vector<float>(weight);
            for (; i <= row.Length - step; i += step)
            {
                Vector.Widen(new Vector<byte>(row[i..]), out var low, out var high);
                Vector.Widen(low, out var a, out var b);
                Vector.Widen(high, out var c, out var d);
                var to = sums.Slice(i, step);
                Add(a, to);
                Add(b, to[n..]);
                Add(c, to[(2 * n)..]);
                Add(d, to[(3 * n)..]);
            }

            void Add(Vector<uint> values, Span<float> to) => (new Vector<float>(to) + Vector.ConvertToSingle(values) * by).CopyTo(to);
        }

        for (; i < row.Length; i++)
        {
            sums[i] += row[i] * weight;
        }
    }

    /// <summary>One row of sums shrunk to the output's pixels: the four colours of a pixel together.</summary>
    private static void ShrinkRow(ReadOnlySpan<float> sums, ReadOnlySpan<(int From, int To, float Weight)> xs, Span<byte> row)
    {
        var source = MemoryMarshal.Cast<float, Vector128<float>>(sums);
        var target = MemoryMarshal.Cast<byte, uint>(row);
        var half = Vector128.Create(0.5f);
        var i = 0;
        for (var x = 0; x < target.Length; x++)
        {
            var pixel = half;                                // rounded to the nearest value
            for (; i < xs.Length && xs[i].To == x; i++)
            {
                pixel += source[xs[i].From] * xs[i].Weight;
            }

            var whole = Vector128.ConvertToInt32(pixel);     // 0..255: the shares of one pixel add up to 1
            target[x] = Vector128.Narrow(Vector128.Narrow(whole, whole).AsUInt16(), default).AsUInt32()[0];
        }
    }

    /// <summary>For every source index along one axis: the output index it lands in and the share of that output
    /// pixel it makes up (a source pixel straddling two output pixels appears twice). Shares of one output sum to 1;
    /// in the order of the output.</summary>
    private static (int From, int To, float Weight)[] Weights(int source, int target)
    {
        var list = new List<(int, int, float)>(source + target);
        var ratio = source / (double)target;                   // source pixels per output pixel
        for (var to = 0; to < target; to++)
        {
            var (start, end) = (to * ratio, (to + 1) * ratio);
            for (var from = (int)start; from < Math.Min(source, Math.Ceiling(end)); from++)
            {
                var overlap = Math.Min(end, from + 1) - Math.Max(start, from);
                if (overlap > 1e-9)
                {
                    list.Add((from, to, (float)(overlap / ratio)));
                }
            }
        }

        return [.. list];
    }
}
