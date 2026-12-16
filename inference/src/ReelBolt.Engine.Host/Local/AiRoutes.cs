using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using ReelBolt.Engine.Local;

namespace ReelBolt.Engine.Host.Local;

internal sealed record AiServices(AiAccess Access, IAiOperations Operations, AiJobs Jobs, IPictureConverter? Converter = null);

internal static class AiRoutes
{
    private const decimal EstimateEpsilon = 0.0001m;
    private const string Base = "/projects/{projectId:guid}/local/ai";

    public static void Map(RouteGroupBuilder app)
    {
        app.MapGet(Base + "/{capability}", Status);
        app.MapPut(Base + "/{capability}/consent", Allow);
        app.MapDelete(Base + "/{capability}/consent", Revoke);
        app.MapPost(Base + "/{capability}/estimate", Estimate);
        app.MapPost(Base + "/{capability}/start", Start);
        app.MapGet(Base + "/jobs/{jobId:guid}", Job);
        app.MapPost(Base + "/jobs/{jobId:guid}/cancel", Cancel);
    }

    private static IResult Status(LocalStore store, AiServices services, Guid projectId, string capability) =>
        Gate(store, projectId, capability) ?? StatusBody(services, projectId, capability);

    private static IResult Allow(LocalStore store, AiServices services, Guid projectId, string capability)
    {
        if (Gate(store, projectId, capability) is { } failure)
        {
            return failure;
        }

        return services.Access.Allow(projectId, capability, DateTimeOffset.UtcNow) is { } refusal
            ? Refuse(refusal)
            : StatusBody(services, projectId, capability);
    }

    private static IResult Revoke(LocalStore store, AiServices services, Guid projectId, string capability)
    {
        if (Gate(store, projectId, capability) is { } failure)
        {
            return failure;
        }

        services.Access.Revoke(projectId, capability);
        return StatusBody(services, projectId, capability);
    }

    private static async Task<IResult> Estimate(HttpContext context, LocalStore store, AiServices services, Guid projectId, string capability)
    {
        if (Gate(store, projectId, capability) is { } failure)
        {
            return failure;
        }

        var (parameters, _, bad) = await ReadAsync(context).ConfigureAwait(false);
        if (bad is not null)
        {
            return bad;
        }

        if (services.Access.Refusal(projectId, capability) is { } refusal)
        {
            return Results.Json(EstimateBody(null, false, refusal.Code, refusal.Message));
        }

        if (await AiImageSources.AttachAsync(store, projectId, capability, parameters!, services.Access.Config.Capability(capability).Mode, services.Converter, context.RequestAborted).ConfigureAwait(false) is { } sourceFailure)
        {
            return sourceFailure;
        }

        var outcome = await Priced(context, services, capability, parameters!).ConfigureAwait(false);
        return outcome.Failure is { } priced
            ? priced
            : Results.Json(EstimateBody(outcome.Estimate, outcome.Refusal is null, outcome.Refusal?.Code, outcome.Refusal?.Message));
    }

    private static async Task<IResult> Start(HttpContext context, LocalStore store, AiServices services, Guid projectId, string capability)
    {
        if (Gate(store, projectId, capability) is { } failure)
        {
            return failure;
        }

        var (parameters, accepted, bad) = await ReadAsync(context).ConfigureAwait(false);
        if (bad is not null)
        {
            return bad;
        }

        if (services.Access.Refusal(projectId, capability) is { } refusal)
        {
            return Refuse(refusal);
        }

        if (await AiImageSources.AttachAsync(store, projectId, capability, parameters!, services.Access.Config.Capability(capability).Mode, services.Converter, context.RequestAborted).ConfigureAwait(false) is { } sourceFailure)
        {
            return sourceFailure;
        }

        if ((services.Operations.For(capability) as IAiVideoOptions) is { } checkable)
        {
            try
            {
                checkable.Validate(parameters!);
            }
            catch (AiParameterException ex)
            {
                return Failed(ex);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
            {
                return Failed(ex);
            }
        }

        if (accepted is null)
        {
            if (capability == AiCapabilityIds.Image && services.Access.Config.Image.Mode == AiModes.Key
                && (await Priced(context, services, capability, parameters!).ConfigureAwait(false)).Refusal is { Code: AiAccess.PriceUnavailableCode } unpriced)
            {
                return Refuse(unpriced);
            }

            return Refuse(new AiRefusal(AiAccess.EstimateNotAcceptedCode, AiAccess.EstimateNotAcceptedMessage));
        }

        if (!services.Jobs.TryReserve(capability))
        {
            return Refuse(new AiRefusal(AiAccess.BusyCode, AiAccess.BusyMessage));
        }

        var begun = false;
        try
        {
            var outcome = await Priced(context, services, capability, parameters!).ConfigureAwait(false);
            if (outcome.Failure is { } priced)
            {
                return priced;
            }

            if (outcome.Refusal is { } declined)
            {
                return Refuse(declined);
            }

            var fresh = outcome.Estimate!;
            if (Changed(accepted, fresh))
            {
                return ChangedRefusal(accepted, fresh);
            }

            var bound = fresh with { High = accepted.High };
            if (services.Access.SpendRefusal(capability, bound) is { } overCap)
            {
                return Refuse(overCap);
            }

            var operation = services.Operations.For(capability)!;
            try
            {
                var remote = await operation.StartAsync(parameters!, bound, context.RequestAborted).ConfigureAwait(false);
                begun = true;
                var job = services.Jobs.Begin(projectId, operation, remote);
                return Results.Json(new JsonObject { ["jobId"] = job.Id.ToString("D") }, statusCode: StatusCodes.Status202Accepted);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return Failed(ex);
            }
        }
        finally
        {
            if (!begun)
            {
                services.Jobs.Release(capability);
            }
        }
    }

    private static bool Changed(AcceptedEstimate accepted, AiEstimate fresh) =>
        fresh.Kind != accepted.Kind || fresh.High is not { } high || high > accepted.High + EstimateEpsilon;

    private static IResult ChangedRefusal(AcceptedEstimate accepted, AiEstimate fresh)
    {
        var unit = fresh.Kind == AiEstimateKinds.Credits ? "credits" : "USD";
        var message = fresh.Kind != accepted.Kind
            ? "The way this is paid for changed since you accepted the estimate. Review the new estimate and accept it again."
            : fresh.High is null
            ? "The price can no longer be worked out, so nothing was started. Review the estimate and accept it again."
            : $"The price is now {fresh.High?.ToString("0.##", CultureInfo.InvariantCulture)} {unit}, above the {accepted.High.ToString("0.##", CultureInfo.InvariantCulture)} you accepted. Review the new estimate and accept it again.";
        return ApiResults.FlatWith(
            StatusCodes.Status409Conflict, AiAccess.EstimateChangedCode, message,
            new { estimate = new { kind = fresh.Kind, high = fresh.High } });
    }

    private static IResult Job(LocalStore store, AiServices services, Guid projectId, Guid jobId) =>
        MediaRoutes.FindProject(store, projectId) is null
            ? MediaRoutes.ProjectNotFound()
            : services.Jobs.Get(projectId, jobId) is { } job ? Results.Json(JobBody(job)) : JobNotFound();

    private static async Task<IResult> Cancel(LocalStore store, AiServices services, Guid projectId, Guid jobId)
    {
        if (MediaRoutes.FindProject(store, projectId) is null)
        {
            return MediaRoutes.ProjectNotFound();
        }

        return await services.Jobs.CancelAsync(projectId, jobId).ConfigureAwait(false) is { } job ? Results.Json(JobBody(job)) : JobNotFound();
    }

    private static async Task<PricedOutcome> Priced(HttpContext context, AiServices services, string capability, JsonObject parameters)
    {
        var operation = services.Operations.For(capability);
        if (operation is null)
        {
            return new PricedOutcome(null, null, Refuse(services.Access.Unavailable(capability) ?? new AiRefusal(AiAccess.NotConfiguredCode, "This is not set up.")));
        }

        try
        {
            var estimate = await operation.EstimateAsync(parameters, context.RequestAborted).ConfigureAwait(false);
            var declined = !estimate.Affordable
                ? new AiRefusal(estimate.Code ?? "INSUFFICIENT_CREDITS", estimate.Message ?? "This is not affordable.")
                : services.Access.SpendRefusal(capability, estimate);
            return new PricedOutcome(estimate, declined, null);
        }
        catch (AiRefusalException ex) when (ex.Code is not AiAccess.EndpointInternalCode)
        {
            return new PricedOutcome(null, new AiRefusal(ex.Code, ex.Message), null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new PricedOutcome(null, null, Failed(ex));
        }
    }

    private static IResult Failed(Exception ex)
    {
        if (ex is AiParameterException)
        {
            return ApiResults.Flat(StatusCodes.Status400BadRequest, ((AiParameterException)ex).Code, ex.Message);
        }

        var failure = AiFailures.Of(ex);
        return failure.Code == AiAccess.ProviderFailedCode
            ? ApiResults.Flat(StatusCodes.Status502BadGateway, failure.Code, failure.Message)
            : Refuse(failure);
    }

    private static async Task<(JsonObject? Parameters, AcceptedEstimate? Accepted, IResult? Failure)> ReadAsync(HttpContext context)
    {
        try
        {
            var body = await JsonNode.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted).ConfigureAwait(false);
            if (body is JsonObject { } root && root["params"] is JsonObject parameters)
            {
                return (parameters, AcceptedFrom(root), null);
            }
        }
        catch (JsonException)
        {
        }

        return (null, null, ApiResults.Flat(StatusCodes.Status400BadRequest, "invalid_request", "The body must be a JSON object with a 'params' object."));
    }

    private static AcceptedEstimate? AcceptedFrom(JsonObject root)
    {
        if (root["acceptEstimate"] is not JsonValue flag || !flag.TryGetValue<bool>(out var on) || !on)
        {
            return null;
        }

        if (root["acceptedEstimate"] is JsonObject { } estimate
            && estimate["kind"] is JsonValue kind && kind.TryGetValue<string>(out var name)
            && (name == AiEstimateKinds.Credits || name == AiEstimateKinds.ProviderUsd)
            && estimate["high"] is JsonValue amount && amount.TryGetValue<decimal>(out var high) && high >= 0)
        {
            return new AcceptedEstimate(name, high);
        }

        return null;
    }

    private static IResult? Gate(LocalStore store, Guid projectId, string capability)
    {
        if (MediaRoutes.FindProject(store, projectId) is null)
        {
            return MediaRoutes.ProjectNotFound();
        }

        return AiCapabilityIds.IsKnown(capability)
            ? null
            : ApiResults.Flat(StatusCodes.Status404NotFound, "not_found", "That AI capability does not exist. Use voice, video or image.");
    }

    private static IResult Refuse(AiRefusal refusal) =>
        ApiResults.Flat(StatusCodes.Status409Conflict, refusal.Code, refusal.Message);

    private static IResult JobNotFound() =>
        ApiResults.Flat(StatusCodes.Status404NotFound, "not_found", "No AI job with that id exists.");

    private static JsonObject EstimateBody(AiEstimate? estimate, bool affordable, string? code, string? message)
    {
        var body = new JsonObject { ["estimate"] = estimate is null ? null : EstimateNode(estimate), ["affordable"] = affordable };
        if (code is not null)
        {
            body["code"] = code;
            body["message"] = message;
        }

        return body;
    }

    private static JsonObject EstimateNode(AiEstimate estimate)
    {
        var node = new JsonObject { ["kind"] = estimate.Kind, ["low"] = estimate.Low, ["high"] = estimate.High };
        if (estimate.BalanceCredits is { } balance)
        {
            node["balanceCredits"] = balance;
        }

        return node;
    }

    private static JsonObject JobBody(AiJobView job)
    {
        var body = new JsonObject
        {
            ["jobId"] = job.Id.ToString("D"),
            ["capability"] = job.Capability,
            ["state"] = job.State,
            ["errorCode"] = job.ErrorCode,
            ["message"] = job.Message,
            ["fileId"] = job.FileId?.ToString("D"),
        };
        if (job.MessageCode is { } code)
        {
            body["messageCode"] = code;
        }

        return body;
    }

    private static IResult StatusBody(AiServices services, Guid projectId, string capability)
    {
        var status = services.Access.Status(projectId, capability);
        var body = new JsonObject
        {
            ["mode"] = status.Mode,
            ["available"] = status.Available,
            ["reason"] = status.Reason,
            ["providerHost"] = status.ProviderHost,
            ["cloud"] = status.Cloud,
            ["consent"] = status.Consent,
            ["consentedAt"] = status.ConsentedAt?.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", CultureInfo.InvariantCulture),
            ["consentedTo"] = status.ConsentedTo,
            ["capUsd"] = status.CapUsd,
        };
        if (capability == AiCapabilityIds.Image)
        {
            var options = status.Available ? (services.Operations.For(capability) as IAiVideoOptions)?.Options() : null;
            body["aspectRatios"] = Labels(options?.AspectRatios);
        }

        if (capability == AiCapabilityIds.Video)
        {
            var options = status.Available ? (services.Operations.For(capability) as IAiVideoOptions)?.Options() : null;
            body["resolutions"] = Labels(options?.Resolutions);
            body["aspectRatios"] = Labels(options?.AspectRatios);
        }

        return Results.Json(body);
    }

    private static JsonArray? Labels(IReadOnlyList<string>? labels) =>
        labels is null ? null : new JsonArray(labels.Select(label => (JsonNode?)JsonValue.Create(label)).ToArray());

    private sealed record AcceptedEstimate(string Kind, decimal High);

    private sealed record PricedOutcome(AiEstimate? Estimate, AiRefusal? Refusal, IResult? Failure);
}
