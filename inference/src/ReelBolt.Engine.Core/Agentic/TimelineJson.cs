using System.Text.Json;

namespace ReelBolt.Engine.Agentic;

/// <summary>Case-insensitive reads of the loosely typed arguments a tool call arrives with.</summary>
public static class TimelineJson
{
    public static JsonElement? Property(JsonElement obj, string name) =>
        obj.EnumerateObject().Where(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
            .Select(p => (JsonElement?)p.Value).FirstOrDefault();

    public static bool TryNumber(JsonElement obj, string name, out double value)
    {
        value = 0;
        return Property(obj, name) is { ValueKind: JsonValueKind.Number } number && number.TryGetDouble(out value);
    }
}
