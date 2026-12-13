using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace ReelBolt.WorkflowEngine.Tests;

internal static class CompileReference
{
    private static readonly Lazy<Dictionary<string, JsonElement>> Entries = new(Load);

    internal static JsonElement Of(string key) =>
        Entries.Value.TryGetValue(key, out JsonElement entry)
            ? entry
            : throw new KeyNotFoundException($"No compile reference captured for '{key}'.");

    internal static Video.Parity.ChannelLayoutParityRealFfmpegTests.Delivered Delivered(string key)
    {
        JsonElement entry = Of(key);
        return new Video.Parity.ChannelLayoutParityRealFfmpegTests.Delivered(
            entry.GetProperty("channels").GetInt32(), entry.GetProperty("layout").GetString()!,
            entry.GetProperty("lufs").GetDouble(), entry.GetProperty("truePeak").GetDouble());
    }

    private static Dictionary<string, JsonElement> Load()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "TestData", "CompileReference", "compile-reference.jsonl");
        return File.ReadAllLines(path).Where(l => l.Length > 0)
            .Select(l => JsonDocument.Parse(l).RootElement.Clone())
            .ToDictionary(e => e.GetProperty("key").GetString()!, StringComparer.Ordinal);
    }
}
