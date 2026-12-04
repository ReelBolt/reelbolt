using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using ReelBolt.Shared.Workflows;

namespace ReelBolt.WorkflowEngine.Execution.RunTimeline;

/// <summary>
/// Removes a render a step uploaded during an attempt whose timeline commit was refused. The attempt is refunded and
/// keeps nothing of value, so the film it uploaded must not stay at its final key where anything could serve it.
/// </summary>
public interface IRefusedRenderDiscarder
{
    Task DiscardAsync(Guid projectId, Guid executionId, Guid stepResultId, string storageKey, CancellationToken ct);
}

/// <inheritdoc cref="IRefusedRenderDiscarder"/>
public sealed class RefusedRenderDiscarder(IAmazonS3 s3, IConfiguration configuration, ILogger<RefusedRenderDiscarder> logger) : IRefusedRenderDiscarder
{
    private readonly string _bucket = configuration["MinIO:BucketName"] ?? "reelforge";

    public async Task DiscardAsync(Guid projectId, Guid executionId, Guid stepResultId, string storageKey, CancellationToken ct)
    {
        // Only this step result's own render: projects/{project}/outputFiles/{execution}/{stepResult}/file. A key without
        // the step-result segment is shared by every attempt and iteration of the run, so it is never deleted here.
        if (stepResultId == Guid.Empty
            || !storageKey.StartsWith($"projects/{projectId}/outputFiles/{executionId}/{stepResultId:N}/", StringComparison.Ordinal)
            || storageKey.Contains("..", StringComparison.Ordinal))
            return;

        foreach (string? key in new[] { storageKey, RenderEventManifest.SidecarKeyFor(storageKey) })
        {
            if (key is null)
                continue;
            try
            {
                await s3.DeleteObjectAsync(new DeleteObjectRequest { BucketName = _bucket, Key = key }, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Best effort: the retention sweep is the backstop.
                logger.LogWarning(ex, "Could not remove the render {StorageKey} of a refused step attempt", key);
            }
        }
    }
}
