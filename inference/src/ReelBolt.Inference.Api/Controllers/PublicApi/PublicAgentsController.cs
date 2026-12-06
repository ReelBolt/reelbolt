using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ReelBolt.Inference.Api.Controllers.PublicApi.Dto;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Auth;
using ReelBolt.Inference.Api.Services.PublicApi;
using ReelBolt.Shared.Auth;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Tenancy;

namespace ReelBolt.Inference.Api.Controllers.PublicApi;

/// <summary>
/// <c>GET /api/public/v1/agents</c>: the built-in agents plus the workspace's custom ones, the same closed
/// list the dashboard's agent picker shows. An API key is a workspace Member, so a platform-admin list is
/// never reachable here.
/// </summary>
[Route("api/public/v1/agents")]
public sealed class PublicAgentsController(
    InferenceApiDbContext db, ICurrentUser currentUser, IProjectAccessService projectAccess) : PublicResourceControllerBase
{
    [RequireScope(ApiScopes.WorkflowsRead)]
    [PublicOperationId("agents.list")]
    [PublicApiExample(200, """[{"id":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","name":"Example","description":"Example text","agentType":"example","isBuiltIn":true,"color":"example","generatesOutput":true,"outputSchemaName":"example"}]""")]
    [HttpGet]
    [ProducesResponseType(typeof(IReadOnlyList<PublicAgentView>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> List(CancellationToken ct)
    {
        if (projectAccess.AuthorizeOrganization(ProjectPermission.View).ToFailure() is { } denied) return PublicRefusal(denied);

        List<AgentDefinition> agents = await db.AgentDefinitions.AsNoTracking()
            .Where(a => a.IsBuiltIn || a.OrganizationId == currentUser.OrganizationId)
            .OrderBy(a => a.Name)
            .ToListAsync(ct);
        return Ok(agents.Select(ToView).ToList());
    }

    private static PublicAgentView ToView(AgentDefinition a) => new(
        Id(a.Id), a.Name, a.Description, a.AgentType.ToString(), a.IsBuiltIn, a.Color,
        a.GeneratesOutput, a.OutputSchemaName);
}
