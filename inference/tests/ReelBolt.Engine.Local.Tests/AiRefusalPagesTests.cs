using System.Reflection;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using ReelBolt.Engine.Local;
using Xunit;

namespace ReelBolt.Engine.Local.Tests;

public sealed partial class AiRefusalPagesTests
{
    private static readonly string[] RunnerSectionTitles = ["This computer", "AI keys", "Voice and video"];

    [GeneratedRegex(@"Settings > (?!(?:This computer|AI keys|Voice and video)(?:[ .,)]|$))", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Page();

    [Fact]
    public void Every_settings_page_a_refusal_names_is_a_runner_section()
    {
        var texts = new List<string>();
        foreach (var type in new[] { typeof(AiAccess), typeof(TranscriptionAccess) })
        {
            texts.AddRange(type.GetFields(BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy)
                .Where(field => field.IsLiteral && field.FieldType == typeof(string))
                .Select(field => (string)field.GetRawConstantValue()!));
        }

        foreach (var json in new[]
        {
            """{}""",
            """{"voice":{"mode":"key"},"video":{"mode":"cloud"}}""",
            """{"voice":{"mode":"key","keyUnavailable":true},"video":{"mode":"key","keyUnavailable":true,"provider":{"kind":"minimax","endpoint":"","model":""}}}""",
            """{"voice":{"mode":"key","keyUnavailable":true,"provider":{"kind":"fish-audio","endpoint":""}},"transcription":{"endpoint":"","keyUnavailable":true}}""",
            """{"voice":{"mode":"off","reason":"ai_settings_invalid"}}""",
            """{"image":{"mode":"key"},"voice":{"mode":"cloud"}}""",
            """{"image":{"mode":"key","keyUnavailable":true,"provider":{"kind":"fal","endpoint":"","model":""}}}""",
            """{"image":{"mode":"off","reason":"ai_settings_invalid"}}""",
        })
        {
            var access = new AiAccess(AiConfig.ParseLenient(json), null!);
            texts.AddRange(AiCapabilityIds.All.Select(access.Unavailable).Where(refusal => refusal is not null).Select(refusal => refusal!.Message));
            texts.Add(AiConfig.ParseLenient(json).DegradedSummary() ?? string.Empty);
        }

        texts.Add(AiAccess.SpendCapExceededMessage(2m, 1m));
        texts.Add(AiAccess.SpendCapUnknownMessage(1m));

        texts.Count(text => text.Contains("Settings > ", StringComparison.Ordinal)).Should().BeGreaterThan(5);
        texts.Where(text => Page().IsMatch(text)).Should().BeEmpty("the runner has only these sections: " + string.Join(", ", RunnerSectionTitles));
    }

    [Fact]
    public void No_engine_source_sentence_names_another_settings_page()
    {
        var root = AppContext.BaseDirectory;
        while (root is not null && !Directory.Exists(Path.Combine(root, "src", "ReelBolt.Engine.Local")))
        {
            root = Path.GetDirectoryName(root);
        }

        root.Should().NotBeNull("the engine sources sit next to the tests");
        var files = new[] { "ReelBolt.Engine.Local", "ReelBolt.Engine.Local.Bridge", "ReelBolt.Engine.Host" }
            .SelectMany(project => Directory.EnumerateFiles(Path.Combine(root!, "src", project), "*.cs", SearchOption.AllDirectories))
            .Where(file => !file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") && !file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .ToList();

        var sources = files.Select(file => Flattened(File.ReadAllText(file))).ToList();

        sources.Sum(text => text.Split("Settings > ", StringSplitOptions.None).Length - 1).Should().BeGreaterThan(8);
        sources.SelectMany(text => Page().Matches(text).Select(match => text.Substring(match.Index, Math.Min(60, text.Length - match.Index)))).Should().BeEmpty();
    }

    [Fact]
    public void A_sentence_split_over_lines_or_joined_with_plus_is_still_checked()
    {
        var split = Flattened("\"Open Settings >\n        Somewhere else.\" + \"x\"");
        var joined = Flattened("\"Open Settings > \"\n    + \"Somewhere else.\"");
        var fine = Flattened("\"Open Settings > \"\n    + \"AI keys.\"");

        Page().IsMatch(split).Should().BeTrue();
        Page().IsMatch(joined).Should().BeTrue();
        Page().IsMatch(fine).Should().BeFalse();
    }

    private static string Flattened(string source) =>
        Whitespace().Replace(Concatenation().Replace(source, string.Empty), " ");

    [GeneratedRegex("\"\\s*\\+\\s*\\$?@?\"", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Concatenation();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Whitespace();
}
