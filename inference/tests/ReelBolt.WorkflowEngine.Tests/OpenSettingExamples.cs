#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>
/// Compile settings to use as examples in tests of the new-engine setting check, read from <see cref="VideoCompileParityInventory"/> at run
/// time: the first member still Open (refused) and the first at Parity (not refused), each with a scalar value that differs from the default.
/// A test that names no member keeps passing as members move from Open to Parity.
/// </summary>
public static class OpenSettingExamples
{
    public sealed record Example(string Member, string CamelName, string RawValue, string Label)
    {
        /// <summary>A compile config holding just this member.</summary>
        public string ConfigJson => $"{{\"{CamelName}\":{RawValue}}}";
    }

    private static readonly VideoCompileStepConfig Defaults = JsonSerializer.Deserialize<VideoCompileStepConfig>("{}", VideoCompileParityInventory.ConfigJson)!;

    /// <summary>The first <paramref name="count"/> Open members that can be set to a scalar value away from the default; empty when every member is decided.</summary>
    public static IReadOnlyList<Example> Open(int count = 1) => Pick(ParityStatus.Open, count, required: false);

    /// <summary>The first Parity member that can be set to a scalar value away from the default.</summary>
    public static Example AtParity() => Pick(ParityStatus.Parity, 1, required: true).First();

    /// <summary>A value the start check still refuses: an audio codec outside the compile's closed set.</summary>
    public static Example Refused() =>
        new("AudioCodec", "audioCodec", "\"opus\"", VideoCompileParityInventory.LabelOf("AudioCodec"));

    private static List<Example> Pick(ParityStatus status, int count, bool required)
    {
        List<Example> found = [];
        foreach (PropertyInfo prop in typeof(VideoCompileStepConfig).GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (found.Count >= count) break;
            if (!prop.CanWrite || !VideoCompileParityInventory.Entries.TryGetValue(prop.Name, out ParityInventoryEntry? entry) || entry.Status != status) continue;
            if (Sample(prop) is not { } raw) continue;
            Example example = new(prop.Name, JsonNamingPolicy.CamelCase.ConvertName(prop.Name), raw, VideoCompileParityInventory.LabelOf(prop.Name));
            if (VideoCompileParityInventory.TryMembersSet(example.ConfigJson, out IReadOnlyList<string> set) && set.Contains(prop.Name)) found.Add(example);
        }

        if (found.Count == 0 && required) throw new InvalidOperationException($"the inventory has no {status} member that can be sampled");
        return found;
    }

    private static string? Sample(PropertyInfo prop)
    {
        if (prop.Name == nameof(VideoCompileStepConfig.AudioCodec)) return "\"libmp3lame\"";
        Type type = Nullable.GetUnderlyingType(prop.PropertyType) ?? prop.PropertyType;
        if (type == typeof(bool)) return JsonSerializer.Serialize(!(prop.GetValue(Defaults) as bool? ?? false));
        if (type == typeof(string)) return "\"zz-sample\"";
        if (type == typeof(int) || type == typeof(long)) return "7";
        if (type == typeof(double)) return "0.37";
        if (type.IsEnum)
        {
            object current = prop.GetValue(Defaults) ?? Enum.GetValues(type).GetValue(0)!;
            return JsonSerializer.Serialize(Enum.GetValues(type).Cast<object>().First(v => !v.Equals(current)).ToString());
        }

        return null;
    }
}
