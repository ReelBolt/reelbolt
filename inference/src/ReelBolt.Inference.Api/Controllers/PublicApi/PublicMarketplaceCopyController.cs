using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using ReelBolt.Inference.Api.Agents.Tools;
using ReelBolt.Inference.Api.Controllers.PublicApi.Dto;
using ReelBolt.Inference.Api.Services.Auth;
using ReelBolt.Inference.Api.Services.Marketplace;
using ReelBolt.Inference.Api.Services.PublicApi;
using ReelBolt.Shared.Auth;
using ReelBolt.Shared.Data.Models;

namespace ReelBolt.Inference.Api.Controllers.PublicApi;

/// <summary>Copies a community recipe into a project (project route; Edit authority checked here and again in the copy service).</summary>
[Route("api/public/v1/projects/{projectId:guid}")]
public sealed class PublicMarketplaceCopyController : PublicResourceControllerBase
{
    private readonly IProjectAccessService _projectAccess;
    private readonly MarketplaceCopyService copy;
    private readonly IOptionsSnapshot<MarketplaceOptions> options;

    public PublicMarketplaceCopyController(
        IProjectAccessService projectAccess, MarketplaceCopyService copy, IOptionsSnapshot<MarketplaceOptions> options)
    {
        _projectAccess = projectAccess;
        this.copy = copy;
        this.options = options;
    }

    [PublicOperationId("projects.marketplaceCopies.create")]
    [PublicApiExample(200, """{"untrustedNote":"example","workflowId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","workflowName":"example","alreadyCopied":true,"needs":[{"need":"example","message":"Example text","action":"example","stepOrder":1}]}""", Request = """{"recipeId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","name":"Example"}""")]
    [Idempotent]
    [RequireScope(ApiScopes.WorkflowsWrite)]
    [HttpPost("marketplace-copies")]
    [ProducesResponseType(typeof(PublicMarketplaceCopyView), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(PublicMarketplaceCopyView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult> Copy(Guid projectId, [FromBody] PublicMarketplaceCopyRequest? request, CancellationToken ct)
    {
        if (!options.Value.Enabled)
            return PublicError(StatusCodes.Status404NotFound, PublicMarketplaceController.NotAvailableCode, PublicMarketplaceController.NotAvailableMessage);
        if (request?.RecipeId is not Guid recipeId || recipeId == Guid.Empty)
            return InvalidRequest("recipeId is required.");

        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.Edit, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);

        MarketplaceResult<CopyOutcome> result = await copy.CopyAsync(projectId, recipeId, new CopyRecipeRequest(request.Name), ct);
        if (result.Value is not { } outcome)
        {
            MarketplaceError e = result.Error ?? new MarketplaceError(StatusCodes.Status404NotFound);
            return e.Code is null
                ? PublicError(e.Status, e.Status == StatusCodes.Status403Forbidden ? PublicApiErrorCodes.Forbidden : PublicApiErrorCodes.NotFound,
                    e.Status == StatusCodes.Status403Forbidden ? "You may not copy a recipe into this project." : "The project or recipe was not found.")
                : PublicError(e.Status, e.Code, e.Message ?? "This recipe cannot be copied right now.");
        }

        string nonce = AssistantMarketplaceTools.NewNonce();
        PublicMarketplaceCopyView view = new(
            AssistantMarketplaceTools.NoteFor(nonce), Id(outcome.Body.WorkflowId),
            AssistantMarketplaceTools.Fence(nonce, outcome.Body.Name), outcome.AlreadyCopied,
            [.. outcome.Body.Needs.Select(n => new PublicMarketplaceNeedView(n.Need, n.Message, n.Action, n.StepOrder))]);
        return StatusCode(outcome.AlreadyCopied ? StatusCodes.Status200OK : StatusCodes.Status201Created, view);
    }
}
