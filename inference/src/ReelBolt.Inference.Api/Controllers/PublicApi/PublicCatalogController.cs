using ReelBolt.Inference.Api.Controllers.PublicApi.Dto;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using ReelBolt.Inference.Api.Services.PublicApi;
using ReelBolt.Shared.Auth;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;

namespace ReelBolt.Inference.Api.Controllers.PublicApi;

/// <summary>
/// <c>/api/public/v1/step-catalog</c> and <c>/step-schemas</c>: the workflow step types, what each needs and
/// produces, and the JSON schema of its configuration. Read-only platform metadata, the same sources the
/// assistant's GetStepCatalog and ListStepSchemas read.
/// </summary>
[Route("api/public/v1")]
public sealed class PublicCatalogController(StepConfigSchemaExporter schemas) : PublicResourceControllerBase
{
    [RequireScope(ApiScopes.WorkflowsRead)]
    [PublicOperationId("catalog.steps")]
    [PublicApiExample(200, """{"steps":[{"stepType":"example","purpose":"example","costClass":"example","needs":[{"kind":"example","description":"Example text","lintRule":"example"}],"produces":{"shape":"example","outputContract":"example","readableBy":["example"]},"readsFromRun":["example"],"pairsWith":[{"next":"example","via":"example"}],"commonMistakes":[{"ruleId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","name":"Example","fix":"example"}],"configFields":{"options":{"propertyNameCaseInsensitive":true},"parent":{"options":{"propertyNameCaseInsensitive":null},"parent":{"options":null,"parent":null,"root":null},"root":{"options":null,"parent":null,"root":null}},"root":{"options":{"propertyNameCaseInsensitive":null},"parent":{"options":null,"parent":null,"root":null},"root":{"options":null,"parent":null,"root":null}}},"bindableFields":[{"path":"folder/example.txt","mode":"example","types":[],"label":"example","min":1.5,"max":1.5,"maxLength":1,"choices":[],"governedByBriefField":"example","capabilities":[],"valueKind":"example"}],"lanes":["example"]}]}""")]
    [HttpGet("step-catalog")]
    [ProducesResponseType(typeof(PublicStepCatalogView), StatusCodes.Status200OK)]
    public ActionResult GetStepCatalog()
    {
        IReadOnlyList<StepCard> steps = StepCatalog.GetAll(includeBindableFields: true);
        return Ok(new PublicStepCatalogView(steps));
    }

    [RequireScope(ApiScopes.WorkflowsRead)]
    [PublicOperationId("catalog.stepSchemas")]
    [PublicApiExample(200, """[{"stepType":"example","hasConfig":true,"schema":{"options":{"propertyNameCaseInsensitive":true},"parent":{"options":{"propertyNameCaseInsensitive":true},"parent":{"options":{"propertyNameCaseInsensitive":null},"parent":{"options":null,"parent":null,"root":null},"root":{"options":null,"parent":null,"root":null}},"root":{"options":{"propertyNameCaseInsensitive":null},"parent":{"options":null,"parent":null,"root":null},"root":{"options":null,"parent":null,"root":null}}},"root":{"options":{"propertyNameCaseInsensitive":true},"parent":{"options":{"propertyNameCaseInsensitive":null},"parent":{"options":null,"parent":null,"root":null},"root":{"options":null,"parent":null,"root":null}},"root":{"options":{"propertyNameCaseInsensitive":null},"parent":{"options":null,"parent":null,"root":null},"root":{"options":null,"parent":null,"root":null}}}}}]""")]
    [HttpGet("step-schemas")]
    [ProducesResponseType(typeof(IReadOnlyList<PublicStepSchemaView>), StatusCodes.Status200OK)]
    public ActionResult StepSchemas()
    {
        Dictionary<string, StepConfigSchemaResult> all = schemas.GetAllSchemas();
        List<PublicStepSchemaView> result = [];
        foreach (StepType stepType in Enum.GetValues<StepType>().Where(t => !StepCatalog.IsHidden(t)))
        {
            string name = stepType.ToString();
            StepConfigSchemaResult schema = all[name];
            result.Add(new PublicStepSchemaView(name, schema.HasConfig, schema.Schema));
        }

        return Ok(result);
    }
}
