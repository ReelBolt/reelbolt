using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Interchange.Otio;

/// <summary>
/// Keeps the hand-written expected OTIO files honest against the contract corpus: every valid corpus
/// document has an indexed expected file (or an explicit size-bound exclusion), and each file is a
/// well-formed Timeline.1 in the canonical text form of the mapping spec. The mapper that compares
/// against these files comes later.
/// </summary>
public class GoldenOtioIndexTests
{
    private const string CorpusRelative = "web/lib/editing/__fixtures__/contract";

    [Fact]
    public void Every_valid_corpus_document_has_a_golden_entry()
    {
        string corpus = Up(CorpusRelative);
        JsonArray index = Index();
        foreach (string file in Directory.GetFiles(corpus, "*.json"))
        {
            JsonObject fixture = JsonNode.Parse(File.ReadAllText(file))!.AsObject();
            if (!fixture["expected"]!["valid"]!.GetValue<bool>()) continue;
            bool covered = index.Select(e => e!.AsObject()).Any(e =>
            {
                string source = Path.Combine(corpus, e["sourceFixture"]!.GetValue<string>());
                JsonNode other = JsonNode.Parse(File.ReadAllText(source))!["document"]!;
                return JsonNode.DeepEquals(other, fixture["document"]);
            });
            covered.Should().BeTrue($"{Path.GetFileName(file)} has no expected OTIO file in the index");
        }
    }

    [Fact]
    public void Indexed_files_exist_and_are_canonical_timelines()
    {
        string dir = Path.Combine(Up("inference/tests/ReelBolt.WorkflowEngine.Tests/Interchange/Otio"), "expected");
        JsonArray index = Index();
        index.Select(e => e!["document"]!.GetValue<string>()).Should().BeInAscendingOrder(StringComparer.Ordinal);
        foreach (JsonObject entry in index.Select(e => e!.AsObject()))
        {
            string? file = entry["file"]?.GetValue<string>();
            if (file is null)
            {
                entry["notes"]!.GetValue<string>().Should().NotBeNullOrWhiteSpace();
                continue;
            }

            string text = File.ReadAllText(Path.Combine(dir, file));
            text.Should().EndWith("\n").And.NotContain("\r");
            JsonNode.Parse(text)!["OTIO_SCHEMA"]!.GetValue<string>().Should().Be("Timeline.1");
        }

        Directory.GetFiles(dir, "*.otio").Select(Path.GetFileName)
            .Should().BeEquivalentTo(index.Select(e => e!["file"]?.GetValue<string>()).Where(f => f is not null));
    }

    private static JsonArray Index() =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(Up("inference/tests/ReelBolt.WorkflowEngine.Tests/Interchange/Otio"), "expected", "index.json")))!.AsArray();

    private static string Up(string relative)
    {
        for (DirectoryInfo? dir = new(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            string candidate = Path.Combine(dir.FullName, relative);
            if (Directory.Exists(candidate)) return candidate;
        }

        throw new DirectoryNotFoundException(relative);
    }
}
