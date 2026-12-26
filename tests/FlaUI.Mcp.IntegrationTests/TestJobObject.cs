using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace FlaUI.Mcp.IntegrationTests;

/// <summary>
/// A job object a test puts a host process in and then closes, the way a harness that owns its children ends them
/// (JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE). Inside a job the test runner itself runs in, it becomes a nested job.
/// </summary>
internal sealed class TestJobObject : IDisposable
{
    public const uint KillOnJobClose = 0x2000, BreakawayOk = 0x800, SilentBreakawayOk = 0x1000;
    private const int ExtendedLimitInformation = 9;

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass, SchedulingClass;
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount, ReadTransferCount, WriteTransferCount, OtherTransferCount;
        public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr CreateJobObjectW(IntPtr attributes, string? name);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool SetInformationJobObject(IntPtr job, int infoClass, ref JOBOBJECT_EXTENDED_LIMIT_INFORMATION info, int length);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool IsProcessInJob(IntPtr process, IntPtr job, out bool result);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CloseHandle(IntPtr handle);

    private IntPtr _job;

    public TestJobObject(uint limitFlags)
    {
        _job = CreateJobObjectW(IntPtr.Zero, null);
        if (_job == IntPtr.Zero) throw new Win32Exception();
        var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION { LimitFlags = limitFlags };
        if (!SetInformationJobObject(_job, ExtendedLimitInformation, ref info, Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>()))
        {
            var error = new Win32Exception();
            Close();
            throw error;
        }
    }

    public void Assign(Process process)
    {
        if (!AssignProcessToJobObject(_job, process.Handle)) throw new Win32Exception();
    }

    public bool Contains(Process process)
        => IsProcessInJob(process.Handle, _job, out var result) ? result : throw new Win32Exception();

    /// <summary>Closes the only handle: with <see cref="KillOnJobClose"/> Windows then ends every process in the job.</summary>
    public void Close()
    {
        if (_job == IntPtr.Zero) return;
        CloseHandle(_job);
        _job = IntPtr.Zero;
    }

    public void Dispose() => Close();
}
