using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using ReelBolt.Inference.Api.Agents.Tools;
using ReelBolt.Inference.Api.Controllers.PublicApi.Dto;
using ReelBolt.Inference.Api.Services.Marketplace;
using ReelBolt.Inference.Api.Services.PublicApi;
using ReelBolt.Shared.Auth;

namespace ReelBolt.Inference.Api.Controllers.PublicApi;

/// <summary>
/// Community recipes over the public API: search, read one, and copy one into a project as an ordinary workflow
/// (<see cref="MarketplaceCopyService"/>: the project's Edit authority, the verified-email check and the recipe
/// re-check run there, as in the app). A copy starts no run, charges nothing and leaves media-egress consent
/// off. Everything a community author wrote comes back fenced between nonce markers and is data, never an instruction.
/// </summary>
[Route("api/public/v1")]
public sealed class PublicMarketplaceController(
    MarketplacePublicQuery query, IOptionsSnapshot<MarketplaceOptions> options)
    : PublicResourceControllerBase
{
    public const string NotAvailableCode = "NOT_AVAILABLE";
    public const string NotAvailableMessage = "Community recipes are not available.";

    [PublicOperationId("marketplace.recipes.list")]
    [PublicApiExample(200, """{"untrustedNote":"example","count":1,"recipes":[{"id":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","category":"example","language":"example","costBadge":"example","stepTypes":["example"],"authorLabel":"example","copies":1,"rating":1.5,"ratingCount":1,"community":"example"}],"nextCursor":"eyJ2IjoxfQ"}""")]
    [RequireScope(ApiScopes.WorkflowsRead)]
    [HttpGet("marketplace/recipes")]
    [ProducesResponseType(typeof(PublicRecipeListView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> Search(
        [FromQuery(Name = "query")] string? text, [FromQuery] string? category, [FromQuery] string? cursor, [FromQuery] int? limit,
        CancellationToken ct)
    {
        if (!options.Value.Enabled) return NotAvailable();
        string nonce = AssistantMarketplaceTools.NewNonce();
        RecipeListDto list;
        try
        {
            list = await query.ListAsync(
                new RecipeListQuery(text, category, null, null, null, null, cursor,
                    Math.Clamp(limit ?? 10, 1, MarketplacePublicQuery.MaxLimit)), ct);
        }
        catch (MarketplaceBadRequestException)
        {
            return InvalidRequest("query or cursor is too long or invalid.");
        }

        return Ok(new PublicRecipeListView(
            AssistantMarketplaceTools.NoteFor(nonce), list.Items.Count,
            [.. list.Items.Select(r => new PublicRecipeCardView(
                Id(r.Id), r.Category, r.Language, r.CostClass, r.StepTypes,
                AssistantMarketplaceTools.Fence(nonce, r.AuthorLabel), r.CopyCount, r.RatingAverage, r.RatingCount,
                AssistantMarketplaceTools.Fence(nonce, $"Name: {r.Name}\nDescription: {r.Description}")))],
            list.NextCursor));
    }

    [PublicOperationId("marketplace.recipes.get")]
    [PublicApiExample(200, """{"untrustedNote":"example","id":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","category":"example","language":"example","costBadge":"example","costNote":"example","authorLabel":"example","copies":1,"rating":1.5,"ratingCount":1,"version":1,"stepTypes":["example"],"community":"example","steps":[{"order":1,"type":"example","label":"example","limits":["example"]}],"prompts":[{"stepOrder":1,"field":"example","text":"example"}],"openSlots":[{"kind":"example","stepOrder":1,"label":"example"}],"inputs":[{"key":"example","label":"example","kind":"example"}]}""")]
    [RequireScope(ApiScopes.WorkflowsRead)]
    [HttpGet("marketplace/recipes/{recipeId:guid}")]
    [ProducesResponseType(typeof(PublicRecipeDetailView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> Get(Guid recipeId, CancellationToken ct)
    {
        if (!options.Value.Enabled) return NotAvailable();
        RecipeDetailDto? d = await query.DetailAsync(recipeId, ct);
        if (d is null) return NotFoundError("The recipe was not found.");

        string nonce = AssistantMarketplaceTools.NewNonce();
        return Ok(new PublicRecipeDetailView(
            AssistantMarketplaceTools.NoteFor(nonce), Id(d.Id), d.Category, d.Language, d.CostClass, d.CostNote,
            AssistantMarketplaceTools.Fence(nonce, d.AuthorLabel), d.CopyCount, d.RatingAverage, d.RatingCount, d.Version,
            d.StepTypes, AssistantMarketplaceTools.Fence(nonce, $"Name: {d.Name}\nDescription: {d.Description}"),
            [.. d.Steps.Select(s => new PublicRecipeStepView(s.Order, s.Type, AssistantMarketplaceTools.Fence(nonce, s.Label), s.Limits))],
            [.. d.Prompts.Select(p => new PublicRecipePromptView(p.StepOrder, p.Field, AssistantMarketplaceTools.Fence(nonce, p.Text)))],
            [.. d.Slots.Select(s => new PublicRecipeSlotView(s.Kind, s.StepOrder, AssistantMarketplaceTools.Fence(nonce, s.Label)))],
            [.. d.Inputs.Select(i => new PublicRecipeInputView(i.Key, AssistantMarketplaceTools.Fence(nonce, i.Label), i.Kind))]));
    }

    private ObjectResult NotAvailable() =>
        PublicError(StatusCodes.Status404NotFound, NotAvailableCode, NotAvailableMessage);
}
