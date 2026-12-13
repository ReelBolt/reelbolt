using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;

namespace ReelBolt.WorkflowEngine.Services.Video.TimelineRender;

/// <summary>
/// The hosted switch for the engine binary: <c>ENGINE_PROCESS_ENABLED</c> / <c>Engine:Process:Enabled</c>
/// (default false). Off, the executor renders in process exactly as before; on, it renders through one
/// long-lived <c>reelbolt-engine rpc</c> child per hosted replica.
/// </summary>
public sealed class EngineProcessOptions
{
    public const string SectionName = "Engine:Process";

    public bool Enabled { get; set; }

    /// <summary>The published engine binary. Defaults to the image's <c>/app/engine/reelbolt-engine</c>.</summary>
    public string Path { get; set; } = "/app/engine/reelbolt-engine";

    /// <summary>The <c>initialize</c> host name; the engine logs it, nothing branches on it.</summary>
    public string HostName { get; set; } = "reelbolt-workflow-engine";

    /// <summary>Seconds to wait for the engine to answer <c>initialize</c>.</summary>
    public int StartupTimeoutSeconds { get; set; } = 30;

    /// <summary>The engine's request budget for one render; 0 keeps the engine's own ten minutes.</summary>
    public int RenderTimeoutSeconds { get; set; } = 0;
}

/// <summary>
/// The one render seam the timeline render step calls: the in-process renderer (the switch off, and every
/// test that does not opt in) or the engine process (the switch on). Both take the same environment and
/// return the same <see cref="TimelineRenderResult"/>, so everything after the render is unchanged.
/// </summary>
/// <summary>The one registration the switch uses; a DI test builds it with the switch off and on.</summary>
public static class EngineHostRegistration
{
    public static IServiceCollection AddEngineHost(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<EngineProcessOptions>(configuration.GetSection(EngineProcessOptions.SectionName));
        services.AddSingleton(sp => sp.GetRequiredService<IOptions<VideoEditingOptions>>().Value);
        services.AddSingleton(sp => sp.GetRequiredService<IOptions<EngineProcessOptions>>().Value);
        services.AddSingleton(sp => new InProcessEngineHost(
            sp.GetRequiredService<ILogger<TimelineRenderer>>()));
        services.AddSingleton<ProcessEngineClient>();
        services.AddSingleton<IEngineHost>(sp => EngineHostSelection.Select(
            sp.GetRequiredService<IOptions<EngineProcessOptions>>().Value,
            sp.GetRequiredService<InProcessEngineHost>(),
            sp.GetRequiredService<ProcessEngineClient>()));
        return services;
    }
}

public interface IEngineHost
{
    /// <summary>"in-process" or "process"; a test pins which one the switch selects.</summary>
    string Name { get; }

    Task<TimelineRenderResult> RenderAsync(
        EditTimeline document,
        TimelineRenderStepConfig config,
        IReadOnlyDictionary<AssetRef, LocalAsset> assets,
        string outputPath,
        TimelineRenderEnvironment environment,
        ReelBolt.Shared.Moderation.IContentModerationGate? moderation,
        int moderationMaxChars,
        CancellationToken ct);
}

/// <summary>
/// The one place the switch chooses a host: off is the in-process renderer, on is the engine process.
/// </summary>
public static class EngineHostSelection
{
    public static IEngineHost Select(EngineProcessOptions options, IEngineHost inProcess, IEngineHost process) =>
        options.Enabled ? process : inProcess;
}

/// <summary>The default host: exactly the call the render step always made, through <see cref="TimelineRenderer"/>.</summary>
public sealed class InProcessEngineHost : IEngineHost
{
    public InProcessEngineHost()
        : this(null)
    {
    }

    public InProcessEngineHost(ILogger? logger)
    {
        _logger = logger ?? NullLogger.Instance;
    }


    private readonly ILogger _logger;

    public string Name => "in-process";

    public Task<TimelineRenderResult> RenderAsync(
        EditTimeline document,
        TimelineRenderStepConfig config,
        IReadOnlyDictionary<AssetRef, LocalAsset> assets,
        string outputPath,
        TimelineRenderEnvironment environment,
        ReelBolt.Shared.Moderation.IContentModerationGate? moderation,
        int moderationMaxChars,
        CancellationToken ct) =>
        new TimelineRenderer(_logger, moderation, moderationMaxChars).RenderAsync(document, config, assets, outputPath, environment, ct);
}
