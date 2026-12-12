using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipelines;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Moderation;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>The process client's protocol, through the transportFactory seam: no binary is spawned.</summary>
public sealed class EngineProcessClientTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "engine-client-" + Guid.NewGuid().ToString("N"));

    public EngineProcessClientTests() => Directory.CreateDirectory(root);

    public void Dispose()
    {
        try { Directory.Delete(root, recursive: true); } catch (IOException) { }
    }

    private static ProcessEngineClient Client(Func<CancellationToken, Task<IEngineTransport>> factory) =>
        new(new EngineProcessOptions(), new VideoEditingOptions { ScratchPath = Path.GetTempPath(), FfmpegPath = "/usr/bin/ffmpeg", FfprobePath = "/usr/bin/ffprobe" },
            NullLogger<ProcessEngineClient>.Instance, factory);

    private static TimelineRenderEnvironment RenderEnvironment(IRegionCache cache, Guid projectId, Func<string, int, Task>? progress = null) =>
        new(Mock.Of<IVideoToolRunner>(), Path.GetTempPath(), "/tmp/font.ttf", TimeSpan.FromSeconds(30), 1, cache, projectId)
        {
            Progress = progress,
        };

    private static TimelineRenderStepConfig Config(Guid timeline) => new(timeline, Preset: TimelineRenderPreset.Master, OutputFileName: "film.mp4");

    private static string Key(AssetRef reference) => reference.Kind == AssetRefKind.ProjectFile ? $"projectFile:{reference.ProjectFileId:D}" : $"stepResult:{reference.StepResultId:D}";

    [Fact]
    public async Task The_render_request_carries_the_stored_clearance_assets_and_revision_and_answers_its_callbacks()
    {
        Guid projectId = Guid.NewGuid();
        Guid timelineId = Guid.NewGuid();
        Guid fileId = Guid.NewGuid();
        string scratch = Path.Combine(Path.GetTempPath(), "not-used");
        var requests = new List<JsonObject>();
        string? withdraw = null;
        FakeTransport? transport = null;
        int progressPercent = -1;
        var cache = new Mock<IRegionCache>();
        cache.Setup(c => c.TryFetchAsync(projectId, "hash", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid _, string _, string destination, CancellationToken _) => { File.WriteAllText(destination, "x"); return true; });

        transport = new FakeTransport(async (request, write) =>
        {
            requests.Add(request);
            string method = request["method"]!.GetValue<string>();
            if (method == "initialize")
            {
                withdraw = request["params"]!["scratchRoot"]!.GetValue<string>();
                await write(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = request["id"]!.DeepClone(), ["result"] = new JsonObject() });
                return;
            }

            await write(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "$/progress", ["params"] = new JsonObject { ["stage"] = "Rendering", ["percent"] = 42 } });
            await write(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = request["id"]!.DeepClone(),
                ["error"] = new JsonObject
                {
                    ["code"] = -32000,
                    ["message"] = "boom",
                    ["data"] = new JsonObject { ["code"] = "RENDER_FAILED" }
                }
            });
        });

        await using ProcessEngineClient client = Client(_ => Task.FromResult<IEngineTransport>(transport));
        var assets = new Dictionary<AssetRef, LocalAsset> { [new AssetRef(AssetRefKind.ProjectFile, fileId, null)] = new LocalAsset("/tmp/a.mp4", "fp", null) };
        Func<Task> act = () => client.RenderAsync(new EditTimeline(2, timelineId, projectId, "My cut", new EditTimelineSettings(1920, 1080, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0), [], []),
            Config(timelineId), assets, Path.Combine(Path.GetTempPath(), "out.mp4"),
            RenderEnvironment(cache.Object, projectId, (_, percent) => { progressPercent = percent; return Task.CompletedTask; }), null, 8000, default);

        await act.Should().ThrowAsync<TimelineRenderException>();
        JsonObject render = requests.Single(r => r["method"]!.GetValue<string>() == "render.timeline");
        render["params"]!["revision"]!.GetValue<int>().Should().Be(0);
        render["params"]!["clearance"]!["kind"]!.GetValue<string>().Should().Be("stored");
        render["params"]!["assets"]!.AsObject().Select(p => p.Key).Should().Contain(Key(new AssetRef(AssetRefKind.ProjectFile, fileId, null)));
        progressPercent.Should().Be(42);
    }

    [Fact]
    public async Task A_dead_transport_is_discarded_and_the_next_render_starts_a_new_one()
    {
        int started = 0;
        FakeTransport NewFake()
        {
            var created = new FakeTransport(async (request, write) =>
            {
                if (request["method"]!.GetValue<string>() == "initialize")
                {
                    await write(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = request["id"]!.DeepClone(), ["result"] = new JsonObject() });
                }
            })
            { DieOnRender = true };
            return created;
        }
        await using ProcessEngineClient client = Client(_ => { started++; return Task.FromResult<IEngineTransport>(NewFake()); });

        await client.Invoking(c => c.RenderAsync(new EditTimeline(2, Guid.NewGuid(), Guid.NewGuid(), "x", new EditTimelineSettings(320, 180, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0), [], []),
            Config(Guid.NewGuid()), new Dictionary<AssetRef, LocalAsset>(), Path.Combine(Path.GetTempPath(), "o.mp4"),
            RenderEnvironment(NullRegionCache.Instance, Guid.NewGuid()), null, 8000, default)).Should().ThrowAsync<TimelineRenderException>();
        await client.Invoking(c => c.RenderAsync(new EditTimeline(2, Guid.NewGuid(), Guid.NewGuid(), "x", new EditTimelineSettings(320, 180, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0), [], []),
            Config(Guid.NewGuid()), new Dictionary<AssetRef, LocalAsset>(), Path.Combine(Path.GetTempPath(), "o.mp4"),
            RenderEnvironment(NullRegionCache.Instance, Guid.NewGuid()), null, 8000, default)).Should().ThrowAsync<TimelineRenderException>();

        started.Should().Be(2);
    }

    [Fact]
    public async Task Caller_cancellation_is_propagated()
    {
        var fake = new FakeTransport(async (request, write) =>
        {
            if (request["method"]!.GetValue<string>() == "initialize")
            {
                await write(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = request["id"]!.DeepClone(), ["result"] = new JsonObject() });
            }
        });
        fake.HangOnRender = true;
        await using ProcessEngineClient client = Client(_ => Task.FromResult<IEngineTransport>(fake));
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

        await client.Invoking(c => c.RenderAsync(new EditTimeline(2, Guid.NewGuid(), Guid.NewGuid(), "x", new EditTimelineSettings(320, 180, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0), [], []),
            Config(Guid.NewGuid()), new Dictionary<AssetRef, LocalAsset>(), Path.Combine(Path.GetTempPath(), "o.mp4"),
            RenderEnvironment(NullRegionCache.Instance, Guid.NewGuid()), null, 8000, cts.Token)).Should().ThrowAsync<OperationCanceledException>();
    }


    [Fact]
    public async Task A_refused_initialize_disposes_the_child()
    {
        var fake = new FakeTransport(async (request, write) =>
            await write(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = request["id"]!.DeepClone(), ["error"] = new JsonObject { ["code"] = -32000, ["message"] = "bad", ["data"] = new JsonObject { ["code"] = "SCRATCH_ROOT_UNTRUSTED" } } }));
        await using ProcessEngineClient client = Client(_ => Task.FromResult<IEngineTransport>(fake));

        await client.Invoking(c => c.RenderAsync(new EditTimeline(2, Guid.NewGuid(), Guid.NewGuid(), "x", new EditTimelineSettings(320, 180, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0), [], []),
            Config(Guid.NewGuid()), new Dictionary<AssetRef, LocalAsset>(), Path.Combine(Path.GetTempPath(), "o.mp4"),
            RenderEnvironment(NullRegionCache.Instance, Guid.NewGuid()), null, 8000, default)).Should().ThrowAsync<TimelineRenderException>();
        fake.Disposed.Should().BeTrue();
    }

    [Fact]
    public async Task An_insert_intent_code_maps_to_InsertIntentException()
    {
        var fake = new FakeTransport(async (request, write) =>
        {
            if (request["method"]!.GetValue<string>() == "initialize") { await write(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = request["id"]!.DeepClone(), ["result"] = new JsonObject() }); return; }
            await write(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = request["id"]!.DeepClone(), ["error"] = new JsonObject { ["code"] = -32000, ["message"] = "gone", ["data"] = new JsonObject { ["code"] = "insert_intent_region_gone" } } });
        });
        await using ProcessEngineClient client = Client(_ => Task.FromResult<IEngineTransport>(fake));

        InsertIntentException error = (await client.Invoking(c => c.RenderAsync(new EditTimeline(2, Guid.NewGuid(), Guid.NewGuid(), "x", new EditTimelineSettings(320, 180, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0), [], []),
            Config(Guid.NewGuid()), new Dictionary<AssetRef, LocalAsset>(), Path.Combine(Path.GetTempPath(), "o.mp4"),
            RenderEnvironment(NullRegionCache.Instance, Guid.NewGuid()), null, 8000, default)).Should().ThrowAsync<InsertIntentException>()).Which;
        error.Code.Should().Be("insert_intent_region_gone");
    }

    [Fact]
    public async Task A_step_result_LUT_maps_to_RenderLutException_with_the_step_result_id()
    {
        Guid stepResultId = Guid.NewGuid();
        var fake = new FakeTransport(async (request, write) =>
        {
            if (request["method"]!.GetValue<string>() == "initialize") { await write(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = request["id"]!.DeepClone(), ["result"] = new JsonObject() }); return; }
            await write(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = request["id"]!.DeepClone(), ["error"] = new JsonObject { ["code"] = -32000, ["message"] = "bad lut", ["data"] = new JsonObject { ["code"] = "LUT_INVALID", ["reason"] = "LUT_FILE_LENGTH", ["stepResultId"] = stepResultId.ToString("D") } } });
        });
        await using ProcessEngineClient client = Client(_ => Task.FromResult<IEngineTransport>(fake));

        RenderLutException error = (await client.Invoking(c => c.RenderAsync(new EditTimeline(2, Guid.NewGuid(), Guid.NewGuid(), "x", new EditTimelineSettings(320, 180, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0), [], []),
            Config(Guid.NewGuid()), new Dictionary<AssetRef, LocalAsset>(), Path.Combine(Path.GetTempPath(), "o.mp4"),
            RenderEnvironment(NullRegionCache.Instance, Guid.NewGuid()), null, 8000, default)).Should().ThrowAsync<RenderLutException>()).Which;
        error.File.StepResultId.Should().Be(stepResultId);
        error.Reason.Code.Should().Be("LUT_FILE_LENGTH");
    }

    [Fact]
    public async Task The_child_environment_is_scrubbed()
    {
        if (OperatingSystem.IsWindows()) return;
        string envFile = Path.Combine(root, "child.env");
        string script = Path.Combine(root, "dump.sh");
        File.WriteAllText(script, "#!/bin/sh\nenv > " + envFile + "\nsleep 2\n");
        File.SetUnixFileMode(script, (UnixFileMode)0x1C0);
        Environment.SetEnvironmentVariable("ENGINE_GRANT_PRIVATE_KEY", "parent-secret");
        Environment.SetEnvironmentVariable("ENGINE_GRANT_PUBLIC_KEY", "public-key");
        try
        {
            IEngineTransport transport = await EngineProcessTransport.StartAsync(
                new EngineProcessOptions { Path = script }, new VideoEditingOptions(), NullLogger.Instance, default);
            await using (transport)
            {
                string text = string.Empty;
                for (int i = 0; i < 100; i++)
                {
                    if (File.Exists(envFile))
                    {
                        text = File.ReadAllText(envFile);
                        if (text.Contains("PATH=")) break;
                    }

                    await Task.Delay(50);
                }
                text.Should().NotContain("parent-secret");
                text.Should().Contain("public-key");
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("ENGINE_GRANT_PRIVATE_KEY", null);
            Environment.SetEnvironmentVariable("ENGINE_GRANT_PUBLIC_KEY", null);
        }
    }


    [Fact]
    public async Task The_client_answers_the_engine_callbacks_and_reads_a_successful_result()
    {
        Guid projectId = Guid.NewGuid();
        Guid timelineId = Guid.NewGuid();
        Guid fileId = Guid.NewGuid();
        Guid stepResultId = Guid.NewGuid();
        bool stored = false;
        string? scratch = null;
        string outputPath = Path.Combine(Path.GetTempPath(), "accepted.mp4");
        FakeTransport? fake = null;
        var cache = new Mock<IRegionCache>();
        cache.Setup(c => c.TryFetchAsync(projectId, "hash", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid _, string _, string destination, CancellationToken _) => { File.WriteAllText(destination, "x"); return true; });
        cache.Setup(c => c.StoreAsync(projectId, "hash", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback(() => stored = true).Returns(Task.CompletedTask);
        var gate = new Mock<IContentModerationGate>();
        gate.Setup(g => g.ModerateAsync(It.IsAny<ModerationInput>(), It.IsAny<ModerationAttribution>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ModerationDecision(ModerationAction.Allow, true, false, null, string.Empty, string.Empty));

        fake = new FakeTransport(async (request, write) =>
        {
            string method = request["method"]!.GetValue<string>();
            if (method == "initialize")
            {
                scratch = request["params"]!["scratchRoot"]!.GetValue<string>();
                await write(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = request["id"]!.DeepClone(), ["result"] = new JsonObject() });
                return;
            }

            JsonObject fetch = await fake!.AskAsync(900, "cache.fetch", new JsonObject
            {
                ["projectId"] = projectId.ToString("D"),
                ["recipeHash"] = "hash",
                ["destinationPath"] = Path.Combine(scratch!, "region-1.mp4")
            }, write);
            fetch["result"]!["hit"]!.GetValue<bool>().Should().BeTrue();
            JsonObject store = await fake.AskAsync(901, "cache.store", new JsonObject
            {
                ["projectId"] = projectId.ToString("D"),
                ["recipeHash"] = "hash",
                ["localPath"] = Path.Combine(scratch!, "region-1.mp4")
            }, write);
            store["result"].Should().BeNull();
            JsonObject screen = await fake.AskAsync(902, "text.screen", new JsonObject { ["text"] = "hello" }, write);
            screen["result"]!["action"]!.GetValue<string>().Should().Be("allow");
            JsonObject insert = await fake.AskAsync(903, "insert.resolve", new JsonObject { ["intentKey"] = "k" }, write);
            insert["error"]!["data"]!["code"]!.GetValue<string>().Should().Be("not_available");

            var result = new TimelineRenderResult(
                outputPath,
                new ResolvedRenderTarget(320, 180, new Rational(30, 1), 48000, true, "libx264", "medium", 23, 128, "mp4", TimelineRenderPreset.Master),
                new RenderPlan(0, 90, [], [], []), [], null, false, [], null, null, null, "film");
            await write(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = request["id"]!.DeepClone(), ["result"] = new JsonObject { ["timelineResult"] = JsonSerializer.SerializeToNode(result, JsonSerializerOptions.Web) } });
        });

        await using ProcessEngineClient client = Client(_ => Task.FromResult<IEngineTransport>(fake));
        var assets = new Dictionary<AssetRef, LocalAsset>
        {
            [new AssetRef(AssetRefKind.ProjectFile, fileId, null)] = new LocalAsset("/tmp/a.mp4", "fp", null),
            [new AssetRef(AssetRefKind.StepResult, null, stepResultId)] = new LocalAsset("/tmp/lut.cube", "fp", null),
        };
        TimelineRenderEnvironment environment = RenderEnvironment(cache.Object, projectId) with
        {
            Moderation = new ModerationAttribution(Guid.Empty, projectId, null, null, null, ModerationSurface.GeneratedText, ModerationContentKind.Text),
        };

        TimelineRenderResult returned = await client.RenderAsync(
            new EditTimeline(2, timelineId, projectId, "My cut", new EditTimelineSettings(320, 180, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0), [], []),
            Config(timelineId), assets, outputPath, environment, gate.Object, 8000, default);

        returned.OutputPath.Should().Be(outputPath);
        returned.FilmFingerprint.Should().Be("film");
        stored.Should().BeTrue();
    }

    private sealed class FakeTransport(Func<JsonObject, Func<JsonObject, Task>, Task> handler) : IEngineTransport
    {
        private readonly Pipe toEngine = new();
        private readonly Pipe toHost = new();
        private bool started;
        private readonly Dictionary<int, TaskCompletionSource<JsonObject>> pending = [];

        public bool Disposed { get; private set; }

        public async Task<JsonObject> AskAsync(int id, string method, JsonObject parameters, Func<JsonObject, Task> write)
        {
            var answer = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
            pending[id] = answer;
            await write(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = parameters });
            return await answer.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }

        public bool DieOnRender { get; set; }
        public bool HangOnRender { get; set; }

        public Stream Input { get { EnsureStarted(); return toEngine.Writer.AsStream(); } }
        public Stream Output { get { EnsureStarted(); return toHost.Reader.AsStream(); } }

        private Func<JsonObject, Task> Write => body => WriteFrame(body);

        public async Task<JsonObject?> ReadAsync()
        {
            EnsureStarted();
            while (true)
            {
                JsonObject frame = await ReadFrame(toEngine.Reader.AsStream());
                if (frame["id"] is not null)
                {
                    return frame;
                }
            }
        }

        private void EnsureStarted()
        {
            if (started) return;
            started = true;
            _ = Task.Run(async () =>
            {
                while (true)
                {
                    JsonObject request;
                    try { request = await ReadFrame(toEngine.Reader.AsStream()); }
                    catch (EndOfStreamException) { return; }
                    if (request["method"] is null && request["id"] is { } answerId && pending.Remove(answerId.GetValue<int>(), out TaskCompletionSource<JsonObject>? waiter))
                    {
                        waiter.SetResult(request);
                        continue;
                    }

                    if (DieOnRender && request["method"]?.GetValue<string>() == "render.timeline") { toHost.Writer.Complete(); return; }
                    if (HangOnRender && request["method"]?.GetValue<string>() == "render.timeline") { await Task.Delay(Timeout.Infinite); }
                    _ = Task.Run(() => handler(request, Write));
                }
            });
        }

        private async Task WriteFrame(JsonObject body)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(body.ToJsonString());
            await toHost.Writer.WriteAsync(Encoding.ASCII.GetBytes($"Content-Length: {bytes.Length}\r\n\r\n"));
            await toHost.Writer.WriteAsync(bytes);
            await toHost.Writer.FlushAsync();
        }

        private static async Task<JsonObject> ReadFrame(Stream stream)
        {
            int length = 0;
            while (true)
            {
                string line = await ReadLine(stream);
                if (line.Length == 0) break;
                if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) length = int.Parse(line["Content-Length:".Length..].Trim());
            }

            byte[] body = new byte[length];
            int read = 0;
            while (read < length)
            {
                int n = await stream.ReadAsync(body.AsMemory(read, length - read));
                if (n == 0) throw new EndOfStreamException();
                read += n;
            }

            return JsonNode.Parse(body)!.AsObject();
        }

        private static async Task<string> ReadLine(Stream stream)
        {
            var builder = new StringBuilder();
            byte[] one = new byte[1];
            while (true)
            {
                int n = await stream.ReadAsync(one);
                if (n == 0) throw new EndOfStreamException();
                if (one[0] == (byte)'\n') return builder.ToString().TrimEnd('\r');
                builder.Append((char)one[0]);
            }
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            toEngine.Writer.Complete();
            toHost.Writer.Complete();
            return ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task A_LUT_failure_maps_to_RenderLutException_with_the_file_id_and_reason()
    {
        Guid fileId = Guid.NewGuid();
        var fake = new FakeTransport(async (request, write) =>
        {
            if (request["method"]!.GetValue<string>() == "initialize")
            {
                await write(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = request["id"]!.DeepClone(), ["result"] = new JsonObject() });
                return;
            }

            await write(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = request["id"]!.DeepClone(),
                ["error"] = new JsonObject
                {
                    ["code"] = -32000,
                    ["message"] = "the LUT length is wrong",
                    ["data"] = new JsonObject
                    {
                        ["code"] = "LUT_INVALID",
                        ["reason"] = "LUT_FILE_LENGTH",
                        ["fileId"] = fileId.ToString("D"),
                        ["expected"] = 34,
                        ["found"] = 12,
                    }
                }
            });
        });
        await using ProcessEngineClient client = Client(_ => Task.FromResult<IEngineTransport>(fake));
        var assets = new Dictionary<AssetRef, LocalAsset> { [new AssetRef(AssetRefKind.ProjectFile, fileId, null)] = new LocalAsset("/tmp/a.cube", "fp", null) };

        Func<Task> act = () => client.RenderAsync(new EditTimeline(2, Guid.NewGuid(), Guid.NewGuid(), "x", new EditTimelineSettings(320, 180, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0), [], []),
            Config(Guid.NewGuid()), assets, Path.Combine(Path.GetTempPath(), "o.mp4"),
            RenderEnvironment(NullRegionCache.Instance, Guid.NewGuid()), null, 8000, default);

        RenderLutException error = (await act.Should().ThrowAsync<RenderLutException>()).Which;
        error.File.ProjectFileId.Should().Be(fileId);
        error.Reason.Code.Should().Be("LUT_FILE_LENGTH");
        error.Reason.Expected.Should().Be(34);
        error.Reason.Found.Should().Be(12);
    }
}
