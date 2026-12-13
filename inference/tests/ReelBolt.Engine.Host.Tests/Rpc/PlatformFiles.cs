using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using ReelBolt.Engine.Host.Rpc;
using ReelBolt.Engine.Local;

namespace ReelBolt.Engine.Host.Tests.Rpc;

internal static class PlatformFiles
{
    private const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const string AnotherUserSid = "S-1-5-21-1111111111-2222222222-3333333333-4444";

    public static void MakePrivate(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            WindowsMakePrivate(path);
            return;
        }

        File.SetUnixFileMode(path, OwnerOnly);
    }

    public static string ToolName(string name) => OperatingSystem.IsWindows() ? name + ".exe" : name;

    public static void AllowOthersToWrite(string path, UnixFileMode unixMode)
    {
        if (OperatingSystem.IsWindows())
        {
            WindowsGrantEveryone(path, FileSystemRights.Modify);
            return;
        }

        File.SetUnixFileMode(path, unixMode);
    }

    public static void AllowOthersToCreateOnly(string path, UnixFileMode unixMode)
    {
        if (OperatingSystem.IsWindows())
        {
            WindowsGrantEveryone(path, FileSystemRights.CreateFiles | FileSystemRights.CreateDirectories);
            return;
        }

        File.SetUnixFileMode(path, unixMode);
    }

    public static void CreateDirectoryLink(string link, string target)
    {
        if (OperatingSystem.IsWindows())
        {
            WindowsJunction(link, target);
            return;
        }

        Directory.CreateSymbolicLink(link, target);
    }

    public static void CreateDanglingDirectoryLink(string link, string missing)
    {
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(link, missing);
            return;
        }

        Directory.CreateDirectory(missing);
        WindowsJunction(link, missing);
        Directory.Delete(missing);
    }

    public static void CreateFileLink(string link, string target) => File.CreateSymbolicLink(link, target);

    public static IDisposable PretendToBeAnotherUser()
    {
        if (OperatingSystem.IsWindows())
        {
            HostPathRules.WindowsUserOverride.Value = AnotherUserSid;
            return new Restore(() => HostPathRules.WindowsUserOverride.Value = null);
        }

        HostPathRules.UserOverride.Value = HostPathRules.Geteuid() + 1;
        return new Restore(() => HostPathRules.UserOverride.Value = null);
    }

    [SupportedOSPlatform("windows")]
    public static void WindowsMakePrivate(string path)
    {
        var user = WindowsIdentity.GetCurrent().User!;
        var security = new DirectoryInfo(path).GetAccessControl();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (FileSystemAccessRule rule in security.GetAccessRules(true, false, typeof(SecurityIdentifier)))
        {
            security.RemoveAccessRuleSpecific(rule);
        }

        security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(path).SetAccessControl(security);
    }

    [SupportedOSPlatform("windows")]
    private static void WindowsGrantEveryone(string path, FileSystemRights rights)
    {
        var everyone = new SecurityIdentifier(WellKnownSidType.WorldSid, null);
        var rule = new FileSystemAccessRule(everyone, rights, InheritanceFlags.None, PropagationFlags.None, AccessControlType.Allow);
        if (Directory.Exists(path))
        {
            var directory = new DirectoryInfo(path);
            var security = directory.GetAccessControl();
            security.AddAccessRule(rule);
            directory.SetAccessControl(security);
            return;
        }

        var file = new FileInfo(path);
        var fileSecurity = file.GetAccessControl();
        fileSecurity.AddAccessRule(rule);
        file.SetAccessControl(fileSecurity);
    }

    private static void WindowsJunction(string link, string target)
    {
        var info = new ProcessStartInfo("cmd.exe") { RedirectStandardOutput = true, RedirectStandardError = true };
        info.ArgumentList.Add("/c");
        info.ArgumentList.Add("mklink");
        info.ArgumentList.Add("/J");
        info.ArgumentList.Add(link);
        info.ArgumentList.Add(target);
        using var process = Process.Start(info)!;
        var output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0)
        {
            throw new IOException($"could not create the junction '{link}': {output}");
        }
    }

    private sealed class Restore(Action undo) : IDisposable
    {
        public void Dispose() => undo();
    }
}

internal static class EngineProcess
{
    public static ProcessStartInfo Info(params string[] arguments)
    {
        var info = new ProcessStartInfo(DotnetHost())
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        info.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "reelbolt-engine.dll"));
        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        return info;
    }

    public static string DotnetHost()
    {
        var current = Environment.ProcessPath!;
        if (string.Equals(Path.GetFileNameWithoutExtension(current), "dotnet", StringComparison.OrdinalIgnoreCase))
        {
            return current;
        }

        var fromEnvironment = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
        if (!string.IsNullOrEmpty(fromEnvironment) && File.Exists(fromEnvironment))
        {
            return fromEnvironment;
        }

        var installRoot = Path.GetFullPath(Path.Combine(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", ".."));
        return Path.Combine(installRoot, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
    }
}
