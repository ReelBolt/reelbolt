namespace ReelBolt.Engine.Host.Rpc;

internal static class RpcCommands
{
    public static void Register(IDictionary<string, Func<string[], CancellationToken, Task<int>>> registry)
    {
        registry["rpc"] = (_, stop) =>
        {
            var log = Console.Error;
            Console.SetOut(log);
            return RpcCommand.RunAsync(Console.OpenStandardInput(), Console.OpenStandardOutput(), log, stop);
        };
        registry["doctor"] = (args, stop) => DoctorCommand.RunAsync(args, Console.Out, stop);
    }
}
