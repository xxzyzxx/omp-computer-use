using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace PlaywrightWindows.Mcp.Core;

/// <summary>
/// Starts a copy of an executable with <see cref="InputWatchdog.Argument"/>, for both steps of the held-input
/// watchdog's start (<see cref="InputWatchdog"/>, <see cref="InputWatchdogProcess"/>). Its standard input is the
/// given pipe end and it inherits no other handle (PROC_THREAD_ATTRIBUTE_HANDLE_LIST), so it cannot hold the
/// host's own standard streams open; it gets no console (DETACHED_PROCESS: no window, no conhost process). With
/// <c>leaveJob</c> it starts outside the caller's job object (CREATE_BREAKAWAY_FROM_JOB) where the job allows that;
/// a job that does not answers ERROR_ACCESS_DENIED, and the copy is started inside it.
/// </summary>
internal static class InputWatchdogLaunch
{
    private const uint Flags = Native.DETACHED_PROCESS | Native.EXTENDED_STARTUPINFO_PRESENT;

    /// <summary>Starts the copy; the caller closes both handles of the result. Throws <see cref="Win32Exception"/>.</summary>
    public static Native.PROCESS_INFORMATION Start(string executable, IntPtr stdin, bool leaveJob)
    {
        var size = IntPtr.Zero;
        Native.InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
        var list = Marshal.AllocHGlobal(size);
        var handles = Marshal.AllocHGlobal(IntPtr.Size);
        try
        {
            if (!Native.InitializeProcThreadAttributeList(list, 1, 0, ref size)) throw new Win32Exception();
            try
            {
                Marshal.WriteIntPtr(handles, stdin);
                if (!Native.UpdateProcThreadAttribute(list, 0, Native.PROC_THREAD_ATTRIBUTE_HANDLE_LIST, handles, IntPtr.Size, IntPtr.Zero, IntPtr.Zero))
                {
                    throw new Win32Exception();
                }
                var startup = new Native.STARTUPINFOEX
                {
                    cb = Marshal.SizeOf<Native.STARTUPINFOEX>(),
                    dwFlags = Native.STARTF_USESTDHANDLES,
                    hStdInput = stdin,
                    lpAttributeList = list
                };
                if (leaveJob)
                {
                    if (Create(executable, Flags | Native.CREATE_BREAKAWAY_FROM_JOB, ref startup, out var outside)) return outside;
                    if (Marshal.GetLastWin32Error() != Native.ERROR_ACCESS_DENIED) throw new Win32Exception();
                }
                return Create(executable, Flags, ref startup, out var process) ? process : throw new Win32Exception();
            }
            finally
            {
                Native.DeleteProcThreadAttributeList(list);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(handles);
            Marshal.FreeHGlobal(list);
        }
    }

    /// <summary>The command line of the copy: the quoted executable and the hidden argument. Pure; unit-tested.</summary>
    internal static string CommandLine(string executable) => $"\"{executable}\" {InputWatchdog.Argument}";

    private static bool Create(string executable, uint flags, ref Native.STARTUPINFOEX startup, out Native.PROCESS_INFORMATION process)
        => Native.CreateProcessW(executable, new StringBuilder(CommandLine(executable)), IntPtr.Zero, IntPtr.Zero, true, flags,
            IntPtr.Zero, null, ref startup, out process);
}
