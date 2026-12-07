namespace ReelBolt.Inference.Api.Services.PublicApi;

/// <summary>
/// A worked example for one public operation: the JSON of its success response and, when it takes a body, of its
/// request. <see cref="PublicApiOperationFilter"/> writes them into the generated document, so every route a client
/// can call carries a copy-paste example that is checked by the same spec test as the rest of the document.
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public sealed class PublicApiExampleAttribute(int status, string response) : Attribute
{
    public int Status { get; } = status;

    public string Response { get; } = response;

    public string? Request { get; init; }
}
