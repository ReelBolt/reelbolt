using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Engine.Host.Rpc;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using Microsoft.Extensions.Logging.Abstractions;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;
using Xunit;

namespace ReelBolt.Engine.Host.Tests.Rpc;

public sealed class RenderMethodTests
{
    private static readonly Guid ProjectId = Guid.Parse("11111111-1111-4111-8111-111111111111");
    private static readonly Guid FileId = Guid.Parse("22222222-2222-4222-8222-222222222222");

    private sealed class Scenario : IAsyncDisposable
    {
        public RpcHarness Harness { get; }

        public Scenario(int budgetSeconds = 30, byte[]? grantKey = null) => Harness = new RpcHarness(
            budgetSeconds: budgetSeconds,
            configure: grantKey is null ? null : (_, methods) => methods.GrantPublicKey = grantKey);

        public string OutputRoot { get; } = RpcFixtures.NewScratchRoot();

        public string Clip { get; private set; } = string.Empty;

        public JsonObject Probe { get; private set; } = new();

        public async Task StartAsync(double seconds = 2, string size = "320x180", string clipName = "clip.mp4")
        {
            var parameters = RpcHarness.InitializeParams();
            parameters["outputRoot"] = OutputRoot;
            (await Harness.CallAsync(0, "initialize", parameters))["result"].Should().NotBeNull();
            Clip = RpcFixtures.MakeClip(clipName, size, seconds, withAudio: true);
            Probe = (await Harness.CallAsync(1, "media.probe", new JsonObject { ["path"] = Clip }))["result"]!.AsObject();
        }

        public JsonObject Request(string outputName, Func<long, EditTimeline>? build = null, long frames = 45, JsonObject? clearance = null, bool textScreened = false)
        {
            var reference = new AssetRef(AssetRefKind.ProjectFile, FileId, null);
            var document = (build ?? DefaultDocument)(frames);
            if (textScreened)
            {
                clearance = new JsonObject { ["kind"] = "stored", ["documentId"] = document.Id.ToString("D"), ["textScreened"] = true };
            }

            return new JsonObject
            {
                ["document"] = JsonSerializer.SerializeToNode(document, EditTimelineJson.Options),
                ["config"] = JsonSerializer.SerializeToNode(
                    new TimelineRenderStepConfig(document.Id, Preset: TimelineRenderPreset.Master, OutputFileName: "out.mp4", RegisterProjectFile: false),
                    TimelineRenderStepExecutor.ConfigJsonOptions),
                ["assets"] = new JsonObject
                {
                    [$"projectFile:{reference.ProjectFileId}"] = new JsonObject { ["localPath"] = Clip, ["fingerprint"] = "clip|1", ["probe"] = Probe.DeepClone() },
                },
                ["outputPath"] = Path.Combine(OutputRoot, outputName),
                ["clearance"] = clearance ?? new JsonObject { ["kind"] = "stored", ["documentId"] = document.Id.ToString("D") },
                ["progressToken"] = "token-1",
            };
        }

        public async ValueTask DisposeAsync() => await Harness.DisposeAsync();
    }

    private static EditTimeline DefaultDocument(long frames) => Document(frames, caption: null);

    private static EditTimeline Nested(long frames, string? nestedTitle, string? nestedCaption, int depth, bool onlyNested, string? subtext = null)
    {
        var asset = new AssetRef(AssetRefKind.ProjectFile, FileId, null);
        var settings = new EditTimelineSettings(320, 180, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0);
        var inner = new List<Item> { new MediaClip(Guid.NewGuid(), "clip", 0, frames, asset, 0) };
        var text = new List<Item>();
        if (nestedTitle is not null || subtext is not null)
        {
            text.Add(new TitleClip(Guid.NewGuid(), "title", 0, frames, nestedTitle ?? string.Empty, Subtext: subtext));
        }

        if (nestedCaption is not null)
        {
            text.Add(new Caption(Guid.NewGuid(), "cap", 0, frames, nestedCaption, "en", true, null, null, null));
        }

        var sequences = new List<EditSequence>();
        var innermostTracks = new List<Track>
        {
            new(Guid.NewGuid(), TrackKind.Video, "V", null, 64, false, true, false, false, null, inner),
            new(Guid.NewGuid(), TrackKind.Video, "T", null, 64, false, true, false, false, null, text),
        };
        var current = new EditSequence(Guid.NewGuid(), "inner-0", innermostTracks);
        sequences.Add(current);
        for (var level = 1; level < depth; level++)
        {
            var wrapper = new List<Item> { new CompoundClip(Guid.NewGuid(), $"compound-{level}", 0, frames, current.Id) };
            current = new EditSequence(Guid.NewGuid(), $"inner-{level}", [new Track(Guid.NewGuid(), TrackKind.Video, "V", null, 64, false, true, false, false, null, wrapper)]);
            sequences.Add(current);
        }

        var top = new List<Item> { new CompoundClip(Guid.NewGuid(), "compound", 0, frames, current.Id) };
        if (!onlyNested)
        {
            top.Add(new TitleClip(Guid.NewGuid(), "top", 0, frames, "top level words"));
        }

        var tracks = new List<Track> { new(Guid.NewGuid(), TrackKind.Video, "V", null, 64, false, true, false, false, null, top) };
        return new EditTimeline(Guid.NewGuid(), ProjectId, "doc", settings, tracks, [], null, null, null, sequences);
    }

    private static EditTimeline Variant(Func<EditTimeline, EditTimeline> change, long frames) => change(Document(frames, null));

    private static EditTimeline Document(long frames, string? caption)
    {
        var asset = new AssetRef(AssetRefKind.ProjectFile, FileId, null);
        var settings = new EditTimelineSettings(320, 180, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0);
        var items = new List<Item> { new MediaClip(Guid.NewGuid(), "clip", 0, frames, asset, 0) };
        var tracks = new List<Track> { new(Guid.NewGuid(), TrackKind.Video, "V", null, 64, false, true, false, false, null, items) };
        if (caption is not null)
        {
            tracks.Add(new Track(Guid.NewGuid(), TrackKind.Video, "T", null, 64, false, true, false, false, null,
                [new Caption(Guid.NewGuid(), "cap", 0, frames, caption, "en", true, null, null, null)]));
        }

        return new EditTimeline(Guid.NewGuid(), ProjectId, "doc", settings, tracks, [], null, null);
    }

    private static EditTimeline OverKeyframedGainCeiling(long frames)
    {
        var asset = new AssetRef(AssetRefKind.ProjectFile, FileId, null);
        var settings = new EditTimelineSettings(320, 180, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0);
        const int count = 9;
        var each = frames / count;
        var audio = new List<Item>();
        for (var i = 0; i < count; i++)
        {
            audio.Add(new MediaClip(Guid.NewGuid(), $"audio-{i}", i * each, (i + 1) * each, asset, 0,
                GainDb: new Keyframed<double>(0, [new Keyframe<double>(0, 6, InterpKind.Linear), new Keyframe<double>(each, -6, InterpKind.Linear)])));
        }

        return new EditTimeline(Guid.NewGuid(), ProjectId, "doc", settings,
            [
                new Track(Guid.NewGuid(), TrackKind.Video, "V", null, 64, false, true, false, false, null,
                    [new MediaClip(Guid.NewGuid(), "clip", 0, frames, asset, 0)]),
                new Track(Guid.NewGuid(), TrackKind.Audio, "A", null, 64, false, true, false, false, null, audio),
            ], [], null, null);
    }

    private sealed class Pump(RpcHarness harness)
    {
        private Task<JsonObject>? pending;

        public async Task<JsonObject?> NextAsync(TimeSpan wait)
        {
            pending ??= harness.ReadAsync();
            if (await Task.WhenAny(pending, Task.Delay(wait)) != pending)
            {
                return null;
            }

            var message = await pending;
            pending = null;
            if (message["method"] is not null)
            {
                if (message["id"] is not null)
                {
                    await harness.SendAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = message["id"]!.DeepClone(), ["error"] = NotAvailable()["error"]!.DeepClone() });
                }
            }

            return message;
        }
    }

    private static async Task<JsonObject> CancelOnceFfmpegRuns(Scenario scenario, int renderId, string clipName)
    {
        var pump = new Pump(scenario.Harness);
        var started = false;
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (!started && DateTime.UtcNow < deadline)
        {
            var message = await pump.NextAsync(TimeSpan.FromMilliseconds(200));
            if (message is not null && message["method"] is null)
            {
                throw new InvalidOperationException("the render ended before ffmpeg started: " + message.ToJsonString());
            }

            started = RpcFixtures.WaitForProcess(clipName, TimeSpan.FromMilliseconds(1));
        }

        started.Should().BeTrue("the cancel must reach a render whose ffmpeg is already running: " + RpcFixtures.DescribeFfmpegProcesses());
        await scenario.Harness.SendRequestAsync(renderId + 1, "job.cancel", new JsonObject { ["id"] = renderId });
        while (DateTime.UtcNow < deadline)
        {
            var message = await pump.NextAsync(TimeSpan.FromMilliseconds(200));
            if (message is not null && message["method"] is null && message["id"]!.GetValue<int>() == renderId)
            {
                return message;
            }
        }

        throw new TimeoutException("the render never answered the cancel");
    }

    private static string ErrorCode(JsonObject response) => response["error"]!["data"]!["code"]!.GetValue<string>();

    private static async Task<(JsonObject Response, List<JsonObject> Engine)> Converse(RpcHarness harness, int id, JsonObject request, Func<JsonObject, JsonNode?>? answer = null)
    {
        await harness.SendRequestAsync(id, "render.timeline", request);
        var seen = new List<JsonObject>();
        while (true)
        {
            var message = await harness.ReadAsync();
            if (message["method"] is JsonValue method)
            {
                seen.Add(message);
                if (message["id"] is not null)
                {
                    var reply = answer?.Invoke(message);
                    var envelope = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = message["id"]!.DeepClone() };
                    if (reply is JsonObject { } error && error.ContainsKey("error"))
                    {
                        envelope["error"] = error["error"]!.DeepClone();
                    }
                    else
                    {
                        envelope["result"] = reply?.DeepClone();
                    }

                    await harness.SendAsync(envelope);
                }

                continue;
            }

            return (message, seen);
        }
    }

    private static JsonNode NotAvailable() => new JsonObject
    {
        ["error"] = new JsonObject { ["code"] = -32000, ["message"] = "not available", ["data"] = new JsonObject { ["code"] = "not_available" } },
    };

    [Fact]
    public async Task Render_before_initialize_is_refused_by_name()
    {
        await using var harness = new RpcHarness();

        var response = await harness.CallAsync(1, "render.timeline", new JsonObject());

        ErrorCode(response).Should().Be("ENGINE_NOT_INITIALIZED");
    }

    [UnixOnlyFact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public async Task Initialize_validates_the_output_root()
    {
        await using var harness = new RpcHarness();
        var open = RpcFixtures.NewDirectory();
        File.SetUnixFileMode(open, (UnixFileMode)0x1FF);

        foreach (var path in new[] { "relative", "/definitely/not/here", open })
        {
            var parameters = RpcHarness.InitializeParams();
            parameters["outputRoot"] = path;

            var response = await harness.CallAsync(1, "initialize", parameters);

            ErrorCode(response).Should().Be("ENGINE_INVALID_PARAMS", path);
            response["error"]!["data"]!["field"]!.GetValue<string>().Should().Be("outputRoot");
        }
    }

    [FfmpegFact]
    public async Task A_stored_timeline_renders_and_reports_the_step_output_shape()
    {
        await using var scenario = new Scenario();
        await scenario.StartAsync();

        var (response, seen) = await Converse(scenario.Harness, 2, scenario.Request("out.mp4"), message => message["method"]!.GetValue<string>() switch
        {
            "cache.fetch" => new JsonObject { ["hit"] = false },
            _ => null,
        });

        var result = response["result"]!;
        result["status"]!.GetValue<string>().Should().Be("completed");
        result["width"]!.GetValue<int>().Should().Be(320);
        result["height"]!.GetValue<int>().Should().Be(180);
        result["regions"]!["total"]!.GetValue<int>().Should().BeGreaterThan(0);
        result["invocations"]!.AsArray().Should().NotBeEmpty();
        var output = result["outputPath"]!.GetValue<string>();
        File.Exists(output).Should().BeTrue();
        result["outputSha256"]!.GetValue<string>().Should().Be(Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(output))));
        seen.Select(m => m["method"]!.GetValue<string>()).Should().Contain(["cache.fetch", "cache.store", "$/progress"]);
        seen.Where(m => m["method"]!.GetValue<string>() == "$/progress").Should().OnlyContain(m => m["params"]!["token"]!.GetValue<string>() == "token-1");
    }

    [FfmpegFact]
    public async Task A_cache_the_host_does_not_provide_is_a_miss_and_the_render_still_completes()
    {
        await using var scenario = new Scenario();
        await scenario.StartAsync();

        var (response, _) = await Converse(scenario.Harness, 2, scenario.Request("out.mp4"), _ => NotAvailable());

        response["result"]!["status"]!.GetValue<string>().Should().Be("completed");
        response["result"]!["regions"]!["cached"]!.GetValue<int>().Should().Be(0);
    }

    [FfmpegFact]
    public async Task A_second_render_may_overwrite_the_engines_own_output_but_not_a_foreign_file()
    {
        await using var scenario = new Scenario();
        await scenario.StartAsync();
        File.WriteAllText(Path.Combine(scenario.OutputRoot, "foreign.mp4"), "not the engine's");

        var first = await Converse(scenario.Harness, 2, scenario.Request("out.mp4"), _ => NotAvailable());
        var second = await Converse(scenario.Harness, 3, scenario.Request("out.mp4"), _ => NotAvailable());
        var foreign = await Converse(scenario.Harness, 4, scenario.Request("foreign.mp4"), _ => NotAvailable());

        first.Response["result"].Should().NotBeNull();
        second.Response["result"].Should().NotBeNull();
        ErrorCode(foreign.Response).Should().Be("ENGINE_INVALID_PARAMS");
        File.ReadAllText(Path.Combine(scenario.OutputRoot, "foreign.mp4")).Should().Be("not the engine's");
    }

    [FfmpegUnixFact]
    public async Task An_output_path_outside_the_roots_or_through_a_link_is_refused()
    {
        await using var scenario = new Scenario();
        await scenario.StartAsync();
        var elsewhere = RpcFixtures.NewScratchRoot();
        var link = Path.Combine(scenario.OutputRoot, "link");
        Directory.CreateSymbolicLink(link, elsewhere);

        foreach (var path in new[] { Path.Combine(elsewhere, "out.mp4"), Path.Combine(link, "out.mp4"), scenario.OutputRoot + "/../x.mp4", "relative.mp4", Path.Combine(scenario.OutputRoot, "missing-folder", "out.mp4") })
        {
            var request = scenario.Request("out.mp4");
            request["outputPath"] = path;

            var response = (await Converse(scenario.Harness, 2, request, _ => NotAvailable())).Response;

            ErrorCode(response).Should().Be("ENGINE_INVALID_PARAMS", path);
            response["error"]!["data"]!["field"]!.GetValue<string>().Should().Be("outputPath");
        }

        Directory.GetFileSystemEntries(elsewhere).Should().BeEmpty();
    }

    [FfmpegFact]
    public async Task A_run_timeline_clearance_is_refused_by_name()
    {
        await using var scenario = new Scenario();
        await scenario.StartAsync();

        var response = (await Converse(scenario.Harness, 2, scenario.Request("out.mp4", clearance: new JsonObject { ["kind"] = "run" }))).Response;

        ErrorCode(response).Should().Be("CLEARANCE_GRANT_REQUIRED");
        File.Exists(Path.Combine(scenario.OutputRoot, "out.mp4")).Should().BeFalse();
    }

    [FfmpegFact]
    public async Task An_asset_that_is_not_a_plain_file_or_a_missing_asset_is_refused()
    {
        await using var scenario = new Scenario();
        await scenario.StartAsync();
        var request = scenario.Request("out.mp4");
        request["assets"]!.AsObject().First().Value!["localPath"] = "/dev/null";
        var missing = scenario.Request("out2.mp4");
        missing["assets"] = new JsonObject();

        var device = (await Converse(scenario.Harness, 2, request)).Response;
        var absent = (await Converse(scenario.Harness, 3, missing)).Response;

        ErrorCode(device).Should().Be("ENGINE_INVALID_PARAMS");
        ErrorCode(absent).Should().Be("DOCUMENT_INVALID");
    }

    [FfmpegFact]
    public async Task Text_the_host_cannot_screen_is_refused_and_nothing_is_rendered()
    {
        await using var scenario = new Scenario();
        await scenario.StartAsync();
        var request = scenario.Request("out.mp4", frames => Document(frames, "hello there"));

        var (response, seen) = await Converse(scenario.Harness, 2, request, _ => NotAvailable());

        ErrorCode(response).Should().Be("CONTENT_SCREEN_UNAVAILABLE");
        seen.Select(m => m["method"]!.GetValue<string>()).Should().Contain("text.screen");
        File.Exists(Path.Combine(scenario.OutputRoot, "out.mp4")).Should().BeFalse();
    }

    [FfmpegFact]
    public async Task Text_the_host_blocks_is_refused_with_its_own_message()
    {
        await using var scenario = new Scenario();
        await scenario.StartAsync();
        var request = scenario.Request("out.mp4", frames => Document(frames, "not allowed"));

        var (response, _) = await Converse(scenario.Harness, 2, request, message =>
            message["method"]!.GetValue<string>() == "text.screen"
                ? new JsonObject { ["action"] = "block", ["userMessage"] = "That wording is not allowed." }
                : NotAvailable());

        ErrorCode(response).Should().Be("CONTENT_BLOCKED");
        response["error"]!["message"]!.GetValue<string>().Should().Be("That wording is not allowed.");
    }

    [FfmpegFact]
    public async Task Text_the_host_allows_renders_and_text_the_host_already_screened_is_not_asked_about()
    {
        await using var scenario = new Scenario();
        await scenario.StartAsync();
        var allowed = scenario.Request("allowed.mp4", frames => Document(frames, "hello there"));
        var declared = scenario.Request("declared.mp4", frames => Document(frames, "hello there"), clearance: null, textScreened: true);

        var first = await Converse(scenario.Harness, 2, allowed, message =>
            message["method"]!.GetValue<string>() == "text.screen" ? new JsonObject { ["action"] = "allow" } : NotAvailable());
        var second = await Converse(scenario.Harness, 3, declared, _ => NotAvailable());

        first.Response["result"].Should().NotBeNull();
        first.Engine.Select(m => m["method"]!.GetValue<string>()).Should().Contain("text.screen");
        second.Response["result"].Should().NotBeNull();
        second.Engine.Select(m => m["method"]!.GetValue<string>()).Should().NotContain("text.screen");
    }

    [FfmpegFact]
    public async Task Cancelling_a_render_answers_cancelled_and_leaves_no_ffmpeg_running()
    {
        var victim = $"victim-{Guid.NewGuid():N}.mp4";
        await using var scenario = new Scenario(budgetSeconds: 120);
        await scenario.StartAsync(seconds: 20, size: "1280x720", clipName: victim);
        var request = scenario.Request("long.mp4", frames => Document(frames, null), frames: 600);
        await scenario.Harness.SendRequestAsync(7, "render.timeline", request);

        var render = await CancelOnceFfmpegRuns(scenario, 7, victim);

        ErrorCode(render).Should().Be("ENGINE_CANCELLED");
        RpcFixtures.ChildFfmpegCount(victim).Should().Be(0, RpcFixtures.DescribeProcessesMentioning(victim));
    }

    [FfmpegFact]
    public async Task Text_nested_in_compound_clips_is_screened_too_and_fails_closed_when_the_host_cannot()
    {
        await using var scenario = new Scenario();
        await scenario.StartAsync();
        var cases = new (string Name, Func<long, EditTimeline> Build)[]
        {
            ("nested title", frames => Nested(frames, "nested title words", null, depth: 1, onlyNested: true)),
            ("nested caption", frames => Nested(frames, null, "nested caption words", depth: 1, onlyNested: true)),
            ("deeper nesting", frames => Nested(frames, "deep title words", null, depth: 3, onlyNested: true)),
            ("nested with a top-level title", frames => Nested(frames, "nested title words", null, depth: 2, onlyNested: false)),
            ("band subtext", frames => Nested(frames, null, null, depth: 1, onlyNested: true, subtext: "subtext words")),
        };
        var id = 2;

        foreach (var (name, build) in cases)
        {
            var (response, seen) = await Converse(scenario.Harness, id++, scenario.Request($"{id}.mp4", build), _ => NotAvailable());

            ErrorCode(response).Should().Be("CONTENT_SCREEN_UNAVAILABLE", name);
            seen.Select(m => m["method"]!.GetValue<string>()).Should().Contain("text.screen", name);
        }

        Directory.GetFileSystemEntries(scenario.OutputRoot).Should().BeEmpty();
    }

    [FfmpegFact]
    public async Task Nested_text_the_host_blocks_is_blocked()
    {
        await using var scenario = new Scenario();
        await scenario.StartAsync();

        var (response, seen) = await Converse(scenario.Harness, 2, scenario.Request("out.mp4", frames => Nested(frames, "deep words", null, depth: 2, onlyNested: true)), message =>
            message["method"]!.GetValue<string>() == "text.screen" ? new JsonObject { ["action"] = "block", ["userMessage"] = "No." } : NotAvailable());

        ErrorCode(response).Should().Be("CONTENT_BLOCKED");
        seen.Select(m => m["method"]!.GetValue<string>()).Should().Contain("text.screen");
    }

    [FfmpegFact]
    public async Task A_cache_hit_is_used_only_when_its_size_and_digest_match_what_the_host_said()
    {
        await using var scenario = new Scenario();
        await scenario.StartAsync();

        var (response, seen) = await Converse(scenario.Harness, 2, scenario.Request("out.mp4"), message =>
        {
            if (message["method"]!.GetValue<string>() != "cache.fetch")
            {
                return NotAvailable();
            }

            File.WriteAllBytes(message["params"]!["destinationPath"]!.GetValue<string>(), [1, 2, 3, 4]);
            return new JsonObject { ["hit"] = true, ["sizeBytes"] = 4, ["sha256"] = new string('0', 64) };
        });

        response["result"]!["status"]!.GetValue<string>().Should().Be("completed");
        response["result"]!["regions"]!["cached"]!.GetValue<int>().Should().Be(0);
        seen.Select(m => m["method"]!.GetValue<string>()).Should().Contain("cache.fetch");
    }

    [FfmpegFact]
    public async Task A_cache_hit_without_a_size_and_digest_is_a_miss()
    {
        await using var scenario = new Scenario();
        await scenario.StartAsync();

        var (response, _) = await Converse(scenario.Harness, 2, scenario.Request("out.mp4"), message =>
        {
            if (message["method"]!.GetValue<string>() != "cache.fetch")
            {
                return NotAvailable();
            }

            File.WriteAllBytes(message["params"]!["destinationPath"]!.GetValue<string>(), [1, 2, 3, 4]);
            return new JsonObject { ["hit"] = true };
        });

        response["result"]!["regions"]!["cached"]!.GetValue<int>().Should().Be(0);
    }

    [FfmpegFact]
    public async Task An_output_with_the_wrong_extension_is_refused()
    {
        await using var scenario = new Scenario();
        await scenario.StartAsync();

        foreach (var name in new[] { "out.m3u8", "out.mpd", "out%d.mp4x", "out.mkv", "out" })
        {
            var response = (await Converse(scenario.Harness, 2, scenario.Request(name), _ => NotAvailable())).Response;

            ErrorCode(response).Should().Be("ENGINE_INVALID_PARAMS", name);
        }

        Directory.GetFileSystemEntries(scenario.OutputRoot).Should().BeEmpty();
    }

    [FfmpegUnixFact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public async Task A_folder_under_the_output_root_that_others_can_write_to_is_refused()
    {
        await using var scenario = new Scenario();
        await scenario.StartAsync();
        var open = Path.Combine(scenario.OutputRoot, "open");
        Directory.CreateDirectory(open);
        File.SetUnixFileMode(open, (UnixFileMode)0x1FF);
        var request = scenario.Request("out.mp4");
        request["outputPath"] = Path.Combine(open, "out.mp4");

        var response = (await Converse(scenario.Harness, 2, request, _ => NotAvailable())).Response;

        ErrorCode(response).Should().Be("ENGINE_INVALID_PARAMS");
        Directory.GetFileSystemEntries(open).Should().BeEmpty();
    }

    [FfmpegFact]
    public async Task A_cancelled_render_leaves_no_partial_file_and_the_same_path_can_be_used_again()
    {
        var victim = $"victim-{Guid.NewGuid():N}.mp4";
        await using var scenario = new Scenario(budgetSeconds: 120);
        await scenario.StartAsync(seconds: 20, size: "1280x720", clipName: victim);
        var request = scenario.Request("out.mp4", frames => Document(frames, null), frames: 600);
        await scenario.Harness.SendRequestAsync(7, "render.timeline", request);

        var render = await CancelOnceFfmpegRuns(scenario, 7, victim);

        ErrorCode(render).Should().Be("ENGINE_CANCELLED");
        Directory.GetFileSystemEntries(scenario.OutputRoot).Should().BeEmpty();
    }

    [Fact]
    public void A_file_that_appears_before_the_final_step_is_never_replaced()
    {
        var root = RpcFixtures.NewScratchRoot();
        var policy = new OutputPathPolicy(root, null);
        var final = Path.Combine(root, "out.mp4");
        var temporary = policy.TemporaryNameFor(final);
        File.WriteAllText(temporary, "rendered");
        File.WriteAllText(final, "someone else's file");

        var commit = () => policy.Commit(temporary, final);

        commit.Should().Throw<RpcException>().Which.DataCode.Should().Be("ENGINE_INVALID_PARAMS");
        File.ReadAllText(final).Should().Be("someone else's file");
        Path.GetExtension(temporary).Should().Be(".mp4");
    }

    [Fact]
    public void A_committed_output_is_the_engines_own_and_can_be_replaced_by_its_next_render()
    {
        var root = RpcFixtures.NewScratchRoot();
        var policy = new OutputPathPolicy(root, null);
        var final = Path.Combine(root, "out.mp4");
        var first = policy.TemporaryNameFor(final);
        File.WriteAllText(first, "first");
        policy.Commit(first, final);
        var second = policy.TemporaryNameFor(final);
        File.WriteAllText(second, "second");

        policy.Commit(second, final);

        File.ReadAllText(final).Should().Be("second");
        File.Exists(first).Should().BeFalse();
        File.Exists(second).Should().BeFalse();
    }

    [FfmpegFact]
    public async Task A_document_over_the_render_limit_answers_DOCUMENT_INVALID_as_invalid_params()
    {
        await using var scenario = new Scenario();
        await scenario.StartAsync();

        var (response, _) = await Converse(scenario.Harness, 2, scenario.Request("out.mp4", OverKeyframedGainCeiling), _ => NotAvailable());

        response["error"]!["code"]!.GetValue<int>().Should().Be(-32602);
        ErrorCode(response).Should().Be("DOCUMENT_INVALID");
        File.Exists(Path.Combine(scenario.OutputRoot, "out.mp4")).Should().BeFalse();
    }

    [FfmpegFact]
    public async Task A_missing_lut_or_insert_asset_is_a_document_error_and_a_lut_needs_no_probe()
    {
        await using var scenario = new Scenario();
        await scenario.StartAsync();
        var lutId = Guid.NewGuid();
        var lut = new AssetRef(AssetRefKind.ProjectFile, lutId, null);
        EditTimeline WithLut(long frames) => Variant(d => d with { Tracks = [d.Tracks[0] with { Items = [new MediaClip(d.Tracks[0].Items[0].Id, "clip", 0, frames, new AssetRef(AssetRefKind.ProjectFile, FileId, null), Grade: new GradeStack(true, [new GradeNode(Guid.NewGuid(), Lut: new GradeLut(lut))]))] }] }, frames);

        var missing = (await Converse(scenario.Harness, 2, scenario.Request("lut.mp4", WithLut), _ => NotAvailable())).Response;
        var request = scenario.Request("lut.mp4", WithLut);
        var lutFile = Path.Combine(RpcFixtures.NewDirectory(), "bad.cube");
        File.WriteAllText(lutFile, "TITLE \"broken\"\nLUT_3D_SIZE 33\n0 0 0\n");
        request["assets"]![$"projectFile:{lutId}"] = new JsonObject { ["localPath"] = lutFile, ["fingerprint"] = "lut|1" };
        var broken = (await Converse(scenario.Harness, 3, request, _ => NotAvailable())).Response;

        ErrorCode(missing).Should().Be("DOCUMENT_INVALID");
        ErrorCode(broken).Should().Be("LUT_INVALID");
        broken["error"]!["data"]!["reason"].Should().NotBeNull();
        broken["error"]!["data"]!["fileId"]!.GetValue<string>().Should().Be(lutId.ToString("D"));
        Directory.GetFileSystemEntries(scenario.OutputRoot).Should().BeEmpty();
    }

    [FfmpegFact]
    public async Task A_run_timeline_document_cannot_be_rendered_with_a_stored_clearance()
    {
        await using var scenario = new Scenario();
        await scenario.StartAsync();

        var response = (await Converse(scenario.Harness, 2, scenario.Request("out.mp4", frames => Variant(d => d with { Name = "Shadow timeline" }, frames)), _ => NotAvailable())).Response;

        ErrorCode(response).Should().Be("CENSOR_NOT_CARRIED");
        File.Exists(Path.Combine(scenario.OutputRoot, "out.mp4")).Should().BeFalse();
    }

    [FfmpegFact]
    public async Task A_stored_clearance_needs_no_document_id()
    {
        await using var scenario = new Scenario();
        await scenario.StartAsync();

        var missing = (await Converse(scenario.Harness, 2, scenario.Request("a.mp4", clearance: new JsonObject { ["kind"] = "stored" }), _ => NotAvailable())).Response;
        var other = (await Converse(scenario.Harness, 3, scenario.Request("b.mp4", clearance: new JsonObject { ["kind"] = "stored", ["documentId"] = Guid.NewGuid().ToString("D") }), _ => NotAvailable())).Response;

        missing["error"].Should().BeNull(missing.ToJsonString());
        other["error"].Should().BeNull(other.ToJsonString());
        File.Exists(Path.Combine(scenario.OutputRoot, "a.mp4")).Should().BeTrue();
    }

    [FfmpegFact]
    public async Task An_asset_ffmpeg_cannot_read_fails_the_render_by_name_and_leaves_no_output()
    {
        await using var scenario = new Scenario();
        await scenario.StartAsync();
        var request = scenario.Request("out.mp4");
        var fake = Path.Combine(RpcFixtures.NewDirectory(), "clip.mp4");
        File.WriteAllText(fake, "this is not a video");
        request["assets"]!.AsObject().First().Value!["localPath"] = fake;

        var response = (await Converse(scenario.Harness, 2, request, _ => NotAvailable())).Response;

        ErrorCode(response).Should().Be("RENDER_FAILED");
        Directory.GetFileSystemEntries(scenario.OutputRoot).Should().BeEmpty();
    }

    [FfmpegFact]
    public async Task A_document_with_an_insert_intent_and_no_resolution_is_refused_by_name()
    {
        await using var scenario = new Scenario();
        await scenario.StartAsync();
        EditTimeline WithIntent(long frames) => Variant(d => d with
        {
            Tracks = [d.Tracks[0] with { Items = [.. d.Tracks[0].Items, new InsertClip(Guid.NewGuid(), "insert", 0, frames, InsertIntent: new InsertIntent("m0", "r0", new InsertContentRef(InsertContentRef.ProjectFileKind, FileId)))] }],
        }, frames);

        var response = (await Converse(scenario.Harness, 2, scenario.Request("out.mp4", WithIntent), _ => NotAvailable())).Response;

        ErrorCode(response).Should().Be("INSERT_UNRESOLVED");
    }

    [FfmpegFact]
    public async Task A_review_answer_renders_and_is_reported_not_hidden()
    {
        await using var scenario = new Scenario();
        await scenario.StartAsync();

        var (response, _) = await Converse(scenario.Harness, 2, scenario.Request("out.mp4", frames => Document(frames, "borderline words")), message =>
            message["method"]!.GetValue<string>() == "text.screen" ? new JsonObject { ["action"] = "review", ["userMessage"] = "queued" } : NotAvailable());

        response["result"]!["status"]!.GetValue<string>().Should().Be("completed");
        response["result"]!["textScreening"]!["reviewAnswers"]!.GetValue<int>().Should().BeGreaterThan(0);
    }

    [FfmpegFact]
    public async Task A_screen_answer_the_engine_cannot_read_fails_closed()
    {
        await using var scenario = new Scenario();
        await scenario.StartAsync();

        foreach (var answer in new JsonNode?[] { new JsonObject { ["action"] = "maybe" }, new JsonObject(), JsonValue.Create("allow"), null })
        {
            var (response, _) = await Converse(scenario.Harness, 2, scenario.Request("out.mp4", frames => Document(frames, "hello there")), message =>
                message["method"]!.GetValue<string>() == "text.screen" ? answer : NotAvailable());

            ErrorCode(response).Should().Be("CONTENT_SCREEN_UNAVAILABLE", answer?.ToJsonString() ?? "null");
        }

        Directory.GetFileSystemEntries(scenario.OutputRoot).Should().BeEmpty();
    }

    [FfmpegFact]
    public async Task A_missing_insert_asset_is_a_document_error_and_a_lut_the_engine_does_not_support_is_named()
    {
        await using var scenario = new Scenario();
        await scenario.StartAsync();
        var insertAsset = new AssetRef(AssetRefKind.ProjectFile, Guid.NewGuid(), null);
        EditTimeline WithInsert(long frames) => Variant(d => d with
        {
            Tracks = [d.Tracks[0] with { Items = [.. d.Tracks[0].Items, new InsertClip(Guid.NewGuid(), "insert", 0, frames, insertAsset)] }],
        }, frames);
        var lutId = Guid.NewGuid();
        EditTimeline WithLut(long frames) => Variant(d => d with { Tracks = [d.Tracks[0] with { Items = [new MediaClip(d.Tracks[0].Items[0].Id, "clip", 0, frames, new AssetRef(AssetRefKind.ProjectFile, FileId, null), Grade: new GradeStack(true, [new GradeNode(Guid.NewGuid(), Lut: new GradeLut(new AssetRef(AssetRefKind.ProjectFile, lutId, null)))]))] }] }, frames);
        var lutRequest = scenario.Request("lut.mp4", WithLut);
        var lutFile = Path.Combine(RpcFixtures.NewDirectory(), "odd.cube");
        File.WriteAllText(lutFile, "TITLE \"odd\"\nSOME_VENDOR_KEYWORD 1\nLUT_3D_SIZE 2\n");
        lutRequest["assets"]![$"projectFile:{lutId}"] = new JsonObject { ["localPath"] = lutFile, ["fingerprint"] = "lut|2" };

        var missing = (await Converse(scenario.Harness, 2, scenario.Request("insert.mp4", WithInsert), _ => NotAvailable())).Response;
        var unsupported = (await Converse(scenario.Harness, 3, lutRequest, _ => NotAvailable())).Response;

        ErrorCode(missing).Should().Be("DOCUMENT_INVALID");
        ErrorCode(unsupported).Should().Be("LUT_UNSUPPORTED");
        unsupported["error"]!["data"]!["keyword"]!.GetValue<string>().Should().Be("SOME_VENDOR_KEYWORD");
    }

    private static readonly Guid InsertId = Guid.Parse("33333333-3333-4333-8333-333333333333");

    private static JsonObject InsertWire()
    {
        JsonObject Frame(long frame) => new()
        {
            ["frameIndex"] = frame,
            ["x0"] = 80.0,
            ["y0"] = 45.0,
            ["x1"] = 240.0,
            ["y1"] = 45.0,
            ["x2"] = 80.0,
            ["y2"] = 135.0,
            ["x3"] = 240.0,
            ["y3"] = 135.0,
        };

        return new JsonObject
        {
            ["keyframes"] = new JsonArray(Frame(0), Frame(44)),
            ["canvasWidth"] = 320,
            ["canvasHeight"] = 180,
        };
    }

    private static InsertIntent IntentFor(Guid contentId) => new(
        "m0", "r0",
        new InsertContentRef(InsertContentRef.ProjectFileKind, ProjectFileId: contentId),
        Matte: "none", Reflections: "none");

    private static EditTimeline WithIntentInsert(long frames, Guid contentId) => Variant(d => d with
    {
        Tracks =
        [
            d.Tracks[0] with
            {
                Items =
                [
                    .. d.Tracks[0].Items,
                    new InsertClip(InsertId, "insert", 0, frames, InsertIntent: IntentFor(contentId)),
                ],
            },
        ],
    }, frames);

    private static (JsonObject Request, string ContentClip) InsertRequest(Scenario scenario, Guid contentId, JsonObject? resolutions)
    {
        string contentClip = RpcFixtures.MakeClip("content.mp4", "320x180", 2, withAudio: false);
        JsonObject request = scenario.Request("insert.mp4", frames => WithIntentInsert(frames, contentId));
        request["assets"]![$"projectFile:{contentId}"] = new JsonObject
        {
            ["localPath"] = contentClip,
            ["fingerprint"] = "content|1",
            ["probe"] = scenario.Probe.DeepClone(),
        };
        if (resolutions is not null)
        {
            request["insertResolutions"] = resolutions;
        }

        return (request, contentClip);
    }

    [FfmpegFact]
    public async Task An_insert_intent_resolves_from_an_eager_payload()
    {
        await using var scenario = new Scenario();
        await scenario.StartAsync();
        Guid contentId = Guid.NewGuid();
        (JsonObject request, _) = InsertRequest(scenario, contentId, new JsonObject { [InsertIntentKey.For(IntentFor(contentId))] = InsertWire() });

        var response = (await Converse(scenario.Harness, 2, request, _ => NotAvailable())).Response;

        response["error"].Should().BeNull(response.ToJsonString());
        File.Exists(Path.Combine(scenario.OutputRoot, "insert.mp4")).Should().BeTrue();
    }

    [FfmpegFact]
    public async Task An_insert_intent_resolves_from_the_host_callback()
    {
        await using var scenario = new Scenario();
        await scenario.StartAsync();
        Guid contentId = Guid.NewGuid();
        (JsonObject request, _) = InsertRequest(scenario, contentId, resolutions: null);

        var response = (await Converse(scenario.Harness, 2, request, message =>
            message["method"]!.GetValue<string>() == "insert.resolve" ? InsertWire() : NotAvailable())).Response;

        response["error"].Should().BeNull(response.ToJsonString());
        File.Exists(Path.Combine(scenario.OutputRoot, "insert.mp4")).Should().BeTrue();
    }

    [FfmpegFact]
    public async Task An_insert_payload_outside_its_bounds_is_refused_by_field()
    {
        await using var scenario = new Scenario();
        await scenario.StartAsync();
        Guid contentId = Guid.NewGuid();
        JsonObject wire = InsertWire();
        wire["keyframes"]![0]!["x0"] = 100000.0;
        (JsonObject request, _) = InsertRequest(scenario, contentId, new JsonObject { [InsertIntentKey.For(IntentFor(contentId))] = wire });

        var response = (await Converse(scenario.Harness, 2, request, _ => NotAvailable())).Response;

        ErrorCode(response).Should().Be("INSERT_INVALID");
        response["error"]!["data"]!["field"]!.GetValue<string>().Should().Be($"insertResolutions.{InsertIntentKey.For(IntentFor(contentId))}.keyframes[0].x0");
        Directory.GetFileSystemEntries(scenario.OutputRoot).Should().BeEmpty();
    }

    [FfmpegFact]
    public async Task An_insert_payload_for_an_id_the_document_does_not_hold_is_refused()
    {
        await using var scenario = new Scenario();
        await scenario.StartAsync();
        Guid contentId = Guid.NewGuid();
        Guid unknown = Guid.NewGuid();
        (JsonObject request, _) = InsertRequest(scenario, contentId, new JsonObject { [unknown.ToString("D")] = InsertWire() });

        var response = (await Converse(scenario.Harness, 2, request, _ => NotAvailable())).Response;

        ErrorCode(response).Should().Be("INSERT_INVALID");
        response["error"]!["data"]!["field"]!.GetValue<string>().Should().Be($"insertResolutions.{unknown:D}");
    }

    private static string NormalizeArg(string arg) => arg.StartsWith('/') ? "<path>" : arg;

    private static List<string> NormalizeInvocations(IEnumerable<IEnumerable<string>> invocations) =>
        invocations.Select(argv => string.Join('\u0001', argv.Select(NormalizeArg))).ToList();

    private static List<string> NormalizeInvocations(JsonArray invocations) =>
        invocations.Select(node => string.Join('\u0001', node!.AsArray().Select(a => NormalizeArg(a!.GetValue<string>())))).ToList();

    [FfmpegFact]
    public async Task The_rpc_render_is_byte_identical_to_the_in_process_wire_render()
    {
        await using var scenario = new Scenario();
        await scenario.StartAsync();
        Guid contentId = Guid.NewGuid();
        EditTimeline? document = null;
        string contentClip = RpcFixtures.MakeClip("content-parity.mp4", "320x180", 2, withAudio: false);
        JsonObject request = scenario.Request("parity.mp4", frames => document = WithIntentInsert(frames, contentId));
        request["assets"]![$"projectFile:{contentId}"] = new JsonObject
        {
            ["localPath"] = contentClip,
            ["fingerprint"] = "content|1",
            ["probe"] = scenario.Probe.DeepClone(),
        };
        request["insertResolutions"] = new JsonObject
        {
            [InsertIntentKey.For(IntentFor(contentId))] = InsertWire(),
        };

        var rpc = (await Converse(scenario.Harness, 2, request, _ => NotAvailable())).Response;
        rpc["error"].Should().BeNull(rpc.ToJsonString());

        var sourceRef = new AssetRef(AssetRefKind.ProjectFile, FileId, null);
        var contentRef = new AssetRef(AssetRefKind.ProjectFile, contentId, null);
        MediaProbeResult probe = scenario.Probe.Deserialize<MediaProbeResult>(JsonSerializerOptions.Web)!;
        var assets = new Dictionary<AssetRef, LocalAsset>
        {
            [sourceRef] = new(scenario.Clip, "clip|1", probe),
            [contentRef] = new(contentClip, "content|1", probe),
        };
        InsertResolutionWire wire = InsertWire().Deserialize<InsertResolutionWire>(JsonSerializerOptions.Web)!;

        string dir = RpcFixtures.NewDirectory();
        string scratch = Path.Combine(dir, "render");
        Directory.CreateDirectory(scratch);
        string output = Path.Combine(dir, "parity.mp4");
        var editing = new VideoEditingOptions { FfmpegThreads = 2, MaxConcurrentJobs = 1, DerivativeMaxConcurrentJobs = 1 };
        var runner = new FfmpegVideoToolRunner(editing, NullLogger<FfmpegVideoToolRunner>.Instance);
        var environment = new TimelineRenderEnvironment(
            runner, scratch, RpcFixtures.FontFile, TimeSpan.FromMinutes(2), 2, NullRegionCache.Instance, document!.ProjectId)
        {
            Clearance = null,
            InsertWireContext = new InsertWireRenderContext(
                new Dictionary<string, InsertResolutionWire> { [InsertIntentKey.For(IntentFor(contentId))] = wire },
                null,
                assets),
        };
        var config = new TimelineRenderStepConfig(
            document.Id, Preset: TimelineRenderPreset.Master, OutputFileName: "out.mp4", RegisterProjectFile: false);
        TimelineRenderResult inProcess = await new TimelineRenderer(NullLogger.Instance)
            .RenderAsync(document, config, assets, output, environment, CancellationToken.None);

        string inProcessSha = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(output)));
        rpc["result"]!["outputSha256"]!.GetValue<string>().Should().Be(inProcessSha);
        NormalizeInvocations(rpc["result"]!["invocations"]!.AsArray())
            .Should().Equal(NormalizeInvocations(inProcess.Invocations));
    }

    [FfmpegFact]
    public async Task An_invalid_callback_payload_is_refused_by_field()
    {
        await using var scenario = new Scenario();
        await scenario.StartAsync();
        Guid contentId = Guid.NewGuid();
        (JsonObject request, _) = InsertRequest(scenario, contentId, resolutions: null);
        JsonObject wire = InsertWire();
        wire["keyframes"]![0]!["x0"] = 1_000_000.0;

        var response = (await Converse(scenario.Harness, 2, request, message =>
            message["method"]!.GetValue<string>() == "insert.resolve" ? wire : NotAvailable())).Response;

        ErrorCode(response).Should().Be("INSERT_INVALID");
        response["error"]!["data"]!["field"]!.GetValue<string>().Should().Be("insert.resolve.keyframes[0].x0");
    }

    [FfmpegFact]
    public async Task A_payload_over_the_keyframe_cap_is_refused()
    {
        await using var scenario = new Scenario();
        await scenario.StartAsync();
        Guid contentId = Guid.NewGuid();
        JsonObject wire = InsertWire();
        var frames = new JsonArray();
        var template = wire["keyframes"]![0]!;
        for (int i = 0; i <= InsertResolutionWire.MaxKeyframes; i++)
        {
            JsonObject frame = template.DeepClone().AsObject();
            frame["frameIndex"] = i;
            frames.Add(frame);
        }

        wire["keyframes"] = frames;
        (JsonObject request, _) = InsertRequest(scenario, contentId, new JsonObject
        {
            [InsertIntentKey.For(IntentFor(contentId))] = wire,
        });

        var response = (await Converse(scenario.Harness, 2, request, _ => NotAvailable())).Response;

        ErrorCode(response).Should().Be("INSERT_INVALID");
        response["error"]!["data"]!["field"]!.GetValue<string>()
            .Should().Be($"insertResolutions.{InsertIntentKey.For(IntentFor(contentId))}.keyframes");
    }

    [FfmpegFact]
    public async Task Every_content_fit_word_answers_on_a_small_and_a_normal_canvas()
    {
        await using var scenario = new Scenario(budgetSeconds: 180);
        await scenario.StartAsync();
        int id = 2;
        foreach ((int width, int height) in new[] { (100, 100), (320, 180) })
        {
            JsonObject Frame(long frame) => new()
            {
                ["frameIndex"] = frame,
                ["x0"] = 0.2 * width,
                ["y0"] = 0.2 * height,
                ["x1"] = 0.8 * width,
                ["y1"] = 0.2 * height,
                ["x2"] = 0.2 * width,
                ["y2"] = 0.8 * height,
                ["x3"] = 0.8 * width,
                ["y3"] = 0.8 * height,
            };

            foreach (string mode in new[] { "contain", "cover", "stretch", "auto" })
            {
                Guid contentId = Guid.NewGuid();
                JsonObject wire = InsertWire();
                wire["keyframes"] = new JsonArray(Frame(0), Frame(44));
                wire["canvasWidth"] = width;
                wire["canvasHeight"] = height;
                wire["contentFit"] = new JsonObject
                {
                    ["mode"] = mode,
                    ["targetWidth"] = width,
                    ["targetHeight"] = height,
                };
                (JsonObject request, _) = InsertRequest(scenario, contentId, new JsonObject
                {
                    [InsertIntentKey.For(IntentFor(contentId))] = wire,
                });

                var response = (await Converse(scenario.Harness, id++, request, _ => NotAvailable())).Response;

                bool legal = mode is "stretch" or "auto"
                    || (mode == "contain" && width >= 320 && height >= 180)
                    || (mode == "cover" && width <= 320 && height <= 180);
                if (legal)
                {
                    response.ContainsKey("result").Should().BeTrue($"{mode} {width}x{height}: {response.ToJsonString()}");
                }
                else
                {
                    response["error"]!["data"]!["code"]!.GetValue<string>().Should().Be("INSERT_INVALID");
                }
            }
        }
    }

    [FfmpegFact]
    public async Task A_frame_index_beyond_the_insert_window_is_refused_and_the_call_answers()
    {
        await using var scenario = new Scenario(budgetSeconds: 60);
        await scenario.StartAsync();
        foreach (long frame in new[] { 1000L, long.MaxValue })
        {
            Guid contentId = Guid.NewGuid();
            JsonObject wire = InsertWire();
            wire["keyframes"]![1]!["frameIndex"] = frame;
            (JsonObject request, _) = InsertRequest(scenario, contentId, new JsonObject
            {
                [InsertIntentKey.For(IntentFor(contentId))] = wire,
            });

            var response = (await Converse(scenario.Harness, 2, request, _ => NotAvailable())).Response;

            ErrorCode(response).Should().Be("INSERT_INVALID");
            response["error"]!["data"]!["field"]!.GetValue<string>()
                .Should().Be($"insertResolutions.{InsertIntentKey.For(IntentFor(contentId))}.keyframes[1].frameIndex");
        }
    }

    [FfmpegFact]
    public async Task A_document_with_more_than_sixteen_insert_intents_is_refused()
    {
        await using var scenario = new Scenario(budgetSeconds: 60);
        await scenario.StartAsync();
        Guid contentId = Guid.NewGuid();
        InsertContentRef content = new(InsertContentRef.ProjectFileKind, ProjectFileId: contentId);
        List<Item> inserts = Enumerable.Range(0, 17)
            .Select(i => (Item)new InsertClip(Guid.NewGuid(), $"insert-{i}", 0, 45, InsertIntent: new InsertIntent("m0", $"r{i}", content)))
            .ToList();
        var request = scenario.Request("many.mp4", frames => Variant(d => d with
        {
            Tracks = [d.Tracks[0] with { Items = [.. d.Tracks[0].Items, .. inserts] }],
        }, frames));

        var response = (await Converse(scenario.Harness, 2, request, _ => NotAvailable())).Response;

        ErrorCode(response).Should().Be("DOCUMENT_INVALID");
    }

    [FfmpegFact]
    public async Task An_insert_intent_inside_a_compound_clip_resolves_from_its_intent_key()
    {
        await using var scenario = new Scenario(budgetSeconds: 120);
        await scenario.StartAsync();
        Guid contentId = Guid.NewGuid();
        string contentClip = RpcFixtures.MakeClip("content-nested.mp4", "320x180", 2, withAudio: false);
        var settings = new EditTimelineSettings(320, 180, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0);
        var baseClip = new MediaClip(Guid.NewGuid(), "base", 0, 45, new AssetRef(AssetRefKind.ProjectFile, FileId, null));
        var insert = new InsertClip(InsertId, "insert", 0, 45, InsertIntent: IntentFor(contentId));
        var inner = new EditSequence(Guid.NewGuid(), "inner",
        [
            new Track(Guid.NewGuid(), TrackKind.Video, "V", null, 64, false, true, false, false, null, [baseClip]),
            new Track(Guid.NewGuid(), TrackKind.Video, "I", null, 64, false, true, false, false, null, [insert]),
        ]);
        var top = new Track(Guid.NewGuid(), TrackKind.Video, "V", null, 64, false, true, false, false, null,
            [new CompoundClip(Guid.NewGuid(), "compound", 0, 45, inner.Id)]);
        var document = new EditTimeline(
            Guid.NewGuid(), ProjectId, "doc", settings, [top], [], null, null, null, [inner]);
        JsonObject request = scenario.Request("nested.mp4", _ => document);
        request["assets"]![$"projectFile:{contentId}"] = new JsonObject
        {
            ["localPath"] = contentClip,
            ["fingerprint"] = "content|1",
            ["probe"] = scenario.Probe.DeepClone(),
        };
        request["insertResolutions"] = new JsonObject
        {
            [InsertIntentKey.For(IntentFor(contentId))] = InsertWire(),
        };

        var response = (await Converse(scenario.Harness, 2, request, _ => NotAvailable())).Response;

        response["error"].Should().BeNull(response.ToJsonString());
    }

    private sealed class GrantKey : IDisposable
    {
        public ECDsa Ecdsa { get; } = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        public byte[] PublicKey => Ecdsa.ExportSubjectPublicKeyInfo();

        public string Sign(byte[] data) =>
            Convert.ToBase64String(Ecdsa.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));

        public void Dispose() => Ecdsa.Dispose();
    }

    private static CensorGrant GrantFor(EditTimeline document, Scenario scenario, DateTimeOffset now, IReadOnlyList<CensorWindow>? windows = null)
    {
        var source = new AssetRef(AssetRefKind.ProjectFile, FileId, null);
        IReadOnlyList<CensorWindow> windowList = windows ?? [new CensorWindow(0, 0, 1)];
        return new CensorGrant(
            CensorGrantEncoding.Version,
            document.Id,
            CensorGrantEncoding.DocumentDigest(document),
            0,
            document.Settings.Width,
            document.Settings.Height,
            windowList,
            CensorGrantEncoding.WindowsDigest(windowList),
            [],
            CensorGrantEncoding.RegionsDigest([]),
            new Dictionary<string, string> { [CensorGrantEncoding.AssetKey(source)] = CensorGrantEncoding.FileDigest(scenario.Clip) },
            TextScreened: false,
            now.AddMinutes(-1),
            now.AddMinutes(5),
            Guid.NewGuid().ToString("N"),
            CensorGrantEncoding.RenderScope);
    }

    private static void SignClearance(JsonObject request, CensorGrant grant, GrantKey key) =>
        request["clearance"] = new JsonObject
        {
            ["kind"] = "grant",
            ["grant"] = JsonSerializer.SerializeToNode(grant, JsonSerializerOptions.Web),
            ["signature"] = key.Sign(CensorGrantEncoding.Encode(grant)),
        };

    [FfmpegFact]
    public async Task A_signed_clearance_grant_renders()
    {
        using var key = new GrantKey();
        await using var scenario = new Scenario(budgetSeconds: 120, grantKey: key.PublicKey);
        await scenario.StartAsync();
        EditTimeline? document = null;
        JsonObject request = scenario.Request("grant.mp4", frames => document = DefaultDocument(frames));
        SignClearance(request, GrantFor(document!, scenario, DateTimeOffset.UtcNow), key);

        var response = (await Converse(scenario.Harness, 2, request, _ => NotAvailable())).Response;

        response["error"].Should().BeNull(response.ToJsonString());
        File.Exists(Path.Combine(scenario.OutputRoot, "grant.mp4")).Should().BeTrue();
    }

    [FfmpegFact]
    public async Task A_tampered_grant_is_refused_by_reason()
    {
        using var key = new GrantKey();
        await using var scenario = new Scenario(budgetSeconds: 120, grantKey: key.PublicKey);
        await scenario.StartAsync();
        EditTimeline? captured = null;
        JsonObject request = scenario.Request("tampered.mp4", frames => captured = DefaultDocument(frames));
        CensorGrant grant = GrantFor(captured!, scenario, DateTimeOffset.UtcNow);
        string signature = key.Sign(CensorGrantEncoding.Encode(grant));
        CensorGrant tampered = grant with
        {
            Windows = [new CensorWindow(0, 0.5, 1.5)],
        };
        request["clearance"] = new JsonObject
        {
            ["kind"] = "grant",
            ["grant"] = JsonSerializer.SerializeToNode(tampered, JsonSerializerOptions.Web),
            ["signature"] = signature,
        };

        var response = (await Converse(scenario.Harness, 2, request, _ => NotAvailable())).Response;

        ErrorCode(response).Should().Be("CLEARANCE_GRANT_INVALID");
        response["error"]!["data"]!["reason"]!.GetValue<string>().Should().Be("signature");
    }

    [FfmpegFact]
    public async Task An_expired_grant_is_refused()
    {
        using var key = new GrantKey();
        await using var scenario = new Scenario(budgetSeconds: 120, grantKey: key.PublicKey);
        await scenario.StartAsync();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        EditTimeline? captured = null;
        JsonObject request = scenario.Request("expired.mp4", frames => captured = DefaultDocument(frames));
        CensorGrant grant = GrantFor(captured!, scenario, now) with
        {
            NotBefore = now.AddMinutes(-10),
            ExpiresAt = now.AddMinutes(-1),
        };
        SignClearance(request, grant, key);

        var response = (await Converse(scenario.Harness, 2, request, _ => NotAvailable())).Response;

        ErrorCode(response).Should().Be("CLEARANCE_GRANT_INVALID");
        response["error"]!["data"]!["reason"]!.GetValue<string>().Should().Be("expired");
    }

    [FfmpegFact]
    public async Task A_grant_without_a_pinned_key_is_refused()
    {
        using var key = new GrantKey();
        await using var scenario = new Scenario(budgetSeconds: 60);
        await scenario.StartAsync();
        EditTimeline? document = null;
        JsonObject request = scenario.Request("nokey.mp4", frames => document = DefaultDocument(frames));
        SignClearance(request, GrantFor(document!, scenario, DateTimeOffset.UtcNow), key);

        var response = (await Converse(scenario.Harness, 2, request, _ => NotAvailable())).Response;

        ErrorCode(response).Should().Be("CLEARANCE_GRANT_KEY_UNAVAILABLE");
    }

    [FfmpegFact]
    public async Task An_unsigned_run_timeline_is_refused_by_name()
    {
        await using var scenario = new Scenario(budgetSeconds: 60);
        await scenario.StartAsync();
        JsonObject request = scenario.Request("unsigned.mp4");
        request["clearance"] = new JsonObject { ["kind"] = "run" };

        var response = (await Converse(scenario.Harness, 2, request, _ => NotAvailable())).Response;

        ErrorCode(response).Should().Be("CLEARANCE_GRANT_REQUIRED");
    }

    [FfmpegFact]
    public async Task A_mesh_frame_index_beyond_the_insert_window_is_refused_by_field()
    {
        await using var scenario = new Scenario(budgetSeconds: 60);
        await scenario.StartAsync();
        Guid contentId = Guid.NewGuid();
        JsonObject wire = InsertWire();
        wire["mesh"] = new JsonObject
        {
            ["rows"] = 1,
            ["cols"] = 1,
            ["keyframes"] = new JsonArray(new JsonObject
            {
                ["frameIndex"] = 1000,
                ["points"] = new JsonArray(
                    new JsonArray(0.0, 0.0), new JsonArray(0.0, 0.0),
                    new JsonArray(0.0, 0.0), new JsonArray(0.0, 0.0)),
            }),
        };
        (JsonObject request, _) = InsertRequest(scenario, contentId, new JsonObject
        {
            [InsertIntentKey.For(IntentFor(contentId))] = wire,
        });

        var response = (await Converse(scenario.Harness, 2, request, _ => NotAvailable())).Response;

        ErrorCode(response).Should().Be("INSERT_INVALID");
        response["error"]!["data"]!["field"]!.GetValue<string>()
            .Should().Be($"insertResolutions.{InsertIntentKey.For(IntentFor(contentId))}.mesh.keyframes[0].frameIndex");
    }

    [FfmpegFact]
    public async Task A_non_object_insert_resolutions_is_refused_by_field()
    {
        await using var scenario = new Scenario(budgetSeconds: 60);
        await scenario.StartAsync();
        JsonObject request = scenario.Request("object.mp4");
        request["insertResolutions"] = "not an object";

        var response = (await Converse(scenario.Harness, 2, request, _ => NotAvailable())).Response;

        ErrorCode(response).Should().Be("INSERT_INVALID");
        response["error"]!["data"]!["field"]!.GetValue<string>().Should().Be("insertResolutions");
    }

    [FfmpegFact]
    public async Task Seventeen_non_overlapping_inserts_are_refused_by_the_document()
    {
        await using var scenario = new Scenario(budgetSeconds: 60);
        await scenario.StartAsync();
        Guid contentId = Guid.NewGuid();
        InsertContentRef content = new(InsertContentRef.ProjectFileKind, ProjectFileId: contentId);
        List<Track> tracks = Enumerable.Range(0, 17)
            .Select(i => new Track(
                Guid.NewGuid(), TrackKind.Video, $"V{i}", null, 64, false, true, false, false, null,
                [new InsertClip(Guid.NewGuid(), $"insert-{i}", 0, 45, InsertIntent: new InsertIntent("m0", $"r{i}", content))]))
            .ToList();
        JsonObject request = scenario.Request("many.mp4", frames => DefaultDocument(frames) with { Tracks = tracks }, frames: 45);

        var response = (await Converse(scenario.Harness, 2, request, _ => NotAvailable())).Response;

        ErrorCode(response).Should().Be("DOCUMENT_INVALID");
    }

    [FfmpegFact]
    public async Task An_eager_map_over_the_payload_cap_is_refused()
    {
        await using var scenario = new Scenario(budgetSeconds: 120);
        await scenario.StartAsync();
        Guid contentId = Guid.NewGuid();
        JsonObject wire = InsertWire();
        var frames = new JsonArray();
        for (int i = 0; i < 60_000; i++)
        {
            frames.Add(new JsonObject
            {
                ["frameIndex"] = i,
                ["x0"] = 80.0,
                ["y0"] = 45.0,
                ["x1"] = 240.0,
                ["y1"] = 45.0,
                ["x2"] = 80.0,
                ["y2"] = 135.0,
                ["x3"] = 240.0,
                ["y3"] = 135.0,
            });
        }

        wire["keyframes"] = frames;
        (JsonObject request, _) = InsertRequest(scenario, contentId, new JsonObject
        {
            [InsertIntentKey.For(IntentFor(contentId))] = wire,
        });

        var response = (await Converse(scenario.Harness, 2, request, _ => NotAvailable())).Response;

        ErrorCode(response).Should().Be("INSERT_INVALID");
        response["error"]!["data"]!["field"]!.GetValue<string>().Should().Be("insertResolutions");
    }

    [FfmpegFact]
    public async Task A_callback_answer_over_the_payload_cap_is_refused()
    {
        await using var scenario = new Scenario(budgetSeconds: 120);
        await scenario.StartAsync();
        Guid contentId = Guid.NewGuid();
        (JsonObject request, _) = InsertRequest(scenario, contentId, resolutions: null);
        JsonObject wire = InsertWire();
        var frames = new JsonArray();
        for (int i = 0; i < 60_000; i++)
        {
            frames.Add(new JsonObject
            {
                ["frameIndex"] = i,
                ["x0"] = 80.0,
                ["y0"] = 45.0,
                ["x1"] = 240.0,
                ["y1"] = 45.0,
                ["x2"] = 80.0,
                ["y2"] = 135.0,
                ["x3"] = 240.0,
                ["y3"] = 135.0,
            });
        }

        wire["keyframes"] = frames;

        var response = (await Converse(scenario.Harness, 2, request, message =>
            message["method"]!.GetValue<string>() == "insert.resolve" ? wire : NotAvailable())).Response;

        ErrorCode(response).Should().Be("INSERT_INVALID");
        response["error"]!["data"]!["field"]!.GetValue<string>().Should().Be("insert.resolve");
    }

    [Fact]
    public void The_grant_key_loader_accepts_a_P256_spki_and_refuses_anything_else()
    {
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        byte[] spki = key.ExportSubjectPublicKeyInfo();

        EngineMethods.ParseGrantKey(Convert.ToBase64String(spki)).Should().Equal(spki);
        EngineMethods.ParseGrantKey(null).Should().BeNull();

        Action bad = () => EngineMethods.ParseGrantKey(Convert.ToBase64String(new byte[32]));
        bad.Should().Throw<RpcException>();

        using ECDsa p384 = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        Action wrongCurve = () => EngineMethods.ParseGrantKey(Convert.ToBase64String(p384.ExportSubjectPublicKeyInfo()));
        wrongCurve.Should().Throw<RpcException>();
    }

    [FfmpegFact]
    public async Task A_grant_missing_a_field_is_refused_as_format()
    {
        using var key = new GrantKey();
        await using var scenario = new Scenario(budgetSeconds: 120, grantKey: key.PublicKey);
        await scenario.StartAsync();
        EditTimeline? document = null;
        JsonObject request = scenario.Request("format.mp4", frames => document = DefaultDocument(frames));
        CensorGrant valid = GrantFor(document!, scenario, DateTimeOffset.UtcNow);
        JsonObject grantNode = JsonSerializer.SerializeToNode(valid, JsonSerializerOptions.Web)!.AsObject();
        grantNode.Remove("windows");
        request["clearance"] = new JsonObject
        {
            ["kind"] = "grant",
            ["grant"] = grantNode,
            ["signature"] = key.Sign(CensorGrantEncoding.Encode(valid)),
        };

        var response = (await Converse(scenario.Harness, 2, request, _ => NotAvailable())).Response;

        ErrorCode(response).Should().Be("CLEARANCE_GRANT_INVALID");
        response["error"]!["data"]!["reason"]!.GetValue<string>().Should().Be("format");
    }

    [FfmpegFact]
    public async Task An_uncensored_run_timeline_renders_with_an_empty_grant()
    {
        using var key = new GrantKey();
        await using var scenario = new Scenario(budgetSeconds: 120, grantKey: key.PublicKey);
        await scenario.StartAsync();
        EditTimeline? document = null;
        JsonObject request = scenario.Request("uncensored.mp4", frames => document = DefaultDocument(frames));
        SignClearance(request, GrantFor(document!, scenario, DateTimeOffset.UtcNow, windows: []), key);

        var response = (await Converse(scenario.Harness, 2, request, _ => NotAvailable())).Response;

        response["error"].Should().BeNull(response.ToJsonString());
        File.Exists(Path.Combine(scenario.OutputRoot, "uncensored.mp4")).Should().BeTrue();
    }

    [FfmpegFact]
    public async Task A_grant_with_a_null_region_style_is_refused_as_format()
    {
        using var key = new GrantKey();
        await using var scenario = new Scenario(budgetSeconds: 120, grantKey: key.PublicKey);
        await scenario.StartAsync();
        EditTimeline? document = null;
        JsonObject request = scenario.Request("style.mp4", frames => document = DefaultDocument(frames));
        CensorGrant valid = GrantFor(document!, scenario, DateTimeOffset.UtcNow);
        JsonObject grantNode = JsonSerializer.SerializeToNode(valid, JsonSerializerOptions.Web)!.AsObject();
        grantNode["regions"] = new JsonArray(new JsonObject
        {
            ["sourceIndex"] = 0,
            ["startSec"] = 0.2,
            ["endSec"] = 0.9,
            ["style"] = null,
            ["padding"] = 0.1,
            ["fpsNum"] = 30,
            ["fpsDen"] = 1,
            ["boxes"] = new JsonArray(),
        });
        request["clearance"] = new JsonObject
        {
            ["kind"] = "grant",
            ["grant"] = grantNode,
            ["signature"] = key.Sign(CensorGrantEncoding.Encode(valid)),
        };

        var response = (await Converse(scenario.Harness, 2, request, _ => NotAvailable())).Response;

        ErrorCode(response).Should().Be("CLEARANCE_GRANT_INVALID");
        response["error"]!["data"]!["reason"]!.GetValue<string>().Should().Be("format");
    }
}
