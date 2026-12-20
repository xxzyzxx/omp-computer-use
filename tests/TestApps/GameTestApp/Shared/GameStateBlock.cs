using System.Runtime.InteropServices;

namespace GameTestApp;

/// <summary>
/// The test game's state side channel: one block in a named file mapping (<see cref="MappingName"/>), readable
/// without pixels and without UI Automation. The game writes it after every input message it handles and after
/// every frame, under a sequence lock: <see cref="Sequence"/> is odd while a write is in progress, so a reader
/// copies the block and keeps the copy only when the sequence was even and unchanged around the copy. Times are
/// raw QueryPerformanceCounter values (<see cref="QpcFrequency"/> per second), the clock every process on the
/// machine shares, so a test compares them with its own <c>Stopwatch.GetTimestamp()</c>.
/// This file is compiled into the game and, as a link, into the integration tests.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 8)]
public unsafe struct GameStateBlock
{
    public const uint MagicValue = 0x31415447; // "GTA1"
    public const uint CurrentVersion = 2;

    /// <summary>Key slots: the scan code, plus 0x100 for an extended key (E0 prefix).</summary>
    public const int KeySlots = 512;

    /// <summary>The last this many clicks are kept; click n (1-based) is in slot (n - 1) % ClickSlots.</summary>
    public const int ClickSlots = 64;

    /// <summary>The first this many typed UTF-16 units are kept.</summary>
    public const int TextSlots = 1024;

    /// <summary>Win32 class of the game window (what a <c>gameProfiles</c> windowClass matches).</summary>
    public const string WindowClass = "GameTestApp";

    public static string MappingName(int processId) => $"Local\\GameTestApp.{processId}";

    public static int KeySlot(int scanCode, bool extended) => (scanCode & 0xFF) | (extended ? 0x100 : 0);

    public uint Magic;
    public uint Version;
    public long Sequence;
    public long QpcFrequency;

    /// <summary>Frames drawn so far; the strip of frame n encodes n.</summary>
    public long FrameCounter;

    /// <summary>QPC at the start of the last drawn frame; its strip encodes this in milliseconds.</summary>
    public long LastFrameQpc;

    /// <summary><see cref="FrameCounter"/> when the last input message was handled: every later frame was drawn after it.</summary>
    public long LastInputFrame;

    /// <summary>1 while the game window is the foreground window (checked every frame and on activation).</summary>
    public int Foreground;

    /// <summary>Mouse buttons down: bit 0 left, bit 1 right, bit 2 middle.</summary>
    public int Buttons;

    /// <summary>Accumulated relative motion from Raw Input (WM_INPUT), in mouse counts; never the cursor position.</summary>
    public long RawDx, RawDy;

    /// <summary>Relative-motion Raw Input packets received.</summary>
    public long RawMoves;

    /// <summary>
    /// The part of <see cref="RawDx"/>/<see cref="RawDy"/> from packets without a device handle: input injected
    /// with SendInput. A physical mouse has a handle, so a person moving the mouse during a test does not count.
    /// </summary>
    public long InjectedDx, InjectedDy;

    /// <summary>Sum of WM_MOUSEWHEEL deltas: 120 per notch, positive away from the user.</summary>
    public long WheelDelta;

    public long WheelEvents;
    public int ClientWidth, ClientHeight;
    public int ClickCount;

    /// <summary>UTF-16 units received through WM_CHAR so far.</summary>
    public int TextLength;

    /// <summary>1 while the reaction key is down; the reaction square shows it from the next frame.</summary>
    public int ReactionDown;

    /// <summary>Key slot of the reaction key.</summary>
    public int ReactionSlot;

    /// <summary>First frame drawn in the reaction square's down colour after the latest press; 0 until drawn.</summary>
    public long ReactionFrame;

    public long ReactionFrameQpc;

    /// <summary>Key slot of the panel key.</summary>
    public int PanelSlot;

    /// <summary>Delay from a panel key press to the change panel switching colour, in ms.</summary>
    public int PanelDelayMs;

    /// <summary>0 while the change panel shows <see cref="FrameLayout.PanelA"/>, 1 while it shows <see cref="FrameLayout.PanelB"/>.</summary>
    public int PanelState;

    /// <summary>How often the change panel has switched colour.</summary>
    public int PanelChanges;

    /// <summary>QPC from which the next frame switches the change panel; 0 when no switch is pending.</summary>
    public long PanelDueQpc;

    /// <summary>QPC at the start of the frame that first drew the change panel's latest colour, and that frame's number.</summary>
    public long PanelChangeQpc, PanelChangeFrame;

    /// <summary>QPC of the latest press and release per key slot; presses exclude auto-repeat.</summary>
    public fixed long KeyDownQpc[KeySlots];
    public fixed long KeyUpQpc[KeySlots];
    public fixed int KeyDowns[KeySlots];
    public fixed int KeyUps[KeySlots];
    public fixed byte KeyIsDown[KeySlots];

    /// <summary>Clicks (button down): 0 left, 1 right, 2 middle, at client coordinates in physical pixels.</summary>
    public fixed int ClickButton[ClickSlots];
    public fixed int ClickX[ClickSlots];
    public fixed int ClickY[ClickSlots];
    public fixed long ClickQpc[ClickSlots];

    public fixed char Text[TextSlots];
}
