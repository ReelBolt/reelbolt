using Microsoft.AspNetCore.Mvc;
using ReelBolt.Inference.Api.Controllers.PublicApi.Dto;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Auth;
using ReelBolt.Inference.Api.Services.Billing;
using ReelBolt.Inference.Api.Services.PublicApi;
using ReelBolt.Shared.Auth;

namespace ReelBolt.Inference.Api.Controllers.PublicApi;

/// <summary>
/// <c>GET /api/public/v1/usage</c>: the assistant's <c>GetCreditBalance</c> answer plus the included
/// assistant allowance. With billing off it answers <c>billingEnabled:false</c> and no numbers, never a
/// 404, exactly as the tool does.
/// </summary>
[Route("api/public/v1/usage")]
public sealed class PublicUsageController(
    InferenceApiDbContext db, ICurrentUser currentUser, ICreditBalanceReader balance,
    IAssistantAllowanceService? allowance = null, ICreditAccountProvisioner? trialCredits = null)
    : PublicResourceControllerBase
{
    [RequireScope(ApiScopes.UsageRead)]
    [PublicOperationId("usage.get")]
    [PublicApiExample(200, """{"billingEnabled":true,"balance":1.5,"reserved":1.5,"available":1.5,"plan":"example","renewsAt":"2026-12-06T10:00:00Z","allowanceIncludedCredits":1.5,"allowanceUsedCredits":1.5,"allowancePeriodStart":"2026-12-06T10:00:00Z","allowancePeriodEnd":"2026-12-06T10:00:00Z"}""")]
    [HttpGet]
    [ProducesResponseType(typeof(PublicUsageView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> Get(CancellationToken ct)
    {
        if (currentUser.OrganizationId is not { } organizationId || currentUser.OrgRole is null)
            return NotFoundError("The workspace was not found.");

        if (trialCredits is not null)
            await trialCredits.EnsureTrialGrantAsync(currentUser.UserId, organizationId, ct);

        CreditBalanceSnapshot? snapshot = await balance.GetAsync(organizationId, ct);
        if (snapshot is null)
            return Ok(new PublicUsageView(false));

        AssistantAllowance? included = allowance is null ? null : await allowance.GetAsync(organizationId, ct);
        return Ok(new PublicUsageView(
            true,
            snapshot.BalanceMillis / 1000.0,
            snapshot.ReservedMillis / 1000.0,
            snapshot.AvailableMillis / 1000.0,
            snapshot.Plan,
            snapshot.RenewsAt,
            included is { IncludedMillis: { } credits } ? credits / 1000.0 : null,
            included is { } a ? a.UsedMillis / 1000.0 : null,
            included?.PeriodStart,
            included?.PeriodEnd));
    }
}
