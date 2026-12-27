using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace PlaywrightWindows.Mcp.Game;

/// <summary>Where the engine is and how to reach it (<c>gameDriver.engine</c> in config.json).</summary>
public sealed class EngineSettings
{
    /// <summary>Base URL of the engine's API. Frames go only to a loopback address unless <see cref="AllowRemote"/> (S10).</summary>
    [JsonPropertyName("url")]
    public string Url { get; set; } = "http://127.0.0.1:8080";

    /// <summary>A file whose first line is the API key; used when the environment variable <see cref="ApiKeyEnv"/> is not set.</summary>
    [JsonPropertyName("apiKeyFile")]
    public string? ApiKeyFile { get; set; }

    /// <summary>The environment variable that holds the API key (checked first).</summary>
    [JsonPropertyName("apiKeyEnv")]
    public string? ApiKeyEnv { get; set; } = "BASALT_API_KEY";

    /// <summary>The model to use; null asks the engine once at the start of a run (<c>GET /v1/models</c>).</summary>
    [JsonPropertyName("model")]
    public string? Model { get; set; }

    /// <summary>Allows an engine URL that is not a loopback address: frames of the screen would leave the machine.</summary>
    [JsonPropertyName("allowRemote")]
    public bool AllowRemote { get; set; }
}

/// <summary>
/// The <c>gameDriver</c> section of config.json. The server ignores the section (it never reads unknown keys); the driver
/// reads it from the same file the server reads (<see cref="Core.ConfigLoader"/>). Every value has a documented default
/// and is clamped to a sane range on load, with a note.
/// </summary>
public sealed class GameDriverConfig
{
    [JsonPropertyName("engine")]
    public EngineSettings Engine { get; set; } = new();

    /// <summary>Width of the frame sent per step; the height follows the client area's aspect ratio, both on <see cref="FrameGrid"/>.</summary>
    [JsonPropertyName("frameWidth")]
    public int FrameWidth { get; set; } = 448;

    /// <summary>
    /// The model's picture grid in pixels (E5: Qwen4-35B-A3B rounds each side to a multiple of 32 and a picture costs
    /// (w/32)·(h/32) tokens): frame sides are multiples of it, so the engine resizes nothing and a frame's token count is fixed.
    /// </summary>
    [JsonPropertyName("frameGrid")]
    public int FrameGrid { get; set; } = 32;

    /// <summary>"jpeg" or "png".</summary>
    [JsonPropertyName("frameFormat")]
    public string FrameFormat { get; set; } = "jpeg";

    /// <summary>JPEG quality of the frames (50..100); null uses the top-level <c>jpegQuality</c>.</summary>
    [JsonPropertyName("frameQuality")]
    public int? FrameQuality { get; set; }

    [JsonPropertyName("maxTokens")]
    public int MaxTokens { get; set; } = 24;

    [JsonPropertyName("temperature")]
    public double Temperature { get; set; } = 0;

    /// <summary>Every applied state carries this dead-man limit: no next action in time and everything is released (S5).</summary>
    [JsonPropertyName("deadManMs")]
    public int DeadManMs { get; set; } = 1000;

    /// <summary>A look is spread over this long.</summary>
    [JsonPropertyName("lookMs")]
    public int LookMs { get; set; } = 100;

    /// <summary>Mouse counts per look unit: the model writes a look as signed units (<c>+12 -3</c>).</summary>
    [JsonPropertyName("lookUnit")]
    public int LookUnit { get; set; } = 10;

    /// <summary>The largest look per step and axis, in units.</summary>
    [JsonPropertyName("maxLook")]
    public int MaxLook { get; set; } = 99;

    /// <summary>
    /// The coordinate space of click, rclick, dclick and move: "pixels" (pixels of the frame the line answers) or "1000"
    /// (0 to 1000 across and down the frame).
    /// </summary>
    [JsonPropertyName("pointerSpace")]
    public string PointerSpace { get; set; } = ActionRules.PixelSpace;

    /// <summary>When a turn's prompt reaches this many tokens, the next step starts a new context segment.</summary>
    [JsonPropertyName("contextBudgetTokens")]
    public int ContextBudgetTokens { get; set; } = 32000;

    [JsonPropertyName("firstTokenTimeoutMs")]
    public int FirstTokenTimeoutMs { get; set; } = 3000;

    [JsonPropertyName("turnTimeoutMs")]
    public int TurnTimeoutMs { get; set; } = 6000;

    /// <summary>A pause by user input ends after this long without key or button input; 0: only game_start ends it.</summary>
    [JsonPropertyName("resumeAfterIdleMs")]
    public int ResumeAfterIdleMs { get; set; } = 3000;

    /// <summary>Per run; 0 = no limit. game_start and --max-seconds may lower it, never raise it past this.</summary>
    [JsonPropertyName("maxSeconds")]
    public int MaxSeconds { get; set; } = 600;

    /// <summary>Per run; 0 = no limit. game_start and --max-steps may lower it, never raise it past this.</summary>
    [JsonPropertyName("maxSteps")]
    public int MaxSteps { get; set; }

    /// <summary>After a pointer action, wait at most this long for the picture to change before the next frame.</summary>
    [JsonPropertyName("pointerSettleMs")]
    public int PointerSettleMs { get; set; } = 150;

    /// <summary>
    /// After a line that held nothing, an unchanged picture is not looked at again for this long, counted from the frame the
    /// run last answered or skipped. Then: after <c>.</c> or <c>wait</c> the step is an idle step, which sends no turn (the
    /// default loop idles while nothing happens); after any other line the unchanged picture is sent once more.
    /// </summary>
    [JsonPropertyName("idleRecheckMs")]
    public int IdleRecheckMs { get; set; } = 500;

    /// <summary>
    /// The capture timer's period: the frame ring takes one frame of the game every this many milliseconds, and a step answers
    /// a frame taken after the action before it, so this is also the loop's rate. 500 is two frames a second, the rate the
    /// look-and-act loop was measured to hold on the live engine while it serves other requests as well (a 448-wide frame turn
    /// took 0.14 to 0.35 s wall under that load). The 9.4 steps a second measured on the game test target are not that loaded
    /// engine's number.
    /// </summary>
    [JsonPropertyName("frameIntervalMs")]
    public int FrameIntervalMs { get; set; } = 500;

    /// <summary>
    /// Frames the ring keeps, each a copy of its encoded bytes: 120 frames at two a second are the last 60 s, about 4 MB of
    /// JPEG at the default frame size.
    /// </summary>
    [JsonPropertyName("ringFrames")]
    public int RingFrames { get; set; } = 120;

    /// <summary>
    /// From this mean absolute difference (0..255) between the 64x36 grayscale thumbnails of a new frame and of the ring's last
    /// keyframe, the frame counts as changed. 2.0: frames of an idle Minecraft scene differ by less than 1, of a moving one by
    /// more than 5 (to be tuned in P3).
    /// </summary>
    [JsonPropertyName("changeThreshold")]
    public double ChangeThreshold { get; set; } = 2.0;

    /// <summary>
    /// Writes the episode log into the run folder: <c>episode.jsonl</c> and every captured frame as <c>f-&lt;n&gt;.jpg</c>, with the
    /// request bodies as sent, for replaying the run against an engine without the game. Off by default: it puts every frame
    /// on disk (S11).
    /// </summary>
    [JsonPropertyName("recordEpisode")]
    public bool RecordEpisode { get; set; }

    /// <summary>
    /// The world-model tier: a second session that is shown the ring's frames and keeps a small JSON state of the game, which
    /// every policy turn carries as text (<c>world-state (age ...): {...}</c>). On by default; off leaves the policy alone
    /// with its frames.
    /// </summary>
    [JsonPropertyName("worldModelOn")]
    public bool WorldModelOn { get; set; } = true;

    /// <summary>
    /// A world-model turn every this many capture ticks: 2 at two frames a second is one turn a second, half the policy's
    /// rate, because the state is read by the policy as text and may be a second old.
    /// </summary>
    [JsonPropertyName("worldModelCadenceTicks")]
    public int WorldModelCadenceTicks { get; set; } = 2;

    /// <summary>
    /// Exchanges the world-model session gets again when it is cut back at its share of the context budget: 8 are its last
    /// eight seconds, enough for its "what happened since" and its check of its own prediction.
    /// </summary>
    [JsonPropertyName("worldModelKeepTurns")]
    public int WorldModelKeepTurns { get; set; } = 8;

    /// <summary>
    /// A frame that passes the change gate gets a world-model turn at once, but no two turns start closer than this: 500, one
    /// capture tick, so a moving picture means a turn per frame and no more.
    /// </summary>
    [JsonPropertyName("worldModelMinIntervalMs")]
    public int WorldModelMinIntervalMs { get; set; } = 500;

    /// <summary>
    /// The orientation tier: a third, text-only session that rewrites the run's long-term summary and may replace the goal.
    /// On by default.
    /// </summary>
    [JsonPropertyName("orientationOn")]
    public bool OrientationOn { get; set; } = true;

    /// <summary>
    /// An orientation pass every this many seconds (and when the loop falls still): 60, the horizon between the policy's
    /// half second and a whole run; a pass is a few hundred tokens.
    /// </summary>
    [JsonPropertyName("orientationIntervalS")]
    public int OrientationIntervalS { get; set; } = 60;

    /// <summary>
    /// The persona tier: a fourth, text-only session that speaks for the character and gives it impulses (another goal for
    /// now or for good, something to look at, something to remember). It takes a turn only when it is stimulated: by text
    /// from <c>game_say</c>, or by a world-model event marked salient. On by default; without a stimulus it costs nothing.
    /// </summary>
    [JsonPropertyName("personaOn")]
    public bool PersonaOn { get; set; } = true;

    /// <summary>Who the character is, in a few sentences: its name, its temperament, how it stands to the player.</summary>
    [JsonPropertyName("personaBrief")]
    public string PersonaBrief { get; set; } = PersonaPrompt.DefaultBrief;

    /// <summary>
    /// No two persona turns start closer than this; stimuli that arrive meanwhile are answered together by the next turn.
    /// 2000: a burst of events or several lines from the player become one reply, and the persona cannot be driven faster
    /// than a person reads its speech.
    /// </summary>
    [JsonPropertyName("personaMinIntervalMs")]
    public int PersonaMinIntervalMs { get; set; } = 2000;

    /// <summary>
    /// The montage of an orientation pass: eight frames sampled evenly from the ring, drawn into one picture of the ring's
    /// frame size (four across, two down, each with its time in the run) and sent with the pass as its one image: the last
    /// minute at a glance, for the price of one frame. On by default; off leaves the pass text only.
    /// </summary>
    [JsonPropertyName("montageOn")]
    public bool MontageOn { get; set; } = true;

    /// <summary>
    /// The combat burst: after the world model reports a salient damage or death event, the policy answers every frame of
    /// the next this many capture ticks, also an unchanged picture after <c>.</c> or <c>wait</c> (no idle step), and the
    /// event's text goes into its next turn. 10 ticks are five seconds at two frames a second. 0 switches the burst off.
    /// </summary>
    [JsonPropertyName("burstTicks")]
    public int BurstTicks { get; set; } = 10;

    /// <summary>
    /// The engine load governor: every ten seconds the run asks the engine what it is serving (<c>GET /v1/status</c>, on a
    /// client of its own). While the engine serves or queues requests that are not this run's on two polls in a row, the
    /// capture timer runs at twice <c>frameIntervalMs</c> and the world model takes no turns; two polls without such
    /// requests later the run is back at its own rate. It reads the engine's status and changes nothing on the engine.
    /// </summary>
    [JsonPropertyName("governorOn")]
    public bool GovernorOn { get; set; } = true;

    /// <summary>Every n-th frame goes into the run folder; 0 = none (S11).</summary>
    [JsonPropertyName("saveFrames")]
    public int SaveFrames { get; set; }

    /// <summary>Run folders kept under the default run root; older ones are deleted when a run starts.</summary>
    [JsonPropertyName("keepRuns")]
    public int KeepRuns { get; set; } = 20;

    /// <summary>The run root; null = <c>game-runs</c> beside config.json.</summary>
    [JsonPropertyName("runRoot")]
    public string? RunRoot { get; set; }

    private static readonly JsonSerializerOptions FileOptions = new()
    {
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        PropertyNameCaseInsensitive = true
    };

    /// <summary>
    /// The <c>gameDriver</c> section of the config file at <paramref name="configPath"/>, clamped (see <see cref="Normalize"/>);
    /// defaults when the file or the section is missing or unreadable, with a note.
    /// </summary>
    public static GameDriverConfig Load(string configPath, List<string> notes)
    {
        GameDriverConfig config;
        try
        {
            config = File.Exists(configPath) ? Parse(File.ReadAllText(configPath)) : new GameDriverConfig();
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            notes.Add($"gameDriver section of {configPath} unreadable ({ex.Message}); using defaults");
            config = new GameDriverConfig();
        }
        config.Normalize(notes);
        return config;
    }

    /// <summary>The <c>gameDriver</c> section of a config file's text; defaults when it has none.</summary>
    public static GameDriverConfig Parse(string json)
    {
        var root = JsonNode.Parse(json, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        if (root is not JsonObject obj) return new GameDriverConfig();
        var section = obj.FirstOrDefault(p => string.Equals(p.Key, "gameDriver", StringComparison.OrdinalIgnoreCase)).Value;
        return section == null ? new GameDriverConfig() : section.Deserialize<GameDriverConfig>(FileOptions) ?? new GameDriverConfig();
    }

    /// <summary>Clamps every value to its range and fixes unknown enumerations, adding a note for each change.</summary>
    public void Normalize(List<string> notes)
    {
        Engine ??= new EngineSettings();
        int Clamp(string name, int value, int min, int max)
        {
            var clamped = Math.Clamp(value, min, max);
            if (clamped != value) notes.Add($"gameDriver.{name} {value} is outside {min}..{max}, using {clamped}");
            return clamped;
        }
        FrameGrid = Clamp("frameGrid", FrameGrid, 1, 256);
        FrameWidth = Clamp("frameWidth", FrameWidth, FrameGrid, 4096);
        MaxTokens = Clamp("maxTokens", MaxTokens, 1, 512);
        DeadManMs = Clamp("deadManMs", DeadManMs, Core.DesiredState.MinTtlMs, Core.DesiredState.MaxTtlMs);
        LookMs = Clamp("lookMs", LookMs, 1, Core.GameSequence.MaxStepMs);
        LookUnit = Clamp("lookUnit", LookUnit, 1, 1000);
        MaxLook = Clamp("maxLook", MaxLook, 1, Core.GameSequence.MaxDelta / LookUnit);
        ContextBudgetTokens = Clamp("contextBudgetTokens", ContextBudgetTokens, 1000, 10_000_000);
        FirstTokenTimeoutMs = Clamp("firstTokenTimeoutMs", FirstTokenTimeoutMs, 100, 600_000);
        TurnTimeoutMs = Clamp("turnTimeoutMs", TurnTimeoutMs, FirstTokenTimeoutMs, 600_000);
        ResumeAfterIdleMs = Clamp("resumeAfterIdleMs", ResumeAfterIdleMs, 0, 3_600_000);
        MaxSeconds = Clamp("maxSeconds", MaxSeconds, 0, 7 * 24 * 3600);
        MaxSteps = Clamp("maxSteps", MaxSteps, 0, int.MaxValue);
        PointerSettleMs = Clamp("pointerSettleMs", PointerSettleMs, 0, 10_000);
        IdleRecheckMs = Clamp("idleRecheckMs", IdleRecheckMs, 0, 10_000);
        FrameIntervalMs = Clamp("frameIntervalMs", FrameIntervalMs, 10, 10_000);
        RingFrames = Clamp("ringFrames", RingFrames, 2, 10_000);
        WorldModelCadenceTicks = Clamp("worldModelCadenceTicks", WorldModelCadenceTicks, 1, 1000);
        WorldModelKeepTurns = Clamp("worldModelKeepTurns", WorldModelKeepTurns, 0, 64);
        WorldModelMinIntervalMs = Clamp("worldModelMinIntervalMs", WorldModelMinIntervalMs, 0, 60_000);
        OrientationIntervalS = Clamp("orientationIntervalS", OrientationIntervalS, 1, 86_400);
        PersonaMinIntervalMs = Clamp("personaMinIntervalMs", PersonaMinIntervalMs, 0, 600_000);
        BurstTicks = Clamp("burstTicks", BurstTicks, 0, 1000);
        if (string.IsNullOrWhiteSpace(PersonaBrief)) PersonaBrief = PersonaPrompt.DefaultBrief;
        if (double.IsNaN(ChangeThreshold) || ChangeThreshold is < 0 or > 255)
        {
            notes.Add($"gameDriver.changeThreshold {ChangeThreshold} is outside 0..255, using 2");
            ChangeThreshold = 2.0;
        }
        SaveFrames = Clamp("saveFrames", SaveFrames, 0, int.MaxValue);
        KeepRuns = Clamp("keepRuns", KeepRuns, 1, 10_000);
        if (FrameQuality is { } quality) FrameQuality = Clamp("frameQuality", quality, 50, 100);
        if (double.IsNaN(Temperature) || Temperature is < 0 or > 2)
        {
            notes.Add($"gameDriver.temperature {Temperature} is outside 0..2, using 0");
            Temperature = 0;
        }
        var format = (FrameFormat ?? "jpeg").Trim().ToLowerInvariant();
        if (format is not (Core.ImageOps.Jpeg or Core.ImageOps.Png))
        {
            notes.Add($"unknown gameDriver.frameFormat '{FrameFormat}', using 'jpeg'");
            format = Core.ImageOps.Jpeg;
        }
        FrameFormat = format;
        var space = (PointerSpace ?? ActionRules.PixelSpace).Trim().ToLowerInvariant();
        if (space is not (ActionRules.PixelSpace or ActionRules.ThousandSpace))
        {
            notes.Add($"unknown gameDriver.pointerSpace '{PointerSpace}', using '{ActionRules.PixelSpace}'");
            space = ActionRules.PixelSpace;
        }
        PointerSpace = space;
        Engine.Url = string.IsNullOrWhiteSpace(Engine.Url) ? "http://127.0.0.1:8080" : Engine.Url.Trim();
        if (string.IsNullOrWhiteSpace(Engine.Model)) Engine.Model = null;
    }

    /// <summary>
    /// The run cap from the configured one and a requested one: the request may lower the configured cap, never raise it
    /// past it; 0 means no cap on either side.
    /// </summary>
    public static int Cap(int configured, int? requested)
    {
        if (requested is not { } wanted || wanted <= 0) return configured;
        return configured <= 0 ? wanted : Math.Min(configured, wanted);
    }
}

/// <summary>The API key: from the environment variable, else the first line of the file. Never logged or reported.</summary>
public static class EngineKey
{
    public static string? Resolve(EngineSettings engine)
    {
        if (!string.IsNullOrWhiteSpace(engine.ApiKeyEnv) && Environment.GetEnvironmentVariable(engine.ApiKeyEnv.Trim()) is { Length: > 0 } fromEnv)
        {
            return fromEnv.Trim();
        }
        if (string.IsNullOrWhiteSpace(engine.ApiKeyFile)) return null;
        try
        {
            using var reader = new StreamReader(Environment.ExpandEnvironmentVariables(engine.ApiKeyFile.Trim()));
            var line = reader.ReadLine()?.Trim();
            return string.IsNullOrEmpty(line) ? null : line;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>S10: the URL's host is a loopback address (localhost, 127.0.0.0/8, ::1).</summary>
    public static bool IsLoopback(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) return false;
        if (string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase)) return true;
        return System.Net.IPAddress.TryParse(uri.Host.Trim('[', ']'), out var address) && System.Net.IPAddress.IsLoopback(address);
    }
}
