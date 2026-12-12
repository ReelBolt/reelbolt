namespace ReelBolt.Engine.Local.Tests;

internal static class FixturePaths
{
    public static string Raw(string path) =>
        OperatingSystem.IsWindows() ? @"\\?\" + path.Replace('/', '\\') : path;

    public static int RunTool(string tool, string arguments)
    {
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(tool, arguments)
        {
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        process.WaitForExit();
        return process.ExitCode;
    }

    public static bool MakeJunction(string link, string target)
    {
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
        {
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        process.WaitForExit();
        return process.ExitCode == 0;
    }

    public static bool CanExist(string name) =>
        !OperatingSystem.IsWindows() || !name.Any(c => c is '<' or '>' or ':' or '"' or '|' or '?' or '*' || char.IsControl(c));

    public static string DotnetHost()
    {
        var current = Environment.ProcessPath!;
        if (string.Equals(Path.GetFileNameWithoutExtension(current), "dotnet", StringComparison.OrdinalIgnoreCase))
        {
            return current;
        }

        var configured = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
        return !string.IsNullOrEmpty(configured) && File.Exists(configured) ? configured : "dotnet";
    }
}
