using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Options;
using ReelBolt.Inference.Api.Services.Affiliates;

namespace ReelBolt.Inference.Api.Controllers;

/// <summary>
/// With the affiliate programme off every partner and admin route answers a bare 404 before model binding and validation run.
/// Authorization runs first, so an anonymous caller still gets 401, as on every other flag-gated route.
/// </summary>
public sealed class AffiliatesEnabledFilter(IOptionsSnapshot<AffiliatesOptions> options) : IResourceFilter
{
    public void OnResourceExecuting(ResourceExecutingContext context)
    {
        if (!options.Value.Enabled)
            context.Result = new NotFoundResult();
    }

    public void OnResourceExecuted(ResourceExecutedContext context)
    {
    }
}
