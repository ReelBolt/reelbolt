namespace ReelBolt.Engine.Host.Local;

internal static class LocalCommands
{
    public static void Register(IDictionary<string, Func<string[], CancellationToken, Task<int>>> registry)
    {
        registry["serve"] = (args, stop) => ServeCommand.RunAsync(args, Console.Out, stop);
        registry["mcp"] = (args, stop) => McpCommand.RunAsync(args, stop);
        registry["version"] = (_, _) =>
        {
            Console.Out.WriteLine(EngineVersion.Current);
            return Task.FromResult(0);
        };
    }
}
