using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using ReelBolt.Engine.Host.Local;
using ReelBolt.Engine.Local;
using ReelBolt.Inference.Api.Controllers;
using ReelBolt.Inference.Api.Controllers.PublicApi.Dto;
using ReelBolt.Inference.Api.Services.Assistant;
using ReelBolt.Inference.Api.Services.PublicApi;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows.RunTimeline;
using Xunit;

namespace ReelBolt.Engine.Local.Tests;

public sealed class TimelineConformanceTests : IAsyncLifetime
{
    private const BindingFlags Internal = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "reelbolt-tlc-" + Guid.NewGuid().ToString("N"));
    private LocalEngineServer _server = null!;
    private HttpClient _client = null!;
    private string _projectId = null!;

    private string Timelines => $"/api/public/v1/projects/{_projectId}/timelines";

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(Path.Combine(_root, "trip"));
        await File.WriteAllTextAsync(Path.Combine(_root, "trip", "clip.mp4"), "0123456789");
        _server = await LocalEngineServer.StartAsync(_root, 0, new StubProbe(), CancellationToken.None);
        _client = new HttpClient { BaseAddress = new Uri(_server.Handshake.Url) };
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _server.Handshake.Token);
        var projects = JsonDocument.Parse(await _client.GetStringAsync("/api/public/v1/projects")).RootElement;
        _projectId = projects.GetProperty("data")[0].GetProperty("id").GetString()!;
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _server.DisposeAsync();
        SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void Limits_and_the_closed_op_catalogue_equal_the_hosted_ones()
    {
        // Given the hosted constants
        var hostedOps = (IReadOnlySet<string>)typeof(McpTimelineToolFactory).GetField("OpTypes", Internal)!.GetValue(null)!;
        var hostedCap = (int)typeof(McpTimelineToolFactory).GetField("MaxOpsPerCall", Internal)!.GetRawConstantValue()!;

        // Then the local ones are identical
        TimelineLimits.MaxDocumentBytes.Should().Be(EditTimelinesController.MaxDocumentBytes);
        TimelineLimits.MaxOpsBytes.Should().Be(EditTimelinesController.MaxOpsBytes);
        TimelineLimits.MaxRequestBodyBytes.Should().Be(EditTimelinesController.MaxRequestBodyBytes);
        TimelineLimits.MaxNameLength.Should().Be(EditTimelinesController.MaxNameLength);
        TimelineLimits.NameTooLongMessage.Should().Be(EditTimelinesController.NameTooLongMessage);
        TimelineLimits.NameHasControlCharacterMessage.Should().Be(EditTimelinesController.NameHasControlCharacterMessage);
        TimelineLimits.MaxOpsPerCall.Should().Be(hostedCap);
        TimelineLimits.OpTypes.Should().BeEquivalentTo(hostedOps);
        TimelineLimits.Lanes.Should().Equal(Enum.GetNames<TimelineLane>().Select(n => n.ToLowerInvariant()));
    }

    [Fact]
    public void Blank_documents_and_settings_checks_equal_the_hosted_ones()
    {
        // Given the hosted builders
        var blank = typeof(EditTimelinesController).GetMethod("CreateBlankDocument", Internal)!;
        var problem = typeof(EditTimelinesController).GetMethod("ChosenSettingsProblem", Internal)!;
        var projectId = Guid.NewGuid();
        var timelineId = Guid.NewGuid();
        var vertical = new EditTimelineSettings(1080, 1920, new Rational(24, 1), 48000, new Rational(1, 1), AspectPolicy.Fill, 3);
        var cases = new EditTimelineSettings?[]
        {
            null,
            vertical,
            vertical with { Width = 4 },
            vertical with { Height = 9000 },
            vertical with { Rate = new Rational(0, 1) },
            vertical with { Rate = new Rational(240, 1) },
            vertical with { PixelAspect = new Rational(0, 1) },
            vertical with { StartTimecodeFrames = -1 },
            vertical with { AspectPolicy = (AspectPolicy)99 },
        };

        foreach (var chosen in cases)
        {
            // Then the blank document is the same JSON and the problem text is the same
            if (chosen is null || Enum.IsDefined(chosen.AspectPolicy))
            {
                var hosted = JsonSerializer.Serialize((EditTimeline)blank.Invoke(null, [projectId, timelineId, "Cut", chosen])!, EditTimelineJson.Options);
                JsonSerializer.Serialize(TimelineDocuments.Blank(projectId, timelineId, "Cut", chosen), EditTimelineJson.Options).Should().Be(hosted);
            }

            if (chosen is not null)
            {
                TimelineDocuments.SettingsProblem(chosen).Should().Be((string?)problem.Invoke(null, [chosen]));
            }
        }
    }

    [Theory]
    [InlineData("one")]
    [InlineData("three")]
    [InlineData("removes")]
    public async Task Ops_through_the_route_produce_the_document_the_engine_applier_produces(string scenario)
    {
        // Given a blank timeline and a batch of ops
        var created = await CreateAsync();
        var timelineId = Guid.Parse(created["id"]!.GetValue<string>());
        var before = JsonSerializer.Deserialize<EditTimeline>(created["document"]!.ToJsonString(), EditTimelineJson.Options)!;
        var markers = Enumerable.Range(1, 3).Select(i => Guid.NewGuid().ToString()).ToArray();
        var batch = scenario switch
        {
            "one" => new[] { Add(markers[0], 10) },
            "three" => new[] { Add(markers[0], 10), Add(markers[1], 20), Rename(markers[0], "Renamed") },
            _ => new[] { Add(markers[0], 10), Add(markers[1], 20), Remove(markers[0]) },
        };

        // When the engine applies them directly, and the route stages them and a person accepts the set
        var direct = new EditTimelineOpsApplier().ApplyBatch(before, batch);
        var response = await _client.PostAsync($"{Timelines}/{timelineId}/ops", Json(new JsonObject { ["baseRevision"] = 1, ["ops"] = new JsonArray([.. batch.Select(o => (JsonNode)o.DeepClone())]) }.ToJsonString()));
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var staged = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        var accepted = await _client.PostAsync($"{Timelines}/{timelineId}/changes/apply", Json($"{{\"baseRevision\":1,\"changeSetId\":\"{staged["changeSetId"]!.GetValue<string>()}\"}}"));

        // Then the accept answers 200 and the stored document is the engine's, byte for byte
        accepted.StatusCode.Should().Be(HttpStatusCode.OK);
        var stored = JsonNode.Parse(await _client.GetStringAsync($"{Timelines}/{timelineId}"))!["document"]!;
        JsonNode.DeepEquals(stored, JsonSerializer.SerializeToNode(direct.Document, EditTimelineJson.Options)).Should().BeTrue();
        staged["inverse"]!["ops"]!.GetValue<int>().Should().Be(direct.UndoProgram.Count);
        staged["staged"]!.GetValue<int>().Should().Be(batch.Length);
    }

    [Fact]
    public async Task Change_set_answers_deserialize_into_the_hosted_public_views()
    {
        // Given a staged, listed, accepted and rejected change set
        var created = await CreateAsync();
        var timelineId = created["id"]!.GetValue<string>();
        var stagedAnswer = await PostJsonAsync($"{Timelines}/{timelineId}/ops", $"{{\"baseRevision\":1,\"ops\":[{Add(Guid.NewGuid().ToString(), 5).ToJsonString()}]}}");
        var listed = await _client.GetStringAsync($"{Timelines}/{timelineId}/changes");
        var accepted = await PostJsonAsync($"{Timelines}/{timelineId}/changes/apply", $"{{\"baseRevision\":1,\"changeSetId\":\"{stagedAnswer["changeSetId"]!.GetValue<string>()}\"}}");
        var second = await PostJsonAsync($"{Timelines}/{timelineId}/ops", $"{{\"baseRevision\":2,\"ops\":[{Add(Guid.NewGuid().ToString(), 6).ToJsonString()}]}}");
        var rejected = await PostJsonAsync($"{Timelines}/{timelineId}/changes/reject", $"{{\"changeSetId\":\"{second["changeSetId"]!.GetValue<string>()}\"}}");

        // When reading them as the views the hosted public API documents
        var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var stagedView = JsonSerializer.Deserialize<PublicTimelineEditView>(stagedAnswer.ToJsonString(), web)!;
        var acceptedView = JsonSerializer.Deserialize<PublicTimelineEditView>(accepted.ToJsonString(), web)!;
        var changes = JsonSerializer.Deserialize<PublicTimelineChangesView>(listed, web)!;
        var decision = JsonSerializer.Deserialize<PublicChangeSetDecisionView>(rejected.ToJsonString(), web)!;

        // Then every field the hosted view carries is filled as hosted fills it
        stagedView.Staged.Should().Be(1);
        stagedView.LandsAtRevision.Should().BeNull();
        stagedView.Revision.Should().Be(1);
        stagedView.Applied.Should().BeFalse();
        stagedView.Inverse!.Stored.Should().BeTrue();
        stagedView.Inverse.ChangeSetId.Should().Be(stagedAnswer["changeSetId"]!.GetValue<string>());
        acceptedView.Applied.Should().BeTrue();
        acceptedView.AppliedCount.Should().Be(1);
        acceptedView.Revision.Should().Be(2);
        acceptedView.Dropped.Should().BeEmpty();
        changes.Revision.Should().Be(1);
        changes.Pending.Should().ContainSingle();
        changes.Diff!.ToRevision.Should().Be(1);
        decision.State.Should().Be("rejected");
        decision.Already.Should().BeFalse();
    }

    [Theory]
    [InlineData("conflict", "STALE_BASE", 409)]
    [InlineData("conflict", "CHANGE_SET_STALE", 409)]
    [InlineData("conflict", "CHANGE_SET_BUSY", 409)]
    [InlineData("conflict", "CHANGE_SET_NOT_ACCEPTED", 409)]
    [InlineData("conflict", "CHANGE_SET_ALREADY_UNDONE", 409)]
    [InlineData("change_set_changed", "CHANGE_SET_SEEN_MISMATCH", 409)]
    [InlineData("change_set_not_pending", "CHANGE_SET_NOT_PENDING", 409)]
    [InlineData("not_applicable", "OP_REFUSED", 422)]
    [InlineData("invalid_document", "DOCUMENT_INVALID", 422)]
    [InlineData("invalid", "VALIDATOR_VIOLATION", 422)]
    [InlineData("invalid_argument", "BASE_REVISION_REQUIRED", 400)]
    [InlineData("invalid_argument", "CHANGE_SET_HAS_OPS", 400)]
    [InlineData("invalid_argument", "CHANGE_SET_NOT_APPLIED", 400)]
    [InlineData("invalid_argument", "UNDO_UNAVAILABLE", 400)]
    [InlineData("too_large", "CHANGE_SET_TOO_LARGE", 413)]
    [InlineData("not_found", "NOT_FOUND", 404)]
    public void Change_set_refusal_codes_get_the_status_the_hosted_public_api_gives_them(string error, string code, int status)
    {
        // When the hosted public API maps the tool answer that carries this error word and code
        var refusal = PublicToolAnswer.ToRefusal(new JsonObject { ["ok"] = false, ["error"] = error, ["code"] = code });

        // Then its status is the one the local routes answer
        refusal.Status.Should().Be(status);
        refusal.Code.Should().Be(code);
    }

    [Fact]
    public async Task The_stored_inverse_equals_the_undo_program_the_engine_applier_builds()
    {
        // Given a staged marker pair
        var created = await CreateAsync();
        var timelineId = Guid.Parse(created["id"]!.GetValue<string>());
        var before = JsonSerializer.Deserialize<EditTimeline>(created["document"]!.ToJsonString(), EditTimelineJson.Options)!;
        var batch = new[] { Add(Guid.NewGuid().ToString(), 10), Add(Guid.NewGuid().ToString(), 20) };
        var direct = new EditTimelineOpsApplier().ApplyBatch(before, batch);

        // When staging it
        var staged = await PostJsonAsync($"{Timelines}/{timelineId}/ops", new JsonObject { ["baseRevision"] = 1, ["ops"] = new JsonArray([.. batch.Select(o => (JsonNode)o.DeepClone())]) }.ToJsonString());

        // Then the stored undo is the engine's, and the stored ops are the request's
        var set = new ChangeSetStore(new LocalStore(_root), new TimelineStore(new LocalStore(_root))).Find(timelineId, Guid.Parse(staged["changeSetId"]!.GetValue<string>()))!;
        JsonNode.DeepEquals(JsonNode.Parse(set.UndoJson), new JsonArray([.. direct.UndoProgram.Select(step => (JsonNode)step.DeepClone())])).Should().BeTrue();
        JsonNode.DeepEquals(JsonNode.Parse(set.OpsJson), new JsonArray([.. batch.Select(o => (JsonNode)o.DeepClone())])).Should().BeTrue();
    }

    private async Task<JsonNode> PostJsonAsync(string url, string body)
    {
        var response = await _client.PostAsync(url, Json(body));
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
    }

    [Fact]
    public async Task A_refused_batch_names_the_op_and_reason_the_engine_applier_names()
    {
        // Given a batch whose second op the engine refuses
        var created = await CreateAsync();
        var timelineId = created["id"]!.GetValue<string>();
        var before = JsonSerializer.Deserialize<EditTimeline>(created["document"]!.ToJsonString(), EditTimelineJson.Options)!;
        var id = Guid.NewGuid().ToString();
        var batch = new[] { Add(id, 10), Add(id, 20) };
        var direct = new EditTimelineOpsApplier().ApplyBatch(before, batch);

        // When the route applies the same batch
        var response = await _client.PostAsync($"{Timelines}/{timelineId}/ops", Json(new JsonObject { ["baseRevision"] = 1, ["ops"] = new JsonArray([.. batch.Select(o => (JsonNode)o.DeepClone())]) }.ToJsonString()));

        // Then it is the engine's refusal
        direct.Applied.Should().BeFalse();
        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        var error = JsonNode.Parse(await response.Content.ReadAsStringAsync())!["error"]!;
        error["op"]!.GetValue<string>().Should().Be(direct.Refusal!.Op);
        error["reason"]!.GetValue<string>().Should().Be(direct.Refusal.Reason.ToString().ToLowerInvariant());
        error["message"]!.GetValue<string>().Should().Be("<untrusted>" + OverlayTextSanitizer.Sanitize(direct.Refusal.Message, 300) + "</untrusted>");
    }

    private static readonly Dictionary<string, string> LocalDifferences = new(StringComparer.Ordinal);

    [Fact]
    public async Task The_contract_corpus_gets_the_verdict_each_fixture_states_from_the_local_patch()
    {
        // Given every document of the shared contract corpus
        var files = Directory.GetFiles(ContractDirectory(), "*.json").OrderBy(f => f, StringComparer.Ordinal).ToList();
        files.Count.Should().BeGreaterThan(200);
        LocalDifferences.Should().BeEmpty("no contract fixture may differ locally: every document hosted accepts is accepted here");
        var store = new LocalStore(_root);
        var projectId = Guid.Parse(_projectId);
        var mismatches = new List<string>();
        var matchedAllowlisted = new List<string>();

        foreach (var file in files)
        {
            var name = Path.GetFileNameWithoutExtension(file);
            var fixture = JsonNode.Parse(File.ReadAllText(file))!.AsObject();
            var expectedValid = fixture["expected"]!["valid"]!.GetValue<bool>();
            var expectedPath = fixture["expected"]!["errorPath"]?.GetValue<string>();
            var created = await CreateAsync();
            var timelineId = Guid.Parse(created["id"]!.GetValue<string>());
            var document = fixture["document"]!.DeepClone().AsObject();
            document["id"] = timelineId.ToString();
            document["projectId"] = _projectId;
            SeedFiles(store, projectId, document, fixture);
            SeedSegmentation(store, projectId, fixture, document);

            // When the local PATCH judges it
            var response = await _client.PatchAsync($"{Timelines}/{timelineId}", Json(new JsonObject { ["baseRevision"] = 1, ["document"] = document }.ToJsonString()));
            var (valid, paths, binding) = await VerdictOfAsync(response);

            // Then it states what the fixture states
            var driftsOnServer = DriftsOnServer(fixture);
            var problem = driftsOnServer
                ? (valid == expectedValid ? "agrees although the fixture marks a server drift" : null)
                : valid != expectedValid
                    ? $"valid={valid}, fixture says {expectedValid}; {string.Join("|", paths)}"
                    : !valid && expectedPath is not null && paths.Count > 0 && !binding
                        && !paths.Contains(expectedPath)
                        ? $"violations {string.Join("|", paths)} do not name {expectedPath}"
                        : null;
            if (LocalDifferences.ContainsKey(name))
            {
                if (problem is null)
                {
                    matchedAllowlisted.Add(name);
                }
                else if (valid || !paths.Any(path => path.EndsWith("analysisStepResultId", StringComparison.Ordinal)))
                {
                    mismatches.Add($"{name}: allowlisted but not refused at analysisStepResultId; {string.Join("|", paths)}");
                }

                continue;
            }

            if (problem is not null)
            {
                mismatches.Add($"{name}: {problem}");
            }
        }

        mismatches.Should().BeEmpty();
        matchedAllowlisted.Should().BeEmpty("an allowlisted difference that no longer differs must be removed from the list");
    }

    private void SeedSegmentation(LocalStore store, Guid projectId, JsonObject fixture, JsonObject document)
    {
        var project = store.ListProjects().Single(p => p.Id == projectId);
        var folder = SegmentationRegistry.FolderOf(project.Path);
        Directory.CreateDirectory(folder);
        var entries = new JsonArray();
        foreach (var track in fixture["segmentationTracks"]?.AsArray() ?? [])
        {
            if (track!["projectId"] is { } owner && owner.GetValue<string>() != projectId.ToString())
            {
                continue;
            }

            var stepId = track["stepResultId"]!.GetValue<string>();
            var bytes = Encoding.UTF8.GetBytes("mask " + stepId);
            File.WriteAllBytes(Path.Combine(folder, stepId + ".mkv"), bytes);
            entries.Add(new JsonObject
            {
                ["analysisStepResultId"] = stepId,
                ["trackIds"] = track["trackIds"]!.DeepClone(),
                ["file"] = stepId + ".mkv",
                ["sha256"] = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant(),
                ["artifactFile"] = stepId + ".json",
                ["artifactSha256"] = WriteArtifact(folder, stepId, track["trackIds"]!.AsArray().Select(t => t!.GetValue<string>()).ToList(), document),
            });
        }

        File.WriteAllText(Path.Combine(folder, SegmentationRegistry.ManifestFileName), new JsonObject { ["entries"] = entries }.ToJsonString());
    }

    private static string WriteArtifact(string folder, string stepId, List<string> trackIds, JsonObject document)
    {
        var sourceOf = new Dictionary<string, JsonNode>();
        foreach (var clip in MaskedClips(document, stepId))
        {
            foreach (var id in clip.TrackIds)
            {
                sourceOf.TryAdd(id, clip.Asset);
            }
        }

        var assets = new List<JsonNode>();
        var tracks = new JsonArray();
        foreach (var id in trackIds)
        {
            var asset = sourceOf.TryGetValue(id, out var known) ? known : assets.FirstOrDefault() ?? sourceOf.Values.FirstOrDefault() ?? new JsonObject();
            var index = assets.FindIndex(a => a.ToJsonString() == asset.ToJsonString());
            if (index < 0)
            {
                assets.Add(asset.DeepClone());
                index = assets.Count - 1;
            }

            tracks.Add(new JsonObject { ["id"] = id, ["sourceIndex"] = index, ["endSec"] = 3600, ["frameCount"] = 0, ["fps"] = 0 });
        }

        var sources = new JsonArray();
        for (var index = 0; index < assets.Count; index++)
        {
            var source = new JsonObject { ["sourceIndex"] = index };
            if (assets[index]["projectFileId"] is { } file)
            {
                source["projectFileId"] = file.DeepClone();
            }
            else if (assets[index]["stepResultId"] is { } step)
            {
                source["stepResultId"] = step.DeepClone();
            }

            sources.Add(source);
        }

        var bytes = Encoding.UTF8.GetBytes(new JsonObject { ["segmentationTracks"] = tracks, ["sources"] = sources }.ToJsonString());
        File.WriteAllBytes(Path.Combine(folder, stepId + ".json"), bytes);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant();
    }

    private static IEnumerable<(JsonNode Asset, List<string> TrackIds)> MaskedClips(JsonObject document, string stepId)
    {
        foreach (var track in document["tracks"]?.AsArray() ?? [])
        {
            foreach (var item in track?["items"]?.AsArray() ?? [])
            {
                if (item?["assetRef"] is not { } asset)
                {
                    continue;
                }

                var masks = new List<JsonNode?> { item["mask"] };
                masks.AddRange((item["regionEffects"]?.AsArray() ?? []).Select(e => e?["mask"]));
                foreach (var mask in masks)
                {
                    if (mask?["analysisStepResultId"]?.GetValue<string>() == stepId && mask["trackIds"] is JsonArray ids)
                    {
                        yield return (asset, ids.Select(t => t!.GetValue<string>()).ToList());
                    }
                }
            }
        }
    }

    private void SeedFiles(LocalStore store, Guid projectId, JsonObject document, JsonObject fixture)
    {
        EditTimeline? bound;
        try
        {
            bound = JsonSerializer.Deserialize<EditTimeline>(document.ToJsonString(), EditTimelineJson.BodyOptions);
        }
        catch (JsonException)
        {
            return;
        }

        if (bound is null)
        {
            return;
        }

        var fps = bound.Settings is { Rate: { Den: > 0 } rate } ? (double)rate.Num / rate.Den : 30d;
        var frames = new Dictionary<Guid, long>();
        foreach (var entry in fixture["sourceDurations"]?.AsArray() ?? [])
        {
            if (entry!["projectFileId"] is { } fileNode)
            {
                frames[fileNode.GetValue<Guid>()] = entry["frames"]!.GetValue<long>();
            }
        }

        var ids = TimelineAssetReferences.MediaSources(bound).Concat(TimelineAssetReferences.LutFiles(bound))
            .Select(r => r?.ProjectFileId).OfType<Guid>().Distinct().ToList();
        foreach (var id in ids)
        {
            store.DeleteFile(id);
            var probe = frames.TryGetValue(id, out var count)
                ? new JsonObject { ["durationSec"] = (count - 0.5) / fps }.ToJsonString()
                : null;
            store.InsertFile(new FileRecord(id, projectId, $"seed/{id}.mp4", 1, 0, "00", "video", probe, "indexed", DateTimeOffset.UtcNow));
        }
    }

    private static bool DriftsOnServer(JsonObject fixture)
    {
        IEnumerable<JsonNode?> drifts = fixture["knownDrift"] switch
        {
            JsonArray array => array.ToList(),
            JsonObject single => [single],
            _ => [],
        };
        return drifts.Any(d => d?["side"]?.GetValue<string>() == "cs");
    }

    private static async Task<(bool Valid, IReadOnlyList<string> Paths, bool Binding)> VerdictOfAsync(HttpResponseMessage response)
    {
        if (response.StatusCode == HttpStatusCode.OK)
        {
            return (true, [], false);
        }

        var error = JsonNode.Parse(await response.Content.ReadAsStringAsync())!["error"]!;
        var code = error["code"]!.GetValue<string>();
        if (code == "invalid_document")
        {
            return (false, error["violations"]!.AsArray().Select(v => v!["path"]!.GetValue<string>()).ToList(), false);
        }

        return (false, [error["message"]!.GetValue<string>()], code == "invalid_request");
    }

    private async Task<JsonObject> CreateAsync()
    {
        var response = await _client.PostAsJsonAsync(Timelines, new { name = "Cut" });
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        return JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
    }

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    private static JsonObject Add(string id, int frame) => new()
    {
        ["type"] = "addMarker",
        ["marker"] = new JsonObject { ["id"] = id, ["frame"] = frame, ["name"] = "Mark" },
    };

    private static JsonObject Rename(string id, string name) => new()
    {
        ["type"] = "setMarker",
        ["markerId"] = id,
        ["patch"] = new JsonObject { ["name"] = name },
    };

    private static JsonObject Remove(string id) => new() { ["type"] = "removeMarker", ["markerId"] = id };

    private static string ContractDirectory()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !Directory.Exists(Path.Combine(directory.FullName, "web", "lib", "editing", "__fixtures__", "contract")))
        {
            directory = directory.Parent;
        }

        return Path.Combine(directory?.FullName ?? throw new InvalidOperationException("Repository root not found."), "web", "lib", "editing", "__fixtures__", "contract");
    }

    private sealed class StubProbe : IFootageProbe
    {
        public Task<FootageProbeOutcome> ProbeAsync(string path, CancellationToken cancellationToken) =>
            Task.FromResult(new FootageProbeOutcome(true, null, "{}", true, false));
    }
}
