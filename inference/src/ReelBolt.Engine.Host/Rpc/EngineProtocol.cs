namespace ReelBolt.Engine.Host.Rpc;

internal static class EngineProtocol
{
    public const int Version = 1;
    public const string RendererVersion = ReelBolt.WorkflowEngine.Services.Video.TimelineRender.RegionRecipeHasher.RendererVersion;

    public static readonly string[] UnavailableMethods = [];
}
