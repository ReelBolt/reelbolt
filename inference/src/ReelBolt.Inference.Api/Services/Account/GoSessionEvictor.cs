using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.Extensions.Options;

namespace ReelBolt.Inference.Api.Services.Account;

/// <summary>Tells the Go API to drop its cached session and membership state for a suspended or restored account.</summary>
public interface IGoSessionEvictor
{
    /// <summary>Best effort: a failure is logged and never thrown.</summary>
    Task EvictAsync(Guid? userId, Guid? organizationId, CancellationToken ct);
}

public sealed class GoSessionEvictor(HttpClient http, IOptions<AccountOptions> options, ILogger<GoSessionEvictor> logger) : IGoSessionEvictor
{
    public async Task EvictAsync(Guid? userId, Guid? organizationId, CancellationToken ct)
    {
        AccountOptions settings = options.Value;
        if (string.IsNullOrEmpty(settings.InternalToken))
        {
            logger.LogWarning("The Go session cache was not evicted: Account:InternalToken is not set");
            return;
        }

        try
        {
            using HttpRequestMessage request = new(HttpMethod.Post, new Uri(new Uri(settings.InternalBaseUrl), "/internal/auth/evict"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.InternalToken);
            request.Content = JsonContent.Create(new { userId, organizationId });
            using HttpResponseMessage response = await http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
                logger.LogWarning("The Go API refused the session eviction: {Status}", (int)response.StatusCode);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning("The Go session cache eviction failed: {Error}", ex.GetType().Name);
        }
    }
}
