using System.Drawing;
using System.Runtime.Intrinsics;

namespace PlaywrightWindows.Mcp.Core;

/// <summary>
/// Area-averaging resampler from a region of BGRA pixels (a mapped capture texture, rows any pitch apart) straight
/// into an output buffer, so a game frame is read once and never copied to a full-size bitmap first. Each output
/// pixel is the mean of the source area it covers, weighted by overlap, which is what a box filter does when
/// shrinking and gives fractional coverage at the edges; at equal sizes it is a plain copy. Alpha is set opaque:
/// the image is what the window shows on screen. Output rows are split into bands that run in parallel; the
/// weight tables and the per-band accumulators are kept and reused while the sizes stay the same.
/// </summary>
public sealed unsafe class FrameScaler
{
    private const int WeightBits = 14, Total = 1 << WeightBits;
    private const int RowShift = 6; // vertical sums are 14-bit weighted; keep 8 fractional bits for the horizontal pass
    private const int FinalShift = 2 * WeightBits - RowShift;
    private const uint Opaque = 0xFF000000;

    private readonly int _bands = Math.Clamp(Environment.ProcessorCount, 1, 8);
    private readonly Action<int> _runBand;
    private AxisPlan? _xPlan, _yPlan;
    private Vector128<uint>[][] _accumulators = Array.Empty<Vector128<uint>[]>();
    private Vector128<uint>[] _regionAccumulator = Array.Empty<Vector128<uint>>();

    // The job of the running Scale call, read by the band workers.
    private byte* _source, _destination;
    private int _sourceStride, _destinationStride, _sourceWidth, _width, _height, _bandCount;

    public FrameScaler() => _runBand = RunBand;

    /// <summary>
    /// Scales <paramref name="sourceWidth"/> x <paramref name="sourceHeight"/> pixels at <paramref name="source"/> into
    /// <paramref name="width"/> x <paramref name="height"/> pixels at <paramref name="destination"/>.
    /// </summary>
    public void Scale(byte* source, int sourceStride, int sourceWidth, int sourceHeight, byte* destination, int destinationStride, int width, int height)
    {
        if (sourceWidth <= 0 || sourceHeight <= 0 || width <= 0 || height <= 0) return;
        if (sourceWidth == width && sourceHeight == height)
        {
            Copy(source, sourceStride, destination, destinationStride, width, height);
            return;
        }
        _xPlan = AxisPlan.For(_xPlan, sourceWidth, width);
        _yPlan = AxisPlan.For(_yPlan, sourceHeight, height);
        _bandCount = Math.Min(_bands, height);
        if (_accumulators.Length < _bandCount || _accumulators[0].Length < sourceWidth)
        {
            _accumulators = new Vector128<uint>[_bands][];
            for (var i = 0; i < _bands; i++) _accumulators[i] = new Vector128<uint>[sourceWidth];
        }
        _source = source;
        _destination = destination;
        (_sourceStride, _sourceWidth, _destinationStride, _width, _height) = (sourceStride, sourceWidth, destinationStride, width, height);
        if (_bandCount == 1) RunBand(0);
        else Parallel.For(0, _bandCount, _runBand);
    }

    /// <summary>
    /// The source pixels that output <paramref name="output"/> of a <paramref name="sourceWidth"/> x
    /// <paramref name="sourceHeight"/> to <paramref name="width"/> x <paramref name="height"/> scale reads: what a caller of
    /// <see cref="ScaleRegion"/> has to provide.
    /// </summary>
    public Rectangle SourceRect(int sourceWidth, int sourceHeight, int width, int height, Rectangle output)
    {
        _xPlan = AxisPlan.For(_xPlan, sourceWidth, width);
        _yPlan = AxisPlan.For(_yPlan, sourceHeight, height);
        var x = _xPlan;
        var y = _yPlan;
        return Rectangle.FromLTRB(x.First[output.Left], y.First[output.Top],
            x.First[output.Right - 1] + x.Count[output.Right - 1], y.First[output.Bottom - 1] + y.Count[output.Bottom - 1]);
    }

    /// <summary>
    /// Only the pixels in <paramref name="output"/> of the scale <see cref="Scale"/> would produce, identical to those
    /// pixels of the whole output, written to <paramref name="destination"/> (the output's top-left pixel, rows
    /// <paramref name="destinationStride"/> apart). <paramref name="source"/> is the source's pixel (0, 0); only the pixels
    /// of <see cref="SourceRect"/> are read, so it may be a pointer moved back from a buffer that holds just those. One
    /// thread and no allocation once the sizes are planned: a frame watcher calls it for a small region about thirty
    /// times a second.
    /// </summary>
    public void ScaleRegion(byte* source, int sourceStride, int sourceWidth, int sourceHeight, byte* destination, int destinationStride,
        int width, int height, Rectangle output)
    {
        if (output.Width <= 0 || output.Height <= 0) return;
        var span = SourceRect(sourceWidth, sourceHeight, width, height, output);
        if (_regionAccumulator.Length < span.Width) _regionAccumulator = new Vector128<uint>[span.Width];
        fixed (Vector128<uint>* acc = _regionAccumulator)
        {
            for (var row = output.Top; row < output.Bottom; row++)
            {
                ScaleRow(source, sourceStride, span.Left, span.Width, acc - span.Left, row, output.Left, output.Right,
                    (uint*)(destination + (long)(row - output.Top) * destinationStride) - output.Left);
            }
        }
    }

    private void RunBand(int band)
    {
        var first = band * _height / _bandCount;
        var last = (band + 1) * _height / _bandCount;
        fixed (Vector128<uint>* acc = _accumulators[band])
        {
            for (var row = first; row < last; row++)
            {
                ScaleRow(_source, _sourceStride, 0, _sourceWidth, acc, row, 0, _width, (uint*)(_destination + (long)row * _destinationStride));
            }
        }
    }

    /// <summary>
    /// Output row <paramref name="row"/>, columns [<paramref name="firstColumn"/>, <paramref name="endColumn"/>), from source
    /// columns [<paramref name="firstSource"/>, +<paramref name="sourceColumns"/>). <paramref name="acc"/> and
    /// <paramref name="dst"/> are indexed by source and output column.
    /// </summary>
    private void ScaleRow(byte* source, int sourceStride, int firstSource, int sourceColumns, Vector128<uint>* acc, int row,
        int firstColumn, int endColumn, uint* dst)
    {
        var x = _xPlan!;
        var y = _yPlan!;
        var endSource = firstSource + sourceColumns;
        // Vertical pass: the weighted sum of the source rows this output row covers, per source column.
        new Span<Vector128<uint>>(acc + firstSource, sourceColumns).Clear();
        var offset = y.Offset[row];
        for (var k = 0; k < y.Count[row]; k++)
        {
            var weight = (uint)y.Weights[offset + k];
            if (weight == 0) continue;
            var src = (uint*)(source + (long)(y.First[row] + k) * sourceStride);
            for (var c = firstSource; c < endSource; c++)
            {
                acc[c] += Widen(src[c]) * weight;
            }
        }
        for (var c = firstSource; c < endSource; c++)
        {
            acc[c] = Vector128.ShiftRightLogical(acc[c], RowShift);
        }

        // Horizontal pass over the column sums, then rounding back to bytes.
        var round = Vector128.Create(1u << (FinalShift - 1));
        for (var col = firstColumn; col < endColumn; col++)
        {
            var sum = round;
            var wOffset = x.Offset[col];
            var start = x.First[col];
            for (var k = 0; k < x.Count[col]; k++)
            {
                sum += acc[start + k] * (uint)x.Weights[wOffset + k];
            }
            dst[col] = Pack(Vector128.ShiftRightLogical(sum, FinalShift));
        }
    }

    private static void Copy(byte* source, int sourceStride, byte* destination, int destinationStride, int width, int height)
    {
        var bytes = (long)width * 4;
        for (var row = 0; row < height; row++)
        {
            var src = source + (long)row * sourceStride;
            var dst = destination + (long)row * destinationStride;
            Buffer.MemoryCopy(src, dst, bytes, bytes);
            var pixels = (uint*)dst;
            var i = 0;
            if (Vector128.IsHardwareAccelerated)
            {
                var opaque = Vector128.Create(Opaque);
                for (; i + 4 <= width; i += 4)
                {
                    Vector128.Store(Vector128.Load(pixels + i) | opaque, pixels + i);
                }
            }
            for (; i < width; i++) pixels[i] |= Opaque;
        }
    }

    /// <summary>One BGRA pixel as four 32-bit lanes.</summary>
    private static Vector128<uint> Widen(uint pixel)
        => Vector128.WidenLower(Vector128.WidenLower(Vector128.CreateScalarUnsafe(pixel).AsByte()));

    /// <summary>Four lanes of 0..255 back into one opaque BGRA pixel.</summary>
    private static uint Pack(Vector128<uint> lanes)
    {
        var bytes = Vector128.Narrow(Vector128.Narrow(lanes, lanes), Vector128<ushort>.Zero);
        return bytes.AsUInt32().ToScalar() | Opaque;
    }

    /// <summary>
    /// For each output index along one axis: the first source index it covers, how many it covers and their
    /// weights (overlap with the output pixel's source interval, summing to exactly <see cref="Total"/>).
    /// </summary>
    internal sealed class AxisPlan
    {
        public int SourceLength { get; }
        public int Length { get; }
        public int[] First { get; }
        public int[] Count { get; }
        public int[] Offset { get; }
        public int[] Weights { get; }

        private AxisPlan(int sourceLength, int length)
        {
            SourceLength = sourceLength;
            Length = length;
            First = new int[length];
            Count = new int[length];
            Offset = new int[length];
            var ratio = (double)sourceLength / length;
            Weights = new int[length * ((int)Math.Ceiling(ratio) + 2)];
            var next = 0;
            for (var i = 0; i < length; i++)
            {
                var start = i * ratio;
                var end = Math.Min(sourceLength, (i + 1) * ratio);
                var first = Math.Min(sourceLength - 1, (int)Math.Floor(start));
                var last = Math.Clamp((int)Math.Ceiling(end) - 1, first, sourceLength - 1);
                First[i] = first;
                Count[i] = last - first + 1;
                Offset[i] = next;
                // Rounded running totals, so no weight goes negative and they sum to exactly Total.
                var covered = 0.0;
                var assigned = 0;
                for (var k = 0; k < Count[i]; k++)
                {
                    covered += Math.Max(0, Math.Min(end, first + k + 1) - Math.Max(start, first + k)) / (end - start);
                    var cumulative = k == Count[i] - 1 ? Total : Math.Min(Total, (int)Math.Round(covered * Total));
                    Weights[next + k] = cumulative - assigned;
                    assigned = cumulative;
                }
                next += Count[i];
            }
        }

        /// <summary><paramref name="current"/> when it already maps <paramref name="sourceLength"/> onto <paramref name="length"/>, else a new plan.</summary>
        public static AxisPlan For(AxisPlan? current, int sourceLength, int length)
            => current != null && current.SourceLength == sourceLength && current.Length == length ? current : new AxisPlan(sourceLength, length);
    }
}
