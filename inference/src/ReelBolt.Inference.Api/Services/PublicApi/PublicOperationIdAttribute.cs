namespace ReelBolt.Inference.Api.Services.PublicApi;

/// <summary>
/// Names a public operation in the OpenAPI document: the <c>operationId</c> is the <c>entity.operation</c>
/// name the <see cref="PublicApiToolMap"/> row carries, so a client generator and the parity map agree.
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public sealed class PublicOperationIdAttribute(string operationId) : Attribute
{
    public string OperationId { get; } = operationId;
}
