using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.OpenApi;
using ReelBolt.Shared.Auth;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace ReelBolt.Inference.Api.Services.PublicApi;

/// <summary>
/// The <c>public-v1</c> OpenAPI document ("ReelBolt Public API"): only controllers in the <c>public-v1</c>
/// group, the ApiKey bearer scheme, per-operation <c>x-required-scopes</c>, the <c>Idempotency-Key</c>
/// header on <see cref="IdempotentAttribute"/> actions and the rate-limit headers.
/// </summary>
public static class PublicApiOpenApi
{
    public const string DocumentName = "public-v1";
    public const string SecuritySchemeName = "ApiKey";

    public static bool InPublicGroup(ApiDescription api) => api.GroupName == DocumentName;

    /// <summary>The CLI OAuth endpoints are anonymous by design: they carry no ApiKey requirement.</summary>
    public static bool IsOAuthPath(string? path) =>
        path is not null && path.Contains("/oauth/", StringComparison.OrdinalIgnoreCase);

    /// <summary>The committed/served form: OpenAPI 3.0 JSON.</summary>
    public static async Task<string> RenderAsync(Swashbuckle.AspNetCore.Swagger.ISwaggerProvider swagger)
    {
        OpenApiDocument doc = swagger.GetSwagger(DocumentName);
        return await doc.SerializeAsJsonAsync(OpenApiSpecVersion.OpenApi3_0);
    }

    public static void Configure(SwaggerGenOptions options)
    {
        options.SwaggerDoc(DocumentName, new OpenApiInfo { Title = "ReelBolt Public API", Version = "1.0.0" });
        options.DocInclusionPredicate((doc, api) => doc == DocumentName ? InPublicGroup(api) : !InPublicGroup(api));
        options.AddSecurityDefinition(SecuritySchemeName, new OpenApiSecurityScheme
        {
            Description = "A public API credential as a bearer token: an API key (`rbk_...`) or a CLI OAuth access token (`rbo_...`).",
            Type = SecuritySchemeType.Http,
            Scheme = "bearer",
            BearerFormat = "rbk_... or rbo_..."
        });
        options.AddOperationFilterInstance(new PublicApiOperationFilter());
        options.DocumentFilter<WebhookSchemasDocumentFilter>();
        options.DocumentFilter<ApiKeySecurityDocumentFilter>();
        options.DocumentFilter<OAuthDocumentationDocumentFilter>();
    }
}

/// <summary>Applies the public-only operation details; a no-op for the internal document.</summary>
public sealed class PublicApiOperationFilter : IOperationFilter
{
    public void Apply(OpenApiOperation operation, OperationFilterContext context)
    {
        if (!PublicApiOpenApi.InPublicGroup(context.ApiDescription)) return;

        // The document itself is served anonymously and is not part of the document; everything else requires the key.
        if (context.ApiDescription.RelativePath?.EndsWith("openapi.json", StringComparison.OrdinalIgnoreCase) == true)
            return;
        IEnumerable<object> metadata = context.ApiDescription.ActionDescriptor.EndpointMetadata;
        if (metadata.OfType<PublicOperationIdAttribute>().FirstOrDefault() is { } named)
            operation.OperationId = named.OperationId;
        if (PublicApiOpenApi.IsOAuthPath(context.ApiDescription.RelativePath)) return;

        string[] scopes = metadata.OfType<RequireScopeAttribute>().SelectMany(a => a.AnyOf).Distinct().OrderBy(s => s, StringComparer.Ordinal).ToArray();
        operation.Extensions ??= new Dictionary<string, IOpenApiExtension>();
        operation.Extensions["x-required-scopes"] = new JsonNodeExtension(
            new System.Text.Json.Nodes.JsonArray(scopes.Select(s => (System.Text.Json.Nodes.JsonNode?)System.Text.Json.Nodes.JsonValue.Create(s)).ToArray()));

        operation.Parameters ??= new List<IOpenApiParameter>();
        if (metadata.OfType<IdempotentAttribute>().Any(a => a.RedactFields.Length > 0))
        {
            operation.Description = (operation.Description is { Length: > 0 } d ? d + "\n\n" : "")
                + "A replay does not repeat the secret (it is null and `secretRedacted` is true); rotate it if lost.";
        }

        if (metadata.OfType<IdempotentAttribute>().Any())
        {
            operation.Parameters.Add(new OpenApiParameter
            {
                Name = "Idempotency-Key",
                In = ParameterLocation.Header,
                Required = false,
                Description = "1-200 printable ASCII characters. A repeat with the same key and body replays the first response (Idempotent-Replayed: true).",
                Schema = new OpenApiSchema { Type = JsonSchemaType.String, MaxLength = 200, MinLength = 1 },
            });
        }

        operation.Responses ??= new OpenApiResponses();
        if (metadata.OfType<PublicApiExampleAttribute>().FirstOrDefault() is { } example)
            ApplyExample(operation, example);
        ApplyBinaryResponses(operation, context.ApiDescription.ActionDescriptor.EndpointMetadata.OfType<Microsoft.AspNetCore.Mvc.ProducesAttribute>().FirstOrDefault());
        foreach ((string code, string description) in new[]
                 {
                     ("401", "api_key_required: not an API key."),
                     ("429", "rate_limited: carries Retry-After and error.resetsAt."),
                     ("500", "internal_error: an unexpected error; retry with the same Idempotency-Key where the operation takes one."),
                 })
        {
            if (!operation.Responses.ContainsKey(code))
                operation.Responses[code] = new OpenApiResponse { Description = description };
        }

        if (scopes.Length > 0 && !operation.Responses.ContainsKey("403"))
            operation.Responses["403"] = new OpenApiResponse { Description = "forbidden: the key lacks the scope in x-required-scopes, or its role or project list excludes this resource." };

        foreach ((string status, IOpenApiResponse namedResponse) in operation.Responses)
        {
            if (namedResponse is OpenApiResponse typedNamed && int.TryParse(status, out int namedStatus) && namedStatus >= 400
                && (string.IsNullOrEmpty(typedNamed.Description) || !typedNamed.Description.Contains(':', StringComparison.Ordinal)))
                typedNamed.Description = $"{PublicApiErrorCodes.ForStatus(namedStatus)}: {PublicApiErrorCodes.MessageForStatus(namedStatus)}";
        }

        foreach (OpenApiResponse response in operation.Responses.Values.OfType<OpenApiResponse>())
        {
            response.Headers ??= new Dictionary<string, IOpenApiHeader>();
            foreach (string header in new[] { "RateLimit-Limit", "RateLimit-Remaining", "RateLimit-Reset", "X-Request-Id" })
                response.Headers.TryAdd(header, new OpenApiHeader { Schema = new OpenApiSchema { Type = JsonSchemaType.String } });
        }

        // Q-2: every non-2xx response is the one error envelope, so no refusal is documented as an untyped body.
        IOpenApiSchema errorSchema = context.SchemaGenerator.GenerateSchema(
            typeof(PublicApiErrorEnvelope), context.SchemaRepository);
        foreach ((string status, IOpenApiResponse response) in operation.Responses)
        {
            if (!int.TryParse(status, out int code) || code < 400) continue;
            if (response is not OpenApiResponse typed) continue;
            typed.Content = new Dictionary<string, OpenApiMediaType>
            {
                ["application/json"] = new OpenApiMediaType { Schema = errorSchema }
            };
        }
    }

    private static void ApplyBinaryResponses(OpenApiOperation operation, Microsoft.AspNetCore.Mvc.ProducesAttribute? produces)
    {
        if (produces is null) return;
        foreach ((string status, IOpenApiResponse response) in operation.Responses!)
        {
            if (!status.StartsWith('2') || response is not OpenApiResponse { Content: null or { Count: 0 } } typed) continue;
            typed.Content = produces.ContentTypes.ToDictionary(
                type => type,
                _ => new OpenApiMediaType { Schema = new OpenApiSchema { Type = JsonSchemaType.String, Format = "binary" } });
        }
    }

    private static void ApplyExample(OpenApiOperation operation, PublicApiExampleAttribute example)
    {
        if (operation.Responses!.TryGetValue(example.Status.ToString(System.Globalization.CultureInfo.InvariantCulture), out IOpenApiResponse? response)
            && response is OpenApiResponse typed)
        {
            typed.Content ??= new Dictionary<string, OpenApiMediaType>();
            if (!typed.Content.TryGetValue("application/json", out OpenApiMediaType? media))
                typed.Content["application/json"] = media = new OpenApiMediaType();
            media.Example = System.Text.Json.Nodes.JsonNode.Parse(example.Response);
        }

        if (example.Request is { } request
            && operation.RequestBody is OpenApiRequestBody body
            && body.Content is { } content
            && content.TryGetValue("application/json", out OpenApiMediaType? requestMedia))
            requestMedia.Example = System.Text.Json.Nodes.JsonNode.Parse(request);
    }
}

/// <summary>
/// Publishes the webhook payload (<see cref="Webhooks.WebhookEventPayload"/>, its <c>data</c> and the event-type list)
/// as components of the public document: the payloads are not the response of any operation, so nothing else would
/// reference them.
/// </summary>
public sealed class WebhookSchemasDocumentFilter : IDocumentFilter
{
    public void Apply(OpenApiDocument swaggerDoc, DocumentFilterContext context)
    {
        if (swaggerDoc.Info?.Title != "ReelBolt Public API") return;

        context.SchemaGenerator.GenerateSchema(typeof(Webhooks.WebhookEventPayload), context.SchemaRepository);
        swaggerDoc.Components ??= new OpenApiComponents();
        swaggerDoc.Components.Schemas ??= new Dictionary<string, IOpenApiSchema>();
        foreach ((string name, IOpenApiSchema schema) in context.SchemaRepository.Schemas)
            swaggerDoc.Components.Schemas.TryAdd(name, schema);
    }
}

/// <summary>
/// Q-2: every public operation carries the <c>ApiKey</c> bearer requirement (the document endpoint, served
/// anonymously, does not). It is applied here, not per operation, because a scheme reference only serializes once it
/// is bound to the document that defines the scheme; one made inside an operation filter has no host and wrote <c>{}</c>.
/// </summary>
public sealed class ApiKeySecurityDocumentFilter : IDocumentFilter
{
    public void Apply(OpenApiDocument swaggerDoc, DocumentFilterContext context)
    {
        if (swaggerDoc.Info?.Title != "ReelBolt Public API" || swaggerDoc.Paths is null) return;

        // Only the ApiKey scheme belongs to this document: drop the dashboard's JWT scheme and the root requirement.
        swaggerDoc.Security = null;
        if (swaggerDoc.Components?.SecuritySchemes is { } schemes)
            foreach (string name in schemes.Keys.Where(n => n != PublicApiOpenApi.SecuritySchemeName).ToArray())
                schemes.Remove(name);

        // A refusal passes every extra of the source gate through (required, balance, plan, ...), so the error
        // body is open: the declared members are documented, any other member is allowed.
        if (swaggerDoc.Components?.Schemas is { } all
            && all.TryGetValue(nameof(PublicApiErrorBody), out IOpenApiSchema? body) && body is OpenApiSchema errorBody)
        {
            errorBody.AdditionalPropertiesAllowed = true;
            errorBody.AdditionalProperties = new OpenApiSchema();
        }

        foreach ((string path, IOpenApiPathItem item) in swaggerDoc.Paths)
        {
            if (path.EndsWith("openapi.json", StringComparison.OrdinalIgnoreCase)
                || PublicApiOpenApi.IsOAuthPath(path) || item.Operations is null) continue;
            foreach (OpenApiOperation operation in item.Operations.Values)
            {
                operation.Security =
                [
                    new OpenApiSecurityRequirement
                    {
                        { new OpenApiSecuritySchemeReference(PublicApiOpenApi.SecuritySchemeName, swaggerDoc), new List<string>() }
                    }
                ];
            }
        }
    }
}

/// <summary>
/// Documents the CLI OAuth endpoints completely: typed success bodies, the named refusals (400, 401, 403, 429),
/// the 302 redirects of the browser steps, <c>application/x-www-form-urlencoded</c> request bodies (RFC 6749) and an
/// example on every operation. They are anonymous or session-bound, so they carry no <c>x-required-scopes</c>; the scopes a
/// token holds are chosen at the consent step and listed in the token response.
/// </summary>
public sealed class OAuthDocumentationDocumentFilter : IDocumentFilter
{
    private const string FormContentType = "application/x-www-form-urlencoded";

    private const string TokenExample =
        """{"access_token":"rbo_example","token_type":"Bearer","expires_in":3600,"refresh_token":"rbr_example","scope":"projects.read files.read"}""";

    private const string DeviceExample =
        """{"device_code":"example-device-code","user_code":"ABCD-EFGH","verification_uri":"https://app.example.com/api/public/v1/oauth/device","verification_uri_complete":"https://app.example.com/api/public/v1/oauth/device?user_code=ABCD-EFGH","expires_in":600,"interval":5}""";

    private static readonly IReadOnlyDictionary<string, string> RequestExamples =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["post /api/public/v1/oauth/token"] =
                """{"grant_type":"authorization_code","code":"rbc_example","redirect_uri":"http://127.0.0.1:53121/callback","client_id":"reelbolt-cli","code_verifier":"example-code-verifier"}""",
            ["post /api/public/v1/oauth/device/code"] =
                """{"client_id":"reelbolt-cli","scope":"projects.read files.read"}""",
            ["post /api/public/v1/oauth/revoke"] =
                """{"token":"rbr_example","client_id":"reelbolt-cli"}""",
            ["post /api/public/v1/oauth/authorize/consent"] =
                """{"__RequestVerificationToken":"example-token","request_id":"3f2b8c1e-9a4d-4c55-8d1e-2b7a6c0d9e11","decision":"approve"}""",
            ["post /api/public/v1/oauth/device"] =
                """{"__RequestVerificationToken":"example-token","user_code":"ABCD-EFGH","decision":"approve"}""",
        };

    private const string OAuthRefusal =
        "A named OAuth refusal (invalid_request, invalid_grant, invalid_scope, authorization_pending, slow_down, access_denied, expired_token, unsupported_grant_type, unauthorized_client).";

    public void Apply(OpenApiDocument swaggerDoc, DocumentFilterContext context)
    {
        if (swaggerDoc.Info?.Title != "ReelBolt Public API" || swaggerDoc.Paths is null) return;

        foreach ((string path, IOpenApiPathItem item) in swaggerDoc.Paths)
        {
            if (!PublicApiOpenApi.IsOAuthPath(path) || item.Operations is null) continue;
            foreach ((HttpMethod method, OpenApiOperation operation) in item.Operations)
            {
                string key = method.Method.ToLowerInvariant() + " " + path.ToLowerInvariant();
                operation.Responses = new OpenApiResponses();
                DescribeRequest(operation, key);
                DescribeResponses(operation, key, context);
            }
        }
    }

    private static void DescribeRequest(OpenApiOperation operation, string key)
    {
        if (operation.RequestBody?.Content is not { } content) return;
        foreach (string contentType in content.Keys.ToList())
        {
            OpenApiMediaType media = content[contentType];
            content.Remove(contentType);
            media.Example = RequestExamples.TryGetValue(key, out string? example)
                ? System.Text.Json.Nodes.JsonNode.Parse(example)
                : null;
            content[FormContentType] = media;
        }
    }

    private static void DescribeResponses(OpenApiOperation operation, string key, DocumentFilterContext context)
    {
        OpenApiResponses responses = operation.Responses!;
        switch (key)
        {
            case "post /api/public/v1/oauth/token":
                responses["200"] = Json("The issued token set.", context, typeof(ReelBolt.Inference.Api.Controllers.PublicApi.OAuth.PublicOAuthTokenBody), TokenExample);
                responses["400"] = Refusal(OAuthRefusal, context,
                    """{"error":"invalid_grant","error_description":"The grant is invalid, expired or already used."}""");
                responses["401"] = Refusal("invalid_client: the client is not registered.", context,
                    """{"error":"invalid_client","error_description":"The client is not allowed to use this endpoint."}""");
                responses["429"] = RateLimited(context);
                break;
            case "post /api/public/v1/oauth/device/code":
                responses["200"] = Json("The device and user codes to show the user.", context, typeof(ReelBolt.Inference.Api.Controllers.PublicApi.OAuth.PublicOAuthDeviceCodeBody), DeviceExample);
                responses["400"] = Refusal(OAuthRefusal, context,
                    """{"error":"invalid_scope","error_description":"The requested scope is not known."}""");
                responses["401"] = Refusal("invalid_client: the client is not registered.", context,
                    """{"error":"invalid_client","error_description":"The client is not allowed to use this endpoint."}""");
                responses["429"] = RateLimited(context);
                break;
            case "post /api/public/v1/oauth/revoke":
                responses["200"] = new OpenApiResponse { Description = "The token's family is revoked, or the token was unknown; the answer is always 200 with an empty body." };
                break;
            case "get /api/public/v1/oauth/authorize":
                responses["200"] = Html("The consent page the signed-in user approves or denies the grant on.");
                responses["302"] = Redirect("To the dashboard sign-in when there is no session, or to the loopback redirect URI with error and state when the request is refused after the redirect URI was validated.");
                responses["400"] = Html("An error page: the request cannot be redirected (unauthorized_client, invalid_request for an untrusted redirect URI).");
                responses["403"] = Html("dashboard_session_required: only a signed-in dashboard session can approve a grant; an API key, an OAuth token, a scoped token or a service account is refused.");
                break;
            case "post /api/public/v1/oauth/authorize/consent":
                responses["302"] = Redirect("To the loopback redirect URI with the single-use code (approved) or error=access_denied (denied), and state; or to the dashboard sign-in when there is no session.");
                responses["400"] = Html("An error page: the authorization request is no longer valid.");
                responses["403"] = Html("dashboard_session_required (not a dashboard session) or csrf_validation_failed (missing or wrong anti-forgery token, or a cross-origin POST).");
                break;
            case "get /api/public/v1/oauth/device":
                responses["200"] = Html("The page the signed-in user enters or confirms the device code on.");
                responses["302"] = Redirect("To the dashboard sign-in when there is no session.");
                responses["403"] = Html("dashboard_session_required: only a signed-in dashboard session can approve a device.");
                break;
            case "post /api/public/v1/oauth/device":
                responses["200"] = Html("The page that tells the user the device was approved or denied, or that the code is not valid.");
                responses["302"] = Redirect("To the dashboard sign-in when there is no session.");
                responses["403"] = Html("dashboard_session_required (not a dashboard session) or csrf_validation_failed (missing or wrong anti-forgery token, or a cross-origin POST).");
                responses["429"] = Html("too_many_requests: too many approval attempts from this address or for this code. Carries no JSON body.");
                break;
            default:
                responses["200"] = Html("An HTML page.");
                break;
        }
    }

    private static OpenApiResponse Json(string description, DocumentFilterContext context, Type body, string example) => new()
    {
        Description = description,
        Content = new Dictionary<string, OpenApiMediaType>
        {
            ["application/json"] = new OpenApiMediaType
            {
                Schema = context.SchemaGenerator.GenerateSchema(body, context.SchemaRepository),
                Example = System.Text.Json.Nodes.JsonNode.Parse(example)
            }
        }
    };

    private static OpenApiResponse Refusal(string description, DocumentFilterContext context, string example) =>
        Json(description, context, typeof(ReelBolt.Inference.Api.Controllers.PublicApi.OAuth.PublicOAuthErrorBody), example);

    private static OpenApiResponse RateLimited(DocumentFilterContext context) => new()
    {
        Description = "too_many_requests: carries Retry-After.",
        Headers = new Dictionary<string, IOpenApiHeader>
        {
            ["Retry-After"] = new OpenApiHeader { Description = "Seconds to wait.", Schema = new OpenApiSchema { Type = JsonSchemaType.Integer } }
        },
        Content = Json("", context, typeof(ReelBolt.Inference.Api.Controllers.PublicApi.OAuth.PublicOAuthErrorBody),
            """{"error":"too_many_requests","error_description":"Too many attempts. Try again later."}""").Content
    };

    private static OpenApiResponse Redirect(string description) => new()
    {
        Description = description,
        Headers = new Dictionary<string, IOpenApiHeader>
        {
            ["Location"] = new OpenApiHeader { Description = "Where the browser goes next.", Schema = new OpenApiSchema { Type = JsonSchemaType.String } }
        }
    };

    private static OpenApiResponse Html(string description) => new()
    {
        Description = description,
        Content = new Dictionary<string, OpenApiMediaType>
        {
            ["text/html"] = new OpenApiMediaType
            {
                Schema = new OpenApiSchema { Type = JsonSchemaType.String },
                Example = System.Text.Json.Nodes.JsonValue.Create("<!doctype html><html>...</html>")
            }
        }
    };
}
