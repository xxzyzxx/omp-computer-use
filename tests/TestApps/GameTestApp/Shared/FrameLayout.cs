namespace GameTestApp;

/// <summary>
/// Where the test game draws what tests read from its pixels, in client pixels of a client area
/// <c>width</c> x <c>height</c>. Every length is a multiple of the cell pitch <c>width / CellsAcross</c>, so the
/// layout scales with the image: a decoder needs no size hint and finds every cell at the same fraction of the
/// image width, also after the server downscales the capture to a 1568-pixel long edge.
///
/// The strip: <see cref="MarkerCells"/> fixed marker cells, then the frame number (32 bits), the frame's QPC
/// time in milliseconds (40 bits) and a check byte, most significant bit first, white = 1, black = 0, one row of
/// square cells, each cell <see cref="StripHeightCells"/> cells tall, starting one cell from the top-left corner.
/// Black and white cells of at least 8 pixels before downscaling survive JPEG compression; the check byte
/// rejects a misread.
/// This file is compiled into the game and, as a link, into the integration tests.
/// </summary>
public static class FrameLayout
{
    public const int CellsAcross = 100;
    public const int MarkerCells = 8, FrameBits = 32, TimeBits = 40, CheckBits = 8;
    public const int StripCells = MarkerCells + FrameBits + TimeBits + CheckBits;
    public const double StripLeftCells = 1, StripTopCells = 1, StripHeightCells = 2;

    /// <summary>The marker, left to right (1 = white).</summary>
    public static readonly bool[] Marker = { true, false, true, true, false, false, true, false };

    /// <summary>The reaction square: up colour (key released) and down colour (key held), RGB.</summary>
    public static readonly (byte R, byte G, byte B) ReactionUp = (220, 40, 40), ReactionDown = (40, 220, 40);

    /// <summary>Default reaction key: Space (scan code 0x39).</summary>
    public const int DefaultReactionScanCode = 0x39;

    /// <summary>
    /// The change panel's two colours, RGB: it shows the first until the panel key goes down, switches a fixed delay later
    /// and back on the next press. Their luminances differ by about 70 of 255, far above any grid's change threshold.
    /// </summary>
    public static readonly (byte R, byte G, byte B) PanelA = (60, 90, 200), PanelB = (230, 160, 30);

    /// <summary>The static panel's colour: it never changes, also over the detailed scene.</summary>
    public static readonly (byte R, byte G, byte B) StaticPanel = (180, 180, 190);

    /// <summary>Default panel key: P (scan code 0x19).</summary>
    public const int DefaultPanelScanCode = 0x19;

    /// <summary>Default delay from the panel key going down to the change panel switching colour, in ms.</summary>
    public const int DefaultPanelDelayMs = 300;

    /// <summary>
    /// The change panel, right of the scene's middle: 19 % of the width, 30 % of the height. Drawn above the moving bar, the
    /// grid, the click marker and the detail, so nothing but the panel key changes it.
    /// </summary>
    public static (double X, double Y, double W, double H) ChangePanelRect(double width, double height)
        => (0.78 * width, 0.12 * height, 0.19 * width, 0.30 * height);

    /// <summary>The static panel, below the change panel and the same size; nothing ever changes it.</summary>
    public static (double X, double Y, double W, double H) StaticPanelRect(double width, double height)
        => (0.78 * width, 0.50 * height, 0.19 * width, 0.30 * height);

    public static double Cell(double width) => width / CellsAcross;

    /// <summary>Left, top, width and height of strip cell <paramref name="index"/>.</summary>
    public static (double X, double Y, double W, double H) StripCell(int index, double width)
    {
        var c = Cell(width);
        return ((StripLeftCells + index) * c, StripTopCells * c, c, StripHeightCells * c);
    }

    /// <summary>The reaction square in the bottom-left corner: eight cells a side, one cell from the edges.</summary>
    public static (double X, double Y, double Size) ReactionSquare(double width, double height)
    {
        var c = Cell(width);
        return (c, height - 9 * c, 8 * c);
    }

    /// <summary>Strip bits of one frame: marker, frame number, time and check byte.</summary>
    public static bool[] Encode(uint frame, long timeMs)
    {
        var bits = new bool[StripCells];
        Marker.CopyTo(bits, 0);
        var i = MarkerCells;
        for (var b = FrameBits - 1; b >= 0; b--) bits[i++] = ((frame >> b) & 1) != 0;
        for (var b = TimeBits - 1; b >= 0; b--) bits[i++] = ((timeMs >> b) & 1) != 0;
        var check = Check(frame, timeMs);
        for (var b = CheckBits - 1; b >= 0; b--) bits[i++] = ((check >> b) & 1) != 0;
        return bits;
    }

    /// <summary>Inverse of <see cref="Encode"/>: false when the marker or the check byte does not match.</summary>
    public static bool TryDecode(IReadOnlyList<bool> bits, out uint frame, out long timeMs)
    {
        frame = 0;
        timeMs = 0;
        if (bits.Count != StripCells) return false;
        for (var m = 0; m < MarkerCells; m++)
        {
            if (bits[m] != Marker[m]) return false;
        }
        var i = MarkerCells;
        for (var b = 0; b < FrameBits; b++) frame = (frame << 1) | (bits[i++] ? 1u : 0u);
        for (var b = 0; b < TimeBits; b++) timeMs = (timeMs << 1) | (bits[i++] ? 1L : 0L);
        var check = 0;
        for (var b = 0; b < CheckBits; b++) check = (check << 1) | (bits[i++] ? 1 : 0);
        return check == Check(frame, timeMs);
    }

    /// <summary>The 40-bit millisecond value a QPC reading is stamped with.</summary>
    public static long StampMs(long qpc, long frequency) => (long)((decimal)qpc * 1000 / frequency) & ((1L << TimeBits) - 1);

    private static int Check(uint frame, long timeMs)
    {
        var x = 0xA5;
        for (var b = 0; b < 4; b++) x ^= (int)(frame >> (8 * b)) & 0xFF;
        for (var b = 0; b < 5; b++) x ^= (int)(timeMs >> (8 * b)) & 0xFF;
        return x;
    }
}
