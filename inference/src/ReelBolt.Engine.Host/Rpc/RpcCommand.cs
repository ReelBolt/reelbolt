namespace ReelBolt.Engine.Host.Rpc;

internal static class RpcCommand
{
    public static async Task<int> RunAsync(Stream input, Stream output, TextWriter log, CancellationToken stop)
    {
        var connection = new RpcConnection(input, output, log);
        using var methods = new EngineMethods();
        methods.RegisterOn(connection);
        await connection.RunAsync(stop).ConfigureAwait(false);
        return connection.Faulted ? 1 : 0;
    }
}
