using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace FlaUI.Mcp.IntegrationTests;

/// <summary>
/// M4 — Set-of-marks: a Settings toggle switch is flipped by mark number and the snapshot diff proves it;
/// an Electron app (VSCodium / VS Code) with a thin UIA tree is operated through marks.
///
/// The editor runs as an instance of its own, with a user-data and an extensions directory created for the test
/// and deleted afterwards. In the user's profile a launch joins the user's running editor (its window then
/// belongs to the user's process tree, which the cleanup used to kill whole) and restores the user's last
/// windows, a maximized one among them, which has no Maximize button. Cleanup kills only a process whose
/// command line names the test's directory.
/// </summary>
[Collection("TestApps")]
public class M4_MarksTests : IDisposable
{
    private readonly TestAppFixture _f;
    private readonly string _editorProfile = Path.Combine(Path.GetTempPath(), "flaui-mcp-m4-editor-" + Guid.NewGuid().ToString("N"));
    private uint _settingsPid;
    private Process? _editor;

    public M4_MarksTests(TestAppFixture fixture) => _f = fixture;

    [Fact]
    public async Task Settings_ClipboardHistoryToggle_ByMark_ChangesState()
    {
        // Settings > Clipboard: the "Clipboard history" switch is above the fold and harmless to flip twice.
        var launch = await _f.Call("windows_launch", new { app = "ms-settings:clipboard" });
        Assert.False(launch.IsError, $"windows_launch failed: {launch.RawText}");
        var handle = launch.Header!["window"]!["handle"]!.GetValue<string>();
        _settingsPid = _f.FunctionalSession.ResolveWindow(handle).Pid;
        Assert.True(await _f.WaitForElementAsync(handle, "Clipboard history"), "Clipboard page did not load");

        var snap = await _f.Call("windows_snapshot", new { window = handle });
        Assert.False(snap.IsError, $"windows_snapshot failed: {snap.RawText}");
        var toggleLine = TestAppFixture.FindLine(snap.Untrusted, "Clipboard history", "button");
        Assert.NotNull(toggleLine);
        Assert.Contains("{tog", toggleLine!);
        var toggleRef = TestAppFixture.FindRef(toggleLine)!;
        var wasChecked = toggleLine.Contains("[checked]");
        Assert.True(wasChecked || toggleLine.Contains("[unchecked]"), $"toggle line has no state: {toggleLine}");
        var generation = (int)snap.Header!["generation"]!;

        var shot = await _f.Call("windows_screenshot", new Dictionary<string, object?> { ["window"] = handle, ["marks"] = true });
        Assert.False(shot.IsError, $"windows_screenshot failed: {shot.RawText}");
        Assert.NotNull(shot.Png);
        var marks = shot.Header!["marks"];
        Assert.NotNull(marks);
        var count = (int)marks!["count"]!;
        Assert.True(count > 0, "no marks were drawn");
        var map = marks["map"] as JsonObject;
        Assert.NotNull(map);
        Assert.All(map!, kv => Assert.Matches(@"^w\d+e\d+$", kv.Value!.GetValue<string>()));
        var markNum = FindMarkNumber(map, toggleRef);
        Assert.NotNull(markNum);

        var click = await _f.Call("windows_click", new Dictionary<string, object?> { ["mark"] = markNum });
        Assert.False(click.IsError, $"windows_click failed: {click.RawText}");
        await _f.Call("windows_wait", new { window = handle, stable = true, timeout_ms = 3000 });

        var diff = await _f.Call("windows_snapshot", new { window = handle, diff_since = generation });
        Assert.False(diff.IsError, $"windows_snapshot failed: {diff.RawText}");
        var changed = TestAppFixture.FindLine(diff.Untrusted, "Clipboard history", "button");
        Assert.NotNull(changed);
        Assert.StartsWith("~", changed!.TrimStart());
        Assert.Equal(!wasChecked, changed.Contains("[checked]"));

        // Restore the original state through the same mark (refs survive across snapshots).
        var restore = await _f.Call("windows_click", new Dictionary<string, object?> { ["mark"] = markNum });
        Assert.False(restore.IsError, $"windows_click failed: {restore.RawText}");
        await _f.Call("windows_wait", new { window = handle, stable = true, timeout_ms = 3000 });
        var after = await _f.Call("windows_snapshot", new { window = handle });
        var restored = TestAppFixture.FindLine(after.Untrusted, "Clipboard history", "button");
        Assert.NotNull(restored);
        Assert.Equal(wasChecked, restored!.Contains("[checked]"));
    }

    [Fact]
    public async Task Electron_ThinTree_MarksClick_ChangesScreen()
    {
        var editorPath = FindEditorPath();
        if (editorPath == null)
        {
            Assert.Fail("SKIP: neither VSCodium nor VS Code is installed; the Electron marks scenario cannot run here.");
        }
        var exe = Path.GetFileName(editorPath);
        var baseArgs = new[]
        {
            "--new-window", "--disable-workspace-trust", "--disable-extensions",
            "--user-data-dir", Path.Combine(_editorProfile, "data"), "--extensions-dir", Path.Combine(_editorProfile, "extensions"),
            "--skip-welcome", "--skip-release-notes", "--disable-telemetry"
        };

        // Phase 1: default launch. Chromium exposes no renderer accessibility, so the tree is thin and the
        // model is told to work by marks; the marks that do exist (caption buttons) must still work.
        var handle = await LaunchEditorAsync(editorPath, exe, baseArgs);
        var snap = await _f.Call("windows_snapshot", new { window = handle });
        Assert.False(snap.IsError, $"windows_snapshot failed: {snap.RawText}");
        var interactive = (int)snap.Header!["interactive_nodes"]!;
        Assert.True(interactive >= 10 || snap.Header["thin_tree"] != null, $"thin tree ({interactive} interactive nodes) without a thin_tree hint");

        var shot = await _f.Call("windows_screenshot", new Dictionary<string, object?> { ["window"] = handle, ["marks"] = true });
        Assert.False(shot.IsError, $"windows_screenshot failed: {shot.RawText}");
        Assert.NotNull(shot.Png);
        var map = shot.Header!["marks"]?["map"] as JsonObject;
        Assert.NotNull(map);
        Assert.True(map!.Count > 0, "no marks were drawn for the Electron window");
        var maximize = MarkFor(map, snap.Untrusted, "Maximize", "button");
        Assert.NotNull(maximize);

        var click = await _f.Call("windows_click", new Dictionary<string, object?> { ["mark"] = maximize });
        Assert.False(click.IsError, $"windows_click failed: {click.RawText}");
        await _f.Call("windows_wait", new { window = handle, stable = true, timeout_ms = 3000 });
        var shot2 = await _f.Call("windows_screenshot", new Dictionary<string, object?> { ["window"] = handle });
        Assert.False(shot2.IsError, $"windows_screenshot failed: {shot2.RawText}");
        Assert.NotEqual(Convert.ToHexString(SHA256.HashData(shot.Png!)), Convert.ToHexString(SHA256.HashData(shot2.Png!)));
        await CloseEditorAsync(handle);

        // Phase 2: the documented remedy exposes the full tree; the File menu is then reachable by mark.
        handle = await LaunchEditorAsync(editorPath, exe, baseArgs.Append("--force-renderer-accessibility").ToArray());
        var fullSnap = await _f.Call("windows_snapshot", new { window = handle });
        Assert.False(fullSnap.IsError, $"windows_snapshot failed: {fullSnap.RawText}");
        Assert.True((int)fullSnap.Header!["interactive_nodes"]! >= 10, "renderer accessibility did not expose the tree");
        Assert.Null(fullSnap.Header["thin_tree"]);

        var fullShot = await _f.Call("windows_screenshot", new Dictionary<string, object?> { ["window"] = handle, ["marks"] = true });
        Assert.False(fullShot.IsError, $"windows_screenshot failed: {fullShot.RawText}");
        var fullMap = fullShot.Header!["marks"]?["map"] as JsonObject;
        Assert.NotNull(fullMap);
        var fileMenu = MarkFor(fullMap!, fullSnap.Untrusted, "\"File\"", "menuitem");
        Assert.NotNull(fileMenu);
        var open = await _f.Call("windows_click", new Dictionary<string, object?> { ["mark"] = fileMenu });
        Assert.False(open.IsError, $"windows_click failed: {open.RawText}");
        await _f.Call("windows_wait", new { window = handle, stable = true, timeout_ms = 3000 });
        var menuSnap = await _f.Call("windows_snapshot", new { window = handle, filter = "New" });
        Assert.False(menuSnap.IsError, $"windows_snapshot failed: {menuSnap.RawText}");
        Assert.NotNull(TestAppFixture.FindLine(menuSnap.Untrusted, "New", "menuitem"));
        await _f.Call("windows_key", new { keys = "escape", window = handle });
        await CloseEditorAsync(handle);
    }

    private async Task<string> LaunchEditorAsync(string editorPath, string exe, string[] args)
    {
        var launch = await _f.Call("windows_launch", new Dictionary<string, object?>
        {
            ["app"] = editorPath,
            ["args"] = args,
            ["timeout_ms"] = 30000
        });
        Assert.False(launch.IsError, $"windows_launch failed: {launch.RawText}");
        var handle = launch.Header!["window"]!["handle"]!.GetValue<string>();
        var info = _f.FunctionalSession.ResolveWindow(handle);
        Assert.Equal(exe, info.ProcessName);
        _editor = Process.GetProcessById((int)info.Pid);
        await _f.Call("windows_wait", new { window = handle, stable = true, timeout_ms = 10000 });
        return handle;
    }

    private async Task CloseEditorAsync(string handle)
    {
        var hwnd = _f.FunctionalSession.ResolveWindow(handle).Hwnd;
        var close = await _f.Call("windows_close", new { window = handle });
        Assert.False(close.IsError, $"windows_close failed: {close.RawText}");
        Assert.True(await _f.WaitForWindowGoneAsync(hwnd), "editor window did not close");
        try { _editor?.WaitForExit(5000); } catch { /* best effort */ }
    }

    private static int? MarkFor(JsonObject map, string? tree, string nameSubstring, string role)
    {
        var line = TestAppFixture.FindLine(tree, nameSubstring, role);
        var refId = line == null ? null : TestAppFixture.FindRef(line);
        return refId == null ? null : FindMarkNumber(map, refId);
    }

    private static string? FindEditorPath()
    {
        var candidates = new[]
        {
            @"C:\Program Files\VSCodium\VSCodium.exe",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Microsoft VS Code", "Code.exe")
        };
        return candidates.FirstOrDefault(File.Exists);
    }

    private static int? FindMarkNumber(JsonObject map, string refId)
    {
        foreach (var kv in map)
        {
            if (kv.Value?.GetValue<string>() == refId && int.TryParse(kv.Key, out var n)) return n;
        }
        return null;
    }

    public void Dispose()
    {
        if (_settingsPid != 0)
        {
            try
            {
                var p = Process.GetProcessById((int)_settingsPid);
                p.Kill();
                p.WaitForExit(5000);
            }
            catch
            {
                // Already gone.
            }
        }
        try
        {
            // Only the test's own instance: its main process was started with the test's user-data directory.
            if (_editor is { HasExited: false } && CommandLine.Of(_editor)?.Contains(_editorProfile, StringComparison.OrdinalIgnoreCase) == true)
            {
                _editor.Kill(entireProcessTree: true);
                _editor.WaitForExit(5000);
            }
        }
        catch
        {
            // Already gone.
        }
        for (var attempt = 0; attempt < 10 && Directory.Exists(_editorProfile); attempt++)
        {
            try
            {
                Directory.Delete(_editorProfile, recursive: true);
            }
            catch (IOException)
            {
                Thread.Sleep(500); // the instance's helper processes release their files as they exit
            }
            catch (UnauthorizedAccessException)
            {
                Thread.Sleep(500);
            }
        }
    }
}

/// <summary>The command line of another process (NtQueryInformationProcess, ProcessCommandLineInformation).</summary>
internal static class CommandLine
{
    private const int ProcessCommandLineInformation = 60;

    [StructLayout(LayoutKind.Sequential)]
    private struct UNICODE_STRING
    {
        public ushort Length;
        public ushort MaximumLength;
        public IntPtr Buffer;
    }

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(Microsoft.Win32.SafeHandles.SafeProcessHandle process, int informationClass, IntPtr information, int length, out int returnLength);

    public static string? Of(Process process)
    {
        NtQueryInformationProcess(process.SafeHandle, ProcessCommandLineInformation, IntPtr.Zero, 0, out var needed);
        if (needed <= 0) return null;
        var buffer = Marshal.AllocHGlobal(needed);
        try
        {
            if (NtQueryInformationProcess(process.SafeHandle, ProcessCommandLineInformation, buffer, needed, out _) != 0) return null;
            var text = Marshal.PtrToStructure<UNICODE_STRING>(buffer);
            return Marshal.PtrToStringUni(text.Buffer, text.Length / 2);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }
}
