using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace ReelBolt.WorkflowEngine.Services.Video;

/// <summary>
/// Puts a started tool into a Windows job object that kills every process in it when terminated or disposed, so a tool's
/// children and grandchildren die with it even when their parent already exited or they were started after a process
/// snapshot. <see cref="Attach"/> answers <c>null</c> off Windows and when the process cannot be assigned; callers then rely on
/// <see cref="Process.Kill(bool)"/>.
/// </summary>
public sealed class ProcessTreeJob : IDisposable
{
    private const int KillOnJobClose = 0x2000;
    private const int ExtendedLimitInformation = 9;

    private readonly object gate = new();
    private IntPtr handle;

    private ProcessTreeJob(IntPtr handle) => this.handle = handle;

    public static ProcessTreeJob? Attach(Process process) => TryAttach(process, out _);

    /// <summary>
    /// Like <see cref="Attach"/>, and says why no job was made: <paramref name="fallbackReason"/> is <c>null</c> off Windows
    /// and on success, and otherwise names the failing call with its Win32 error.
    /// </summary>
    public static ProcessTreeJob? TryAttach(Process process, out string? fallbackReason)
    {
        fallbackReason = null;
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        return AttachOnWindows(process, out fallbackReason);
    }

    public void Terminate()
    {
        lock (gate)
        {
            if (handle != IntPtr.Zero && OperatingSystem.IsWindows())
            {
                TerminateJobObject(handle, 1);
            }
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            var current = handle;
            handle = IntPtr.Zero;
            if (current != IntPtr.Zero && OperatingSystem.IsWindows())
            {
                CloseHandle(current);
            }
        }
    }

    [SupportedOSPlatform("windows")]
    private static ProcessTreeJob? AttachOnWindows(Process process, out string? fallbackReason)
    {
        fallbackReason = null;
        var job = CreateJobObject(IntPtr.Zero, null);
        if (job == IntPtr.Zero)
        {
            fallbackReason = $"CreateJobObject failed (Win32 error {Marshal.GetLastWin32Error()})";
            return null;
        }

        var limits = new JobObjectExtendedLimitInformation { BasicLimitInformation = new JobObjectBasicLimitInformation { LimitFlags = KillOnJobClose } };
        var size = Marshal.SizeOf<JobObjectExtendedLimitInformation>();
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(limits, buffer, false);
            if (!SetInformationJobObject(job, ExtendedLimitInformation, buffer, size))
            {
                fallbackReason = $"SetInformationJobObject failed (Win32 error {Marshal.GetLastWin32Error()})";
                CloseHandle(job);
                return null;
            }

            if (!AssignProcess(job, process, out var error))
            {
                fallbackReason = $"AssignProcessToJobObject failed ({error})";
                CloseHandle(job);
                return null;
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }

        return new ProcessTreeJob(job);
    }

    [SupportedOSPlatform("windows")]
    private static bool AssignProcess(IntPtr job, Process process, out string error)
    {
        error = string.Empty;
        try
        {
            if (AssignProcessToJobObject(job, process.Handle))
            {
                return true;
            }

            error = $"Win32 error {Marshal.GetLastWin32Error()}";
        }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception)
        {
            error = e.Message;
        }

        return false;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectBasicLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public int LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public int ActiveProcessLimit;
        public UIntPtr Affinity;
        public int PriorityClass;
        public int SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectExtendedLimitInformation
    {
        public JobObjectBasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObject(IntPtr attributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(IntPtr job, int informationClass, IntPtr information, int length);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateJobObject(IntPtr job, uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}
