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

    private IntPtr handle;

    private ProcessTreeJob(IntPtr handle) => this.handle = handle;

    public static ProcessTreeJob? Attach(Process process)
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        return AttachOnWindows(process);
    }

    public void Terminate()
    {
        if (handle != IntPtr.Zero && OperatingSystem.IsWindows())
        {
            TerminateJobObject(handle, 1);
        }
    }

    public void Dispose()
    {
        var current = Interlocked.Exchange(ref handle, IntPtr.Zero);
        if (current != IntPtr.Zero && OperatingSystem.IsWindows())
        {
            CloseHandle(current);
        }
    }

    [SupportedOSPlatform("windows")]
    private static ProcessTreeJob? AttachOnWindows(Process process)
    {
        var job = CreateJobObject(IntPtr.Zero, null);
        if (job == IntPtr.Zero)
        {
            return null;
        }

        var limits = new JobObjectExtendedLimitInformation { BasicLimitInformation = new JobObjectBasicLimitInformation { LimitFlags = KillOnJobClose } };
        var size = Marshal.SizeOf<JobObjectExtendedLimitInformation>();
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(limits, buffer, false);
            if (!SetInformationJobObject(job, ExtendedLimitInformation, buffer, size) || !AssignProcess(job, process))
            {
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
    private static bool AssignProcess(IntPtr job, Process process)
    {
        try
        {
            return AssignProcessToJobObject(job, process.Handle);
        }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception)
        {
            return false;
        }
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
