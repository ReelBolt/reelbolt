using ReelBolt.Shared.Analysis;
using ReelBolt.Shared.IntegrationEvents;

namespace ReelBolt.WorkflowEngine.Services.Video;

/// <summary>What a screening kind is given to run on one file.</summary>
public sealed record ScreeningRun(string LocalPath, MediaProbeResult Source);

/// <summary>
/// One screening kind's producer. A layer adds its kind by adding a class that implements this interface; every
/// implementation in this assembly is registered by <see cref="ScreeningProducerRegistration.AddScreeningProducers"/>
/// and is resolved with its own dependencies. Nothing else is edited.
/// </summary>
public interface IScreeningProducer
{
    string Kind { get; }

    Task<MediaAnalysisKindOutcome> RunAsync(ScreeningRun run, CancellationToken ct);
}

public static class ScreeningProducerRegistration
{
    public static IServiceCollection AddScreeningProducers(this IServiceCollection services)
    {
        foreach (Type producer in ScreeningHandlers.TypesOf<IScreeningProducer>(typeof(IScreeningProducer).Assembly))
            services.AddSingleton(typeof(IScreeningProducer), producer);
        return services;
    }
}

public sealed partial class MediaAnalysisService
{
    private async Task<MediaAnalysisKindOutcome> ScreeningAsync(string kind, string localPath, MediaProbeResult source, CancellationToken ct)
    {
        if (ScreeningGate.RefuseWhenOff(kind, screening?.Value.Enabled == true) is { } off)
            return Fail(kind, off.Code);

        if (ScreeningGate.IsReadOnly(kind))
            return Fail(kind, ScreeningCodes.ReadOnly);

        if (ScreeningGate.IsUnbuilt(kind))
            return Fail(kind, ScreeningCodes.KindNotBuilt);

        IScreeningProducer? producer = screeningProducers?.FirstOrDefault(p => p.Kind == kind);
        if (producer is null)
            return Fail(kind, ScreeningCodes.KindNotBuilt);

        return await producer.RunAsync(new ScreeningRun(localPath, source), ct).ConfigureAwait(false);
    }
}
