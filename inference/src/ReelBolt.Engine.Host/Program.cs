using System.Runtime.InteropServices;
using ReelBolt.Engine.Host.Local;
using ReelBolt.Engine.Host.Rpc;

namespace ReelBolt.Engine.Host;

/// <summary>Entry point; the command registry is the extension point for new subcommands.</summary>
internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        var registry = new Dictionary<string, Func<string[], CancellationToken, Task<int>>>(StringComparer.Ordinal);
        LocalCommands.Register(registry);
        RpcCommands.Register(registry);

        if (args.Length == 0 || !registry.TryGetValue(args[0], out var command))
        {
            Console.Error.WriteLine($"usage: reelbolt-engine <{string.Join('|', registry.Keys)}> [options]");
            return 2;
        }

        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            stop.Cancel();
        };
        using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
        {
            context.Cancel = true;
            stop.Cancel();
        });
        return await command(args[1..], stop.Token).ConfigureAwait(false);
    }
}
