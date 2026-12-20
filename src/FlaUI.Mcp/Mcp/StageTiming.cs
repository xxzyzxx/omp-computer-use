using System.Diagnostics;
using System.Text.Json.Nodes;

namespace PlaywrightWindows.Mcp;

/// <summary>
/// Where the time of a call that captures or encodes an image went, for the <c>timing</c> member of its audit
/// record: pixel capture, waiting for a game frame (or for a screen copy to settle after input), scaling,
/// encoding, the encoded size and format, the capture method and, when the profile's first choice was not used,
/// why (fallback); for a captured game frame its age and case; for <c>windows_game_input</c>, the input sequence
/// itself. Members that do not apply stay null and are omitted. Tool results never carry it; it exists so the
/// audit log can say which stage a slow call spent its time in.
/// </summary>
public sealed class StageTiming
{
    public double? CaptureMs { get; set; }
    public double? WaitMs { get; set; }
    public double? ScaleMs { get; set; }
    public double? EncodeMs { get; set; }
    public int? ImageBytes { get; set; }
    public string? Format { get; set; }
    public string? Method { get; set; }
    public string? Fallback { get; set; }
    public double? FrameAgeMs { get; set; }
    public string? FrameCase { get; set; }
    public double? InjectMs { get; set; }

    /// <summary>Milliseconds since a <see cref="Stopwatch.GetTimestamp"/> reading.</summary>
    public static double Since(long timestamp) => Stopwatch.GetElapsedTime(timestamp).TotalMilliseconds;

    /// <summary>
    /// Takes the image stages of a nested call (the screenshot of <c>windows_game_input screenshot=true</c>, a
    /// batch step) unless this call already has an image: the record describes the first image it returned.
    /// </summary>
    public void AbsorbImage(StageTiming nested)
    {
        if (CaptureMs != null || ScaleMs != null || EncodeMs != null || ImageBytes != null) return;
        CaptureMs = nested.CaptureMs;
        WaitMs = nested.WaitMs;
        ScaleMs = nested.ScaleMs;
        EncodeMs = nested.EncodeMs;
        ImageBytes = nested.ImageBytes;
        Format = nested.Format;
        Method = nested.Method;
        Fallback = nested.Fallback;
        FrameAgeMs = nested.FrameAgeMs;
        FrameCase = nested.FrameCase;
    }

    public JsonObject ToJson()
    {
        var json = new JsonObject();
        if (CaptureMs is { } capture) json["capture_ms"] = Math.Round(capture, 2);
        if (WaitMs is { } wait) json["wait_ms"] = Math.Round(wait, 2);
        if (ScaleMs is { } scale) json["scale_ms"] = Math.Round(scale, 2);
        if (EncodeMs is { } encode) json["encode_ms"] = Math.Round(encode, 2);
        if (ImageBytes is { } bytes) json["image_bytes"] = bytes;
        if (Format is { } format) json["format"] = format;
        if (Method is { } method) json["method"] = method;
        if (Fallback is { } fallback) json["fallback"] = fallback;
        if (FrameAgeMs is { } age) json["frame_age_ms"] = Math.Round(age, 1);
        if (FrameCase is { } frameCase) json["frame"] = frameCase;
        if (InjectMs is { } inject) json["inject_ms"] = Math.Round(inject, 2);
        return json;
    }
}
