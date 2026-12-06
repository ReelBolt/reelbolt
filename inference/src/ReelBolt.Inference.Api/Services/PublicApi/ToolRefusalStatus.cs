namespace ReelBolt.Inference.Api.Services.PublicApi;

/// <summary>
/// Carries the HTTP status of a shared tool's refusal to the public route that ran it without putting a field in the
/// tool's answer, so what an assistant or MCP caller reads stays as it was. A public route opens a scope with
/// <see cref="Begin"/>; a tool that knows the status of its refusal calls <see cref="Report"/>.
/// </summary>
public sealed class ToolRefusalStatus
{
    private static readonly AsyncLocal<ToolRefusalStatus?> Current = new();

    /// <summary>The status the last refusal reported, or null.</summary>
    public int? Status { get; private set; }

    public static ToolRefusalStatus Begin()
    {
        ToolRefusalStatus scope = new();
        Current.Value = scope;
        return scope;
    }

    public static void Report(int? status)
    {
        if (status is not null && Current.Value is { } scope)
            scope.Status = status;
    }
}
