using Microsoft.AspNetCore.Mvc;
using ReelBolt.Inference.Api.Controllers.PublicApi.Dto;
using ReelBolt.Inference.Api.Services.PublicApi;
using ReelBolt.Inference.Api.Services.Workflows;
using ReelBolt.Shared.Auth;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.Apps;

namespace ReelBolt.Inference.Api.Controllers.PublicApi;

/// <summary><c>GET /api/public/v1/templates</c>: the workflow templates the deployment offers (no project involved).</summary>
[Route("api/public/v1/templates")]
public sealed class PublicTemplatesController(WorkflowTemplateProvisioningService templates) : PublicResourceControllerBase
{
    [RequireScope(ApiScopes.WorkflowsRead)]
    [PublicOperationId("templates.list")]
    [PublicApiExample(200, """{"data":[{"key":"example","name":"Example","description":"Example text","costClass":"example","requiresUserInput":true}]}""")]
    [HttpGet]
    [ProducesResponseType(typeof(PublicTemplateListView), StatusCodes.Status200OK)]
    public async Task<ActionResult> List(CancellationToken ct)
    {
        IReadOnlyList<WorkflowTemplateDefinition> available = await templates.ListRecipesAsync(ct);
        List<PublicTemplateView> data = [];
        foreach (WorkflowTemplateDefinition t in available)
        {
            string costClass = AppCostClass.Derive(AppStepFacts.FromTemplate(t));
            data.Add(new PublicTemplateView(t.Key, t.Name, t.Description, costClass, t.RequiresUserInput));
        }

        return Ok(new PublicTemplateListView(data));
    }

    [RequireScope(ApiScopes.WorkflowsRead)]
    [PublicOperationId("templates.get")]
    [PublicApiExample(200, """{"key":"example","name":"Example","description":"Example text","costClass":"example","requiresUserInput":true}""")]
    [HttpGet("{templateKey}")]
    [ProducesResponseType(typeof(PublicTemplateView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> Get(string templateKey, CancellationToken ct)
    {
        IReadOnlyList<WorkflowTemplateDefinition> available = await templates.ListRecipesAsync(ct);
        WorkflowTemplateDefinition? template = available.FirstOrDefault(
            t => string.Equals(t.Key, templateKey, StringComparison.Ordinal));
        if (template is null)
            return PublicError(StatusCodes.Status404NotFound, "template_not_found", "No workflow template has that key.");

        string costClass = AppCostClass.Derive(AppStepFacts.FromTemplate(template));
        return Ok(new PublicTemplateView(template.Key, template.Name, template.Description, costClass, template.RequiresUserInput));
    }
}
