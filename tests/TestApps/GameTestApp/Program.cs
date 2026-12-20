using System.Globalization;

namespace GameTestApp;

/// <summary>
/// A small program that behaves like a game toward the computer-use server: an OpenGL-rendered client area at a
/// steady frame rate (the kind of surface PrintWindow cannot be trusted on), keys read by scan code, mouse-look
/// from Raw Input relative motion, buttons, wheel and typed characters, and every frame stamped with a
/// machine-readable strip. What it received is published in a side channel (<see cref="GameStateBlock"/>).
///
/// Command line:
///   --size WxH            client size in physical pixels (default 1280x720)
///   --pos X,Y             window position in physical pixels (default: Windows chooses)
///   --fullscreen [N]      borderless full screen on monitor N (1 = primary, then top-to-bottom, left-to-right,
///                         as windows_status numbers them; default 1)
///   --fps N               target frame rate (default 60)
///   --grab-cursor         while in front, hide the cursor, confine it to the client area and re-centre it every
///                         frame, like a mouse-look game
///   --reaction-key HEX    scan code of the reaction key (default 39, Space; add 100 for an extended key)
///   --panel-key HEX       scan code of the panel key (default 19, P; add 100 for an extended key): each press switches
///                         the change panel's colour --panel-delay ms later
///   --panel-delay MS      delay from a panel key press to the change panel switching colour (default 300)
///   --detail              fill the background with fine, high-entropy detail that changes every frame, so a
///                         captured frame compresses like a real game frame (the strip and the reaction square
///                         stay on top and decodable)
///   --freeze-after N      stop drawing after frame N: the window keeps showing that frame (a static screen, which
///                         produces no new captured frames); input is still handled and published
///   --dxgi                present through a Direct3D 11 flip-model swap chain, as current Direct3D games do,
///                         instead of OpenGL (same scene, same strip)
/// </summary>
internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        GameOptions options;
        try
        {
            options = GameOptions.Parse(args);
        }
        catch (FormatException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 2;
        }
        Win32.SetProcessDpiAwarenessContext(Win32.DpiAwarenessPerMonitorV2);
        using var game = new Game(options);
        return game.Run();
    }
}

internal sealed record GameOptions(int Width, int Height, int? X, int? Y, int? FullscreenMonitor, int Fps, bool GrabCursor, int ReactionSlot,
    bool Detail, long? FreezeAfter, bool Dxgi, int PanelSlot, int PanelDelayMs)
{
    public static GameOptions Parse(string[] args)
    {
        var options = new GameOptions(1280, 720, null, null, null, 60, false, FrameLayout.DefaultReactionScanCode, false, null, false,
            FrameLayout.DefaultPanelScanCode, FrameLayout.DefaultPanelDelayMs);
        for (var i = 0; i < args.Length; i++)
        {
            string Next() => i + 1 < args.Length ? args[++i] : throw new FormatException($"{args[i]} needs a value.");
            switch (args[i])
            {
                case "--size":
                    var size = Next().Split('x');
                    options = options with { Width = Int(size[0]), Height = Int(size[^1]) };
                    break;
                case "--pos":
                    var pos = Next().Split(',');
                    options = options with { X = Int(pos[0]), Y = Int(pos[^1]) };
                    break;
                case "--fullscreen":
                    var monitor = i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal) ? Int(args[++i]) : 1;
                    options = options with { FullscreenMonitor = monitor };
                    break;
                case "--fps":
                    options = options with { Fps = Math.Clamp(Int(Next()), 1, 1000) };
                    break;
                case "--grab-cursor":
                    options = options with { GrabCursor = true };
                    break;
                case "--reaction-key":
                    options = options with { ReactionSlot = int.Parse(Next(), NumberStyles.HexNumber, CultureInfo.InvariantCulture) & 0x1FF };
                    break;
                case "--panel-key":
                    options = options with { PanelSlot = int.Parse(Next(), NumberStyles.HexNumber, CultureInfo.InvariantCulture) & 0x1FF };
                    break;
                case "--panel-delay":
                    options = options with { PanelDelayMs = Math.Clamp(Int(Next()), 0, 60000) };
                    break;
                case "--detail":
                    options = options with { Detail = true };
                    break;
                case "--freeze-after":
                    options = options with { FreezeAfter = Math.Max(1, Int(Next())) };
                    break;
                case "--dxgi":
                    options = options with { Dxgi = true };
                    break;
                default:
                    throw new FormatException($"Unknown argument {args[i]}.");
            }
        }
        return options;
    }

    private static int Int(string text) => int.Parse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture);
}
