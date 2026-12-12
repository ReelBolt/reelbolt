using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using ReelBolt.Inference.Api.Services.Analysis;
using Xunit;

namespace ReelBolt.Engine.Local.Tests;

public sealed class ConformanceTests : IDisposable
{
    private const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Static;
    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web);
    private static readonly MethodInfo HostedParse = typeof(MediaAnalysisReader).GetMethod("Parse", Private)!;
    private static readonly MethodInfo HostedDegradedNote = typeof(MediaAnalysisReader).GetMethod("DegradedNote", Private)!;
    private static readonly MethodInfo HostedEmptyNote = typeof(MediaAnalysisReader).GetMethod("EmptyNote", Private)!;
    private static readonly string HostedOversizedNote =
        (string)typeof(MediaAnalysisReader).GetField("OversizedItemNote", Private)!.GetRawConstantValue()!;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "reelbolt-conf-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
    }

    private sealed record Case(string Name, string Wire, string Json, double? From = null, double? To = null, string? Cursor = null, int? Limit = null);

    [Fact]
    public void Local_answers_are_identical_to_the_hosted_reader_for_every_stored_shape()
    {
        // Given the same stored JSON under the hosted reader's own parse and bounds and under the local reader
        var store = new LocalStore(_root);
        var project = store.UpsertProject("p", Path.Combine(_root, "p"));
        var reader = new AnalysisReader(store, _ => "1");
        var index = 0;

        foreach (var c in Cases())
        {
            var sha = "sha" + index++;
            var file = new FileRecord(Guid.NewGuid(), project.Id, $"f{index}.mp4", 1, 1, sha, FileKinds.Video, "{}", FileStates.Indexed, DateTimeOffset.UtcNow);
            store.InsertFile(file);
            var stored = AnalysisKinds.StoredKind(c.Wire)!;
            store.SaveAnalysis(new AnalysisRecord(sha, stored, "1", c.Json, null, DateTimeOffset.UtcNow));
            var mediaRef = $"file:{file.Id:D}";

            // When both answer the same request
            var local = reader.Read(project.Id, new AnalysisRequest(mediaRef, c.Wire, c.From, c.To, c.Cursor, c.Limit));
            var hosted = HostedAnswer(c, mediaRef);

            // Then the whole answer tree is the same
            var localTree = JsonSerializer.SerializeToNode(local, Wire);
            var hostedTree = JsonSerializer.SerializeToNode(hosted, Wire);
            JsonNode.DeepEquals(localTree, hostedTree).Should().BeTrue($"{c.Name}\nlocal : {localTree}\nhosted: {hostedTree}");
        }
    }

    private static MediaAnalysisAnswer HostedAnswer(Case c, string mediaRef)
    {
        MediaAnalysisKindNames.TryParse(c.Wire, out var kind).Should().BeTrue();
        AnalysisReaderBounds.TryWindow(c.From, c.To, out var from, out var to, out _).Should().BeTrue();
        AnalysisReaderBounds.TryLimit(c.Limit, out var limit, out _).Should().BeTrue();
        AnalysisReaderBounds.TryCursor(c.Cursor, out var offset, out _).Should().BeTrue();

        var parsed = HostedParse.Invoke(null, [c.Json, kind, from, to])!;
        var type = parsed.GetType();
        var status = (string)type.GetProperty("Status")!.GetValue(parsed)!;
        var parsedItems = (IReadOnlyList<JsonElement>)type.GetProperty("Items")!.GetValue(parsed)!;
        var storedCount = (int)type.GetProperty("StoredCount")!.GetValue(parsed)!;
        var truncated = (bool)type.GetProperty("Truncated")!.GetValue(parsed)!;
        var degraded = (bool)type.GetProperty("Degraded")!.GetValue(parsed)!;
        var grid = (MediaAnalysisBeatGrid?)type.GetProperty("Grid")!.GetValue(parsed);

        var note = status == AnalysisAnswerStatus.Degraded ? (string)HostedDegradedNote.Invoke(null, [kind, false, degraded, truncated])! : null;
        var (items, hasMore, nextCursor, over) = AnalysisReaderBounds.Take(parsedItems, offset, limit, AnalysisReaderBounds.CharactersOf);
        note ??= over ? HostedOversizedNote : items.Count == 0 ? (string)HostedEmptyNote.Invoke(null, [kind, storedCount, from, to])! : null;
        return new MediaAnalysisAnswer(mediaRef, c.Wire, status, note, null, items, grid, null, hasMore || over, nextCursor);
    }

    private static IEnumerable<Case> Cases()
    {
        var many = Shots(250);
        var shots = Shots(5);
        yield return new("shots normal", "shots", shots);
        yield return new("shots windowed", "shots", shots, From: 1.5, To: 3.2);
        yield return new("shots window past the end", "shots", shots, From: 100, To: 200);
        yield return new("shots stored truncated", "shots", shots.Replace("\"truncated\":false", "\"truncated\":true"));
        yield return new("shots empty", "shots", "{\"shots\":[],\"truncated\":false}");
        yield return new("shots default page", "shots", many);
        yield return new("shots second page", "shots", many, Cursor: "50");
        yield return new("shots limit over the cap", "shots", many, Limit: 500);
        yield return new("shots limit one", "shots", many, Limit: 1);
        yield return new("shots cursor past the end", "shots", shots, Cursor: "99");
        yield return new("silences normal", "silences", "{\"durationSec\":9,\"ranges\":[{\"startSec\":1,\"endSec\":1.5},{\"startSec\":4,\"endSec\":5}],\"truncated\":false}");
        yield return new("silences truncated", "silences", "{\"durationSec\":9,\"ranges\":[{\"startSec\":1,\"endSec\":1.5}],\"truncated\":true}");
        yield return new("silences windowed", "silences", "{\"durationSec\":9,\"ranges\":[{\"startSec\":1,\"endSec\":1.5},{\"startSec\":4,\"endSec\":5}],\"truncated\":false}", From: 3, To: 4.5);
        yield return new("silences empty", "silences", "{\"durationSec\":null,\"ranges\":[],\"truncated\":false}");
        yield return new("motion normal", "motion", Motion(false));
        yield return new("motion windowed", "motion", Motion(false), From: 2, To: 3);
        yield return new("motion truncated", "motion", Motion(true));
        yield return new("motion empty", "motion", "{\"windows\":[],\"truncated\":false}");
        yield return new("events normal", "events", Events(false, false));
        yield return new("events windowed", "events", Events(false, false), From: 2.5, To: 6);
        yield return new("events degraded", "events", Events(true, false));
        yield return new("events truncated", "events", Events(false, true));
        yield return new("events degraded and empty window", "events", Events(true, false), From: 500, To: 600);
        yield return new("events empty", "events", "{\"fps\":25,\"frameCount\":0,\"events\":[],\"suppressed\":0,\"truncated\":false,\"version\":\"edit-moments-1\"}");
        yield return new("events paged", "events", Events(false, false), Limit: 1);
        yield return new("beats normal", "beats", Beats(false, true));
        yield return new("beats without drop and outro", "beats", Beats(false, false));
        yield return new("beats windowed", "beats", Beats(false, true), From: 1, To: 2.2);
        yield return new("beats truncated", "beats", Beats(true, true));
        yield return new("beats empty", "beats", Beats(false, true).Replace("[0,0.5,1,1.5,2,2.5]", "[]"));
        yield return new("beats paged", "beats", Beats(false, true), Limit: 2);
    }

    private static string Shots(int count)
    {
        var builder = new StringBuilder("{\"shots\":[");
        for (var i = 0; i < count; i++)
        {
            builder.Append(i == 0 ? "" : ",").Append($"{{\"startSec\":{i},\"endSec\":{i + 1}}}");
        }

        return builder.Append("],\"truncated\":false}").ToString();
    }

    private static string Motion(bool truncated) =>
        "{\"windows\":[{\"startSec\":0,\"endSec\":2,\"mean\":0.4,\"motionClass\":\"calm\"},{\"startSec\":2,\"endSec\":4,\"mean\":0.9,\"motionClass\":\"busy\"}],\"truncated\":" + (truncated ? "true" : "false") + "}";

    private static string Events(bool degraded, bool truncated) =>
        "{\"fps\":25,\"frameCount\":250,\"events\":["
        + "{\"id\":\"e0\",\"type\":\"transition\",\"frame\":50,\"timeSec\":2,\"strength\":0.9,\"region\":null,\"confidence\":0.9},"
        + "{\"id\":\"e1\",\"type\":\"appear\",\"frame\":75,\"timeSec\":3,\"strength\":0.5,\"region\":{\"x\":0.1,\"y\":0.2,\"w\":0.3,\"h\":0.4},\"confidence\":0.8,\"endFrame\":80,\"direction\":\"left\",\"speed\":\"fast\",\"kind\":\"footage\"},"
        + "{\"id\":\"e2\",\"type\":\"disappear\",\"frame\":125,\"timeSec\":5,\"strength\":0.6,\"region\":{\"x\":0.5,\"y\":0.5,\"w\":0.25,\"h\":0.25},\"confidence\":0.7}],"
        + "\"suppressed\":2,\"truncated\":" + (truncated ? "true" : "false") + ",\"version\":\"edit-moments-1\"" + (degraded ? ",\"degraded\":true" : string.Empty) + "}";

    private static string Beats(bool truncated, bool withDropAndOutro) =>
        "{\"bpm\":123.4,\"beatSec\":0.486,\"beatPhaseSec\":0.1,\"barPhaseSec\":0.2,\"beatsPerBar\":4,\"beatTimesSec\":[0,0.5,1,1.5,2,2.5],\"firstDownbeatIndex\":1,"
        + "\"durationSec\":3.5,\"analysedSec\":3.4,\"dropSec\":" + (withDropAndOutro ? "1.5" : "null") + ",\"outroSec\":" + (withDropAndOutro ? "2.5" : "null")
        + ",\"confidence\":0.91,\"steady\":true,\"tempoWord\":\"moderate\",\"halfTempoScore\":0.1,\"doubleTempoScore\":0.2,\"truncated\":" + (truncated ? "true" : "false") + "}";
}
