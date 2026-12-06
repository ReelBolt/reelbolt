using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace ReelBolt.Inference.Api.Services.Assistant;

/// <summary>The one reading of an <c>ops</c> argument: the typed steps, or the plain refusal.</summary>
public sealed record PictureOpsParse(List<PictureOp>? Ops, string? Error);

/// <summary>
/// Reads a picture batch's <c>ops</c> argument ONE way for the approval card, the tool and the public route: a step with a
/// repeated key, a key that differs only in letter case, or a key the step does not have is refused, so what a card shows is
/// exactly what the tool runs.
/// </summary>
public static class PictureOpsInput
{
    public const string InvalidCode = "INVALID_PICTURE_OPS";

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static readonly IReadOnlyDictionary<Type, HashSet<string>> KnownKeys = new[] { typeof(PictureOp), typeof(PictureOpCrop), typeof(PictureOpShadow) }
        .ToDictionary(t => t, t => t.GetConstructors().Single().GetParameters().Select(p => JsonNamingPolicy.CamelCase.ConvertName(p.Name!)).ToHashSet(StringComparer.Ordinal));

    private static readonly IReadOnlyDictionary<string, Type> Nested = new Dictionary<string, Type>(StringComparer.Ordinal)
    {
        ["crop"] = typeof(PictureOpCrop),
        ["shadow"] = typeof(PictureOpShadow)
    };

    public static PictureOpsParse Parse(object? raw)
    {
        switch (raw)
        {
            case null:
                return new PictureOpsParse(null, "ops is required.");
            case IReadOnlyList<PictureOp> typed:
                return typed.Any(o => o is null) ? new PictureOpsParse(null, "a step is empty.") : new PictureOpsParse([.. typed], null);
        }

        JsonElement element = raw is JsonElement e ? e : JsonSerializer.SerializeToElement(raw, Web);
        if (element.ValueKind != JsonValueKind.Array)
            return new PictureOpsParse(null, "ops must be a list of steps.");

        int index = 0;
        foreach (JsonElement step in element.EnumerateArray())
        {
            index++;
            if (step.ValueKind != JsonValueKind.Object)
                return new PictureOpsParse(null, $"Step {index} must be an object.");
            if (Problem(step, typeof(PictureOp)) is { } problem)
                return new PictureOpsParse(null, $"Step {index}: {problem}");
        }

        try
        {
            return new PictureOpsParse(element.Deserialize<List<PictureOp>>(Web) ?? [], null);
        }
        catch (JsonException ex)
        {
            return new PictureOpsParse(null, $"ops could not be read: {ex.Message}");
        }
    }

    private static string? Problem(JsonElement obj, Type type)
    {
        HashSet<string> known = KnownKeys[type];
        HashSet<string> exact = new(StringComparer.Ordinal);
        HashSet<string> folded = new(StringComparer.OrdinalIgnoreCase);
        foreach (JsonProperty property in obj.EnumerateObject())
        {
            if (!exact.Add(property.Name) || !folded.Add(property.Name))
                return $"the key \"{property.Name}\" appears more than once (keys are case-sensitive and may not repeat).";
            if (!known.Contains(property.Name))
                return $"\"{property.Name}\" is not a field of a step (fields are written exactly as listed, in camelCase).";
            if (Nested.TryGetValue(property.Name, out Type? nestedType) && type == typeof(PictureOp) && property.Value.ValueKind == JsonValueKind.Object
                && Problem(property.Value, nestedType) is { } inner)
                return inner;
        }

        return null;
    }
}

/// <summary>Refuses a batch whose <c>ops</c> argument is ambiguous before the tool binds it, so the card and the tool never read it differently.</summary>
internal sealed class PictureOpsInputGuard(AIFunction inner) : DelegatingAIFunction(inner)
{
    protected override ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
    {
        if (arguments.TryGetValue("ops", out object? raw) && PictureOpsInput.Parse(raw).Error is { } error)
            return ValueTask.FromResult<object?>(JsonSerializer.Serialize(new { error, code = PictureOpsInput.InvalidCode }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));

        return base.InvokeCoreAsync(arguments, cancellationToken);
    }
}
