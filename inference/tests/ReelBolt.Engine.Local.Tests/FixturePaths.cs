namespace ReelBolt.Engine.Local.Tests;

internal static class FixturePaths
{
    public static string Raw(string path) =>
        OperatingSystem.IsWindows() ? @"\\?\" + path.Replace('/', '\\') : path;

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
