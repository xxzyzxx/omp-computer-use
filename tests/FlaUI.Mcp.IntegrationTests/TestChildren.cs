using System.ComponentModel;
using System.Diagnostics;

namespace FlaUI.Mcp.IntegrationTests;

/// <summary>
/// The child processes the tests start (a game test target, a driver) belong to the test host: one job object for the whole
/// test process, with KILL_ON_JOB_CLOSE, whose only handle the test host holds and never closes. A test that fails unwinds
/// its <c>using</c> blocks and ends its processes itself; a test host that is aborted, crashes or is killed does not, and
/// then Windows closes the handle and ends everything still in the job, so no test target window and no driver outlives the
/// tests. BREAKAWAY_OK: the driver's held-input watchdog starts outside its starter's job where the job allows that, and
/// it must outlive the driver to release what the driver held.
/// </summary>
internal static class TestChildren
{
    public const uint Limits = TestJobObject.KillOnJobClose | TestJobObject.BreakawayOk;

    private static readonly Lazy<TestJobObject?> Job = new(() =>
    {
        try
        {
            return new TestJobObject(Limits);
        }
        catch (Win32Exception ex)
        {
            Console.Error.WriteLine($"test children: no job object ({ex.Message}); child processes are ended by their tests only");
            return null;
        }
    });

    /// <summary>
    /// Puts a process the test started into the test host's job. False when that could not be done (the process has
    /// ended already, or a job the test host itself runs in forbids it); the test goes on either way.
    /// </summary>
    public static bool Own(Process process)
    {
        if (Job.Value is not { } job) return false;
        try
        {
            job.Assign(process);
            return true;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>True when the process is in the test host's job.</summary>
    public static bool Owns(Process process)
    {
        try
        {
            return Job.Value?.Contains(process) == true;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }
}
