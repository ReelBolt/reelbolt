namespace ReelBolt.Engine.Host.Local;

internal static class RoutePath
{
    public static bool Is(PathString path, string template) =>
        Segments(path.Value).SequenceEqual(Segments(template), StringComparer.OrdinalIgnoreCase);

    private static string[] Segments(string? value) =>
        (value ?? string.Empty).Split('/', StringSplitOptions.RemoveEmptyEntries);
}
