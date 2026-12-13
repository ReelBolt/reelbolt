using System.Runtime.InteropServices;

namespace ReelBolt.WorkflowEngine;

/// <summary>
/// Linux: makes the hosted process non-dumpable (prctl PR_SET_DUMPABLE=0) before any service starts, so a
/// same-UID engine child cannot read the parent's /proc/&lt;pid&gt;/environ (the grant private key and host
/// secrets) on a ptrace-permitting host. A no-op elsewhere; failures never stop startup.
/// </summary>
internal static class NonDumpable
{
    private const int PrSetDumpable = 4;

    public static bool Apply()
    {
        if (!OperatingSystem.IsLinux())
        {
            return true;
        }

        try
        {
            return Prctl(PrSetDumpable, 0, 0, 0, 0) == 0;
        }
        catch (DllNotFoundException)
        {
            return false;
        }
        catch (EntryPointNotFoundException)
        {
            return false;
        }
    }

    [DllImport("libc", EntryPoint = "prctl", SetLastError = true)]
    private static extern int Prctl(int option, nuint arg2, nuint arg3, nuint arg4, nuint arg5);
}
