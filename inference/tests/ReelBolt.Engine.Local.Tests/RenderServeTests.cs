using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using ReelBolt.Engine.Host.Local;
using ReelBolt.Engine.Local;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using Xunit;

namespace ReelBolt.Engine.Local.Tests;

public sealed class RenderServeTests
{
    private const string UiCookieName = "reelbolt_engine_token";
    private static readonly Guid Analysis = Guid.Parse("3c1f0a52-9d4e-4b7a-8e21-6a5b4c3d2e10");
    private static readonly Guid ClipId = Guid.Parse("aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeee01");

    [ToolFact("ffmpeg", "ffprobe")]
    public async Task Post_render_answers_202_polls_passed_and_content_matches_a_direct_render()
    {
        await using var scenario = await Scenario.StartAsync(withSource: true, withMasks: true);
        var render = scenario.PublicRender(scenario.TimelineId);

        // Given a masked timeline posted for render
        var posted = await scenario.Bearer.PostAsJsonAsync(render, new { preset = "Master", outputFileName = "film.mp4" });

        // Then it is accepted and reaches Passed with an output file
        posted.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var accepted = await BodyAsync(posted);
        var executionId = accepted.GetProperty("executionId").GetString()!;
        var view = await scenario.PollAsync(scenario.TimelineId, executionId);
        view.GetProperty("status").GetString().Should().Be("Passed");
        view.GetProperty("hasOutput").GetBoolean().Should().BeTrue();
        var outputFileId = view.GetProperty("outputFileId").GetString()!;

        // When the output is downloaded by the normal file content route
        var content = await scenario.Bearer.GetByteArrayAsync(
            $"/api/public/v1/projects/{scenario.ProjectId}/files/{outputFileId}/content");

        // Then it equals a direct render of the same document
        var config = new TimelineRenderStepConfig(
            scenario.TimelineId, Revision: 1, Preset: TimelineRenderPreset.Master, OutputFileName: "direct.mp4");
        var direct = await scenario.Renderer().RenderAsync(
            scenario.ProjectId, scenario.TimelineId, config, null, CancellationToken.None);
        content.Should().Equal(await File.ReadAllBytesAsync(direct.OutputPath));

        // And an output link is named as unavailable locally
        var link = await scenario.Bearer.PostAsync(
            $"/api/public/v1/projects/{scenario.ProjectId}/timelines/{scenario.TimelineId}/renders/{executionId}/output/link", null);
        link.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await BodyAsync(link)).GetProperty("error").GetProperty("code").GetString().Should().Be(ApiResults.NotAvailableLocally);
    }

    [ToolFact("ffmpeg", "ffprobe")]
    public async Task A_second_render_never_overwrites_the_first_and_gets_a_suffix()
    {
        await using var scenario = await Scenario.StartAsync(withSource: true, withMasks: true);
        var render = scenario.PublicRender(scenario.TimelineId);

        // Given two renders of the same timeline to the same name
        var first = await scenario.QueueAndPollAsync(render, new { preset = "Master", outputFileName = "film.mp4" });
        var second = await scenario.QueueAndPollAsync(render, new { preset = "Master", outputFileName = "film.mp4" });

        // Then both passed and the second file has the collision suffix
        first.GetProperty("status").GetString().Should().Be("Passed");
        second.GetProperty("status").GetString().Should().Be("Passed");
        var files = scenario.Store.ListFiles(scenario.ProjectId).Select(file => file.RelPath).ToList();
        files.Should().Contain("renders/film.mp4").And.Contain("renders/film (2).mp4");
    }

    [ToolFact("ffmpeg", "ffprobe")]
    public async Task A_tampered_mask_is_400_invalid_document_and_queues_nothing()
    {
        await using var scenario = await Scenario.StartAsync(withSource: true, withMasks: true);
        File.WriteAllText(scenario.MaskPath("g1"), "tampered after save");

        // When the timeline is posted for render
        var posted = await scenario.Bearer.PostAsJsonAsync(
            scenario.PublicRender(scenario.TimelineId), new { preset = "Master", outputFileName = "film.mp4" });

        // Then the preflight refuses and no row is queued
        posted.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var error = (await BodyAsync(posted)).GetProperty("error");
        error.GetProperty("code").GetString().Should().Be("invalid_document");
        error.GetProperty("violations").EnumerateArray()
            .Select(v => v.GetProperty("message").GetString()!)
            .Should().Contain(message => message.Contains(LocalErrorCodes.SegmentationMaskUnverified, StringComparison.Ordinal));
        new RenderJobStore(scenario.Store).List(scenario.ProjectId, scenario.TimelineId).Should().BeEmpty();
    }

    [ToolFact("ffmpeg", "ffprobe")]
    public async Task A_mask_tampered_after_the_job_was_queued_fails_the_row_with_the_unverified_code()
    {
        await using var scenario = await Scenario.StartAsync(withSource: true, withMasks: true);

        // Given a job queued while its mask was still valid
        var config = new TimelineRenderStepConfig(
            scenario.TimelineId, Revision: 1, Preset: TimelineRenderPreset.Master, OutputFileName: "film.mp4");
        var jobs = new RenderJobStore(scenario.Store);
        var job = jobs.Enqueue(
            scenario.ProjectId, scenario.TimelineId, 1,
            JsonSerializer.Serialize(config, LocalRenderWorker.ConfigJsonOptions), "film.mp4", DateTimeOffset.UtcNow);

        // And the mask is tampered before the worker starts it
        File.WriteAllText(scenario.MaskPath("g1"), "tampered while queued");

        // When the worker runs it
        await using var worker = new LocalRenderWorker(jobs, scenario.Renderer());
        worker.Start();
        worker.Enqueue(job.ExecutionId);
        RenderJobRecord? finished = null;
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            finished = jobs.Find(job.ExecutionId);
            if (finished?.Status is "Passed" or "Failed" or "Cancelled")
            {
                break;
            }

            await Task.Delay(50);
        }

        // Then the row failed with the mask code and no output file
        finished!.Status.Should().Be("Failed");
        finished.ErrorCode.Should().Be(LocalErrorCodes.SegmentationMaskUnverified);
        finished.OutputFileId.Should().BeNull();
    }

    [Fact]
    public async Task Stale_revision_and_missing_things_answer_named_refusals()
    {
        await using var scenario = await Scenario.StartAsync(withSource: false, withMasks: false);
        var render = scenario.PublicRender(scenario.TimelineId);

        // When a stale revision is rendered
        var stale = await scenario.Bearer.PostAsJsonAsync(render, new { revision = 2 });

        // Then it is 400 with the restorable sentence and no job
        stale.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var staleBody = await BodyAsync(stale);
        staleBody.GetProperty("error").GetProperty("message").GetString().Should().Contain("restorable revisions");
        new RenderJobStore(scenario.Store).List(scenario.ProjectId, scenario.TimelineId).Should().BeEmpty();

        // When the timeline, render or link is unknown
        var unknownTimeline = await scenario.Bearer.PostAsJsonAsync(
            $"/api/public/v1/projects/{scenario.ProjectId}/timelines/{Guid.NewGuid()}/render", new { });
        var unknownRender = await scenario.Bearer.GetAsync($"/api/public/v1/projects/{scenario.ProjectId}/timelines/{scenario.TimelineId}/renders/{Guid.NewGuid()}");
        // Then each is a 404
        unknownTimeline.StatusCode.Should().Be(HttpStatusCode.NotFound);
        unknownRender.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Editor_render_routes_answer_the_same_body_list_newest_first_and_an_empty_estimate()
    {
        await using var scenario = await Scenario.StartAsync(withSource: false, withMasks: false);
        var editorBase = $"/api/v1/projects/{scenario.ProjectId}/edit-timelines/{scenario.TimelineId}";

        // When the editor posts a render, lists renders and asks for an estimate
        var posted = await scenario.Cookie.PostAsJsonAsync(editorBase + "/render", new { });
        var listed = await scenario.Cookie.GetAsync(editorBase + "/renders");
        var estimate = await scenario.Cookie.PostAsync(editorBase + "/render/estimate", new StringContent("{}", Encoding.UTF8, "application/json"));

        // Then the post is 202, the list holds the job and the estimate says no billing
        posted.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var executionId = (await BodyAsync(posted)).GetProperty("executionId").GetString();
        listed.StatusCode.Should().Be(HttpStatusCode.OK);
        var rows = JsonNode.Parse(await listed.Content.ReadAsStringAsync())!.AsArray();
        rows.Should().Contain(row => row!["executionId"]!.GetValue<string>() == executionId);
        var estimateBody = await BodyAsync(estimate);
        estimateBody.GetProperty("billingEnabled").GetBoolean().Should().BeFalse();
        estimateBody.GetProperty("affordable").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task Editor_render_400_answers_the_flat_envelope()
    {
        await using var scenario = await Scenario.StartAsync(withSource: false, withMasks: false);
        var editorRender = $"/api/v1/projects/{scenario.ProjectId}/edit-timelines/{scenario.TimelineId}/render";

        var refused = await scenario.Cookie.PostAsJsonAsync(editorRender, new { revision = 2 });

        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var body = await BodyAsync(refused);
        body.GetProperty("code").GetString().Should().Be("invalid_request");
        body.GetProperty("message").GetString().Should().Contain("restorable revisions");
        body.TryGetProperty("error", out _).Should().BeFalse();
    }

    [Fact]
    public async Task A_full_render_queue_answers_429_flat()
    {
        await using var scenario = await Scenario.StartAsync(withSource: false, withMasks: false);
        var jobs = new RenderJobStore(scenario.Store);
        for (var index = 0; index < RenderJobStore.MaxActive; index++)
        {
            jobs.Enqueue(scenario.ProjectId, scenario.TimelineId, 1, "{}", "film.mp4", DateTimeOffset.UtcNow);
        }

        var posted = await scenario.Cookie.PostAsJsonAsync(
            $"/api/v1/projects/{scenario.ProjectId}/edit-timelines/{scenario.TimelineId}/render", new { });

        posted.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        var body = await BodyAsync(posted);
        body.GetProperty("code").GetString().Should().Be(RenderJobStore.QueueFullCode);
        body.TryGetProperty("error", out _).Should().BeFalse();
    }

    [Fact]
    public async Task Public_render_400_answers_the_public_error_envelope()
    {
        await using var scenario = await Scenario.StartAsync(withSource: false, withMasks: false);

        var refused = await scenario.Bearer.PostAsJsonAsync(
            scenario.PublicRender(scenario.TimelineId), new { revision = 2 });

        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var body = await BodyAsync(refused);
        var error = body.GetProperty("error");
        error.GetProperty("code").GetString().Should().Be("invalid_request");
        error.GetProperty("message").GetString().Should().Contain("restorable revisions");
        error.GetProperty("errors").ValueKind.Should().Be(JsonValueKind.Array);
        body.TryGetProperty("code", out _).Should().BeFalse();
    }

    [Fact]
    public async Task A_full_public_render_queue_answers_429_in_the_public_error_envelope()
    {
        await using var scenario = await Scenario.StartAsync(withSource: false, withMasks: false);
        var jobs = new RenderJobStore(scenario.Store);
        for (var index = 0; index < RenderJobStore.MaxActive; index++)
        {
            jobs.Enqueue(scenario.ProjectId, scenario.TimelineId, 1, "{}", "film.mp4", DateTimeOffset.UtcNow);
        }

        var posted = await scenario.Bearer.PostAsJsonAsync(scenario.PublicRender(scenario.TimelineId), new { });

        posted.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        var body = await BodyAsync(posted);
        var error = body.GetProperty("error");
        error.GetProperty("code").GetString().Should().Be(RenderJobStore.QueueFullCode);
        error.GetProperty("message").GetString().Should().NotBeNullOrEmpty();
        body.TryGetProperty("code", out _).Should().BeFalse();
        jobs.List(scenario.ProjectId, scenario.TimelineId).Should().HaveCount(RenderJobStore.MaxActive);
    }

    [Fact]
    public async Task The_queued_render_config_pins_the_revision_the_202_echoed()
    {
        await using var scenario = await Scenario.StartAsync(withSource: false, withMasks: false);

        var posted = await scenario.Bearer.PostAsJsonAsync(
            scenario.PublicRender(scenario.TimelineId), new { preset = "Master", outputFileName = "pinned.mp4" });

        posted.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var accepted = await BodyAsync(posted);
        accepted.GetProperty("revision").GetInt32().Should().Be(1);
        var executionId = Guid.Parse(accepted.GetProperty("executionId").GetString()!);

        var queued = new RenderJobStore(scenario.Store).Find(scenario.ProjectId, scenario.TimelineId, executionId);
        queued.Should().NotBeNull();
        var config = JsonSerializer.Deserialize<TimelineRenderStepConfig>(queued!.ConfigJson, LocalRenderWorker.ConfigJsonOptions);
        config!.Revision.Should().Be(1);
    }

    [ToolFact("ffmpeg", "ffprobe")]
    public async Task A_save_after_queue_renders_the_pinned_revision()
    {
        await using var scenario = await Scenario.StartAsync(withSource: true, withMasks: true);
        var jobs = new RenderJobStore(scenario.Store);
        var config = new TimelineRenderStepConfig(
            scenario.TimelineId, Revision: 1, Preset: TimelineRenderPreset.Master, OutputFileName: "pinned.mp4");
        var job = jobs.Enqueue(
            scenario.ProjectId, scenario.TimelineId, 1,
            JsonSerializer.Serialize(config, LocalRenderWorker.ConfigJsonOptions), "pinned.mp4", DateTimeOffset.UtcNow);

        var timelinePath = $"/api/public/v1/projects/{scenario.ProjectId}/timelines/{scenario.TimelineId}";
        using var timeline = JsonDocument.Parse(await scenario.Bearer.GetStringAsync(timelinePath));
        var document = JsonNode.Parse(timeline.RootElement.GetProperty("document").GetRawText())!;
        document["settings"]!["width"] = 160;
        document["settings"]!["height"] = 90;
        var patch = new JsonObject { ["baseRevision"] = 1, ["ops"] = new JsonArray(), ["document"] = document };
        var saved = await scenario.Bearer.PatchAsync(timelinePath, JsonContent.Create(patch));
        saved.StatusCode.Should().Be(HttpStatusCode.OK);
        (await BodyAsync(saved)).GetProperty("revision").GetInt32().Should().Be(2);

        var queued = jobs.Find(job.ExecutionId)!;
        JsonSerializer.Deserialize<TimelineRenderStepConfig>(queued.ConfigJson, LocalRenderWorker.ConfigJsonOptions)!
            .Revision.Should().Be(1);

        await using var worker = new LocalRenderWorker(jobs, scenario.Renderer());
        worker.Start();
        worker.Enqueue(job.ExecutionId);
        var finished = await WaitForFinalAsync(jobs, job.ExecutionId);

        finished.Status.Should().Be(RenderJobStatus.Passed);
        using var report = JsonDocument.Parse(finished.ReportJson!);
        report.RootElement.GetProperty("revision").GetInt32().Should().Be(1);
        report.RootElement.GetProperty("width").GetInt32().Should().Be(320);
        report.RootElement.GetProperty("height").GetInt32().Should().Be(180);
    }

    private static async Task<RenderJobRecord> WaitForFinalAsync(RenderJobStore jobs, Guid executionId)
    {
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (DateTime.UtcNow < deadline)
        {
            var job = jobs.Find(executionId);
            if (job is not null && job.Status is RenderJobStatus.Passed or RenderJobStatus.Failed or RenderJobStatus.Cancelled)
            {
                return job;
            }

            await Task.Delay(50);
        }

        throw new TimeoutException("The render job did not reach a final status.");
    }

    private static async Task<JsonElement> BodyAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    private sealed class Scenario : IAsyncDisposable
    {
        private readonly string _base;
        private readonly string _root;
        private readonly HttpClient _cookie;

        private Scenario(string basePath, string root, LocalEngineServer server, HttpClient bearer, HttpClient cookie)
        {
            _base = basePath;
            _root = root;
            Server = server;
            Bearer = bearer;
            _cookie = cookie;
            Store = new LocalStore(root);
        }

        public LocalEngineServer Server { get; }

        public HttpClient Bearer { get; }

        public HttpClient Cookie => _cookie;

        public LocalStore Store { get; }

        public Guid ProjectId { get; private set; }

        public Guid TimelineId { get; private set; }

        public string PublicRender(Guid timelineId) => $"/api/public/v1/projects/{ProjectId}/timelines/{timelineId}/render";

        public LocalTimelineRender Renderer() =>
            new(Store, new TimelineStore(Store), new LocalRenderOptions { FontFilePath = FontPath() });

        public string MaskPath(string track) =>
            Path.Combine(SegmentationRegistry.FolderOf(Path.Combine(_root, "trip")), track + ".mkv");

        public async Task<JsonElement> PollAsync(Guid timelineId, string executionId)
        {
            var path = $"/api/public/v1/projects/{ProjectId}/timelines/{timelineId}/renders/{executionId}";
            var deadline = DateTime.UtcNow.AddSeconds(60);
            while (DateTime.UtcNow < deadline)
            {
                var body = await BodyAsync(await Bearer.GetAsync(path));
                if (body.GetProperty("status").GetString() is "Passed" or "Failed" or "Cancelled")
                {
                    return body;
                }

                await Task.Delay(50);
            }

            throw new TimeoutException("The render did not reach a final status.");
        }

        public async Task<JsonElement> QueueAndPollAsync(string path, object body)
        {
            var posted = await Bearer.PostAsJsonAsync(path, body);
            posted.StatusCode.Should().Be(HttpStatusCode.Accepted);
            var executionId = (await BodyAsync(posted)).GetProperty("executionId").GetString()!;
            return await PollAsync(TimelineId, executionId);
        }

        public static async Task<Scenario> StartAsync(bool withSource, bool withMasks)
        {
            var basePath = Path.Combine(Path.GetTempPath(), "reelbolt-render-serve-" + Guid.NewGuid().ToString("N"));
            var root = Path.Combine(basePath, "root");
            var project = Path.Combine(root, "trip");
            var ui = Path.Combine(basePath, "ui");
            Directory.CreateDirectory(project);
            Directory.CreateDirectory(Path.Combine(ui, "editor", "local"));
            await File.WriteAllTextAsync(Path.Combine(ui, "editor", "local", "index.html"), "<html></html>");
            if (withSource)
            {
                Run("ffmpeg", "-hide_banner", "-loglevel", "error", "-y", "-f", "lavfi", "-i",
                    "testsrc2=s=320x180:r=30:d=1", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-g", "1",
                    Path.Combine(project, "source.mp4"));
            }

            if (withMasks)
            {
                var folder = SegmentationRegistry.FolderOf(project);
                Directory.CreateDirectory(folder);
                MakeMask(Path.Combine(folder, "g1.mkv"), leftKeeps: true);
                MakeMask(Path.Combine(folder, "g2.mkv"), leftKeeps: false);
            }

            var server = await LocalEngineServer.StartAsync(
                root, 0, new StubProbe(), CancellationToken.None,
                renderOptions: new LocalRenderOptions { FontFilePath = FontPath() }, uiDirectory: ui);
            var bearer = new HttpClient { BaseAddress = new Uri(server.Handshake.Url) };
            bearer.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", server.Handshake.Token);
            var cookie = new HttpClient(new HttpClientHandler { UseCookies = false }) { BaseAddress = new Uri(server.Handshake.Url) };
            cookie.DefaultRequestHeaders.Add("Cookie", $"{UiCookieName}={server.UiCookieValue}");
            cookie.DefaultRequestHeaders.Add("Origin", server.Handshake.Url);

            var scenario = new Scenario(basePath, root, server, bearer, cookie);
            var projects = JsonNode.Parse(await bearer.GetStringAsync("/api/public/v1/projects"))!["data"]!.AsArray();
            scenario.ProjectId = Guid.Parse(projects.Single(p => p!["name"]!.GetValue<string>() == "trip")!["id"]!.GetValue<string>());

            Guid fileId = Guid.Empty;
            if (withSource)
            {
                var files = JsonNode.Parse(
                    await bearer.GetStringAsync($"/api/public/v1/projects/{scenario.ProjectId}/files"))!["data"]!.AsArray();
                fileId = Guid.Parse(files.Single()!["id"]!.GetValue<string>());
            }

            if (withMasks)
            {
                scenario.WriteCloudMasks(fileId);
            }

            var document = withMasks ? MaskedDocument(fileId) : null;
            var created = document is null
                ? await bearer.PostAsJsonAsync($"/api/public/v1/projects/{scenario.ProjectId}/timelines", new { name = "Render me" })
                : await bearer.PostAsJsonAsync($"/api/public/v1/projects/{scenario.ProjectId}/timelines", new { name = "Render me", document });
            created.StatusCode.Should().Be(HttpStatusCode.Created);
            scenario.TimelineId = Guid.Parse((await BodyAsync(created)).GetProperty("id").GetString()!);
            return scenario;
        }

        private void WriteCloudMasks(Guid fileId)
        {
            var folder = SegmentationRegistry.FolderOf(Path.Combine(_root, "trip"));
            var artifact = Encoding.UTF8.GetBytes(
                $$"""{"segmentationTracks":[{"id":"g1","sourceIndex":0,"frameCount":30,"fps":30},{"id":"g2","sourceIndex":0,"frameCount":30,"fps":30}],"sources":[{"sourceIndex":0,"projectFileId":"{{fileId}}"}]}""");
            File.WriteAllBytes(Path.Combine(folder, "artifact.json"), artifact);
            var manifest = $$"""
                {"entries":[{"analysisStepResultId":"{{Analysis}}","trackIds":["g1","g2"],"file":"g1.mkv","sha256":"{{HashFile(MaskPath("g1"))}}","tracks":[{"id":"g1","file":"g1.mkv","sha256":"{{HashFile(MaskPath("g1"))}}"},{"id":"g2","file":"g2.mkv","sha256":"{{HashFile(MaskPath("g2"))}}"}],"artifactFile":"artifact.json","artifactSha256":"{{Convert.ToHexStringLower(SHA256.HashData(artifact))}}"}]}
                """;
            File.WriteAllText(Path.Combine(folder, SegmentationRegistry.ManifestFileName), manifest);
        }

        private static JsonObject MaskedDocument(Guid fileId) => new()
        {
            ["name"] = "Render me",
            ["settings"] = new JsonObject
            {
                ["width"] = 320,
                ["height"] = 180,
                ["rate"] = new JsonObject { ["num"] = 30, ["den"] = 1 },
                ["sampleRate"] = 48000,
                ["pixelAspect"] = new JsonObject { ["num"] = 1, ["den"] = 1 },
                ["aspectPolicy"] = "fit",
                ["startTimecodeFrames"] = 0,
            },
            ["tracks"] = new JsonArray(new JsonObject
            {
                ["id"] = "44444444-4444-4444-8444-444444444444",
                ["kind"] = "video",
                ["name"] = "V1",
                ["items"] = new JsonArray(new JsonObject
                {
                    ["id"] = ClipId.ToString("D"),
                    ["type"] = "mediaClip",
                    ["name"] = "clip",
                    ["recordIn"] = 0,
                    ["recordOut"] = 30,
                    ["assetRef"] = new JsonObject { ["kind"] = "projectFile", ["projectFileId"] = fileId.ToString("D") },
                    ["sourceIn"] = 0,
                    ["playbackRate"] = 1,
                    ["enabled"] = true,
                    ["mask"] = new JsonObject
                    {
                        ["kind"] = "segmentation",
                        ["analysisStepResultId"] = Analysis.ToString("D"),
                        ["trackIds"] = new JsonArray("g1"),
                        ["invert"] = false,
                        ["featherPx"] = 0,
                    },
                }),
            }),
            ["markers"] = new JsonArray(),
        };

        public async ValueTask DisposeAsync()
        {
            Bearer.Dispose();
            _cookie.Dispose();
            await Server.DisposeAsync();
            SqliteConnection.ClearAllPools();
            try
            {
                Directory.Delete(_base, recursive: true);
            }
            catch (IOException)
            {
            }
        }

        private sealed class StubProbe : IFootageProbe
        {
            public Task<FootageProbeOutcome> ProbeAsync(string path, CancellationToken cancellationToken) =>
                Task.FromResult(new FootageProbeOutcome(true, null, "{}", true, false));
        }
    }

    private static void MakeMask(string path, bool leftKeeps)
    {
        string box = leftKeeps ? "drawbox=x=160:y=0:w=160:h=180:c=black:t=fill" : "drawbox=x=0:y=0:w=160:h=180:c=black:t=fill";
        Run("ffmpeg", "-hide_banner", "-loglevel", "error", "-y", "-f", "lavfi", "-i", $"color=c=white:s=320x180:r=30:d=1,{box}",
            "-c:v", "ffv1", "-pix_fmt", "gray", path);
    }

    private static string FontPath()
    {
        string? found = Directory.Exists("/usr/share/fonts")
            ? Directory.EnumerateFiles("/usr/share/fonts", "*.ttf", SearchOption.AllDirectories).FirstOrDefault()
            : null;
        return found ?? new ReelBolt.WorkflowEngine.Services.Video.VideoEditingOptions().FontFilePath;
    }

    private static void Run(string exe, params string[] args)
    {
        var start = new ProcessStartInfo(exe) { RedirectStandardError = true };
        foreach (var argument in args)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        process.ExitCode.Should().Be(0, error);
    }

    private static string HashFile(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }
}
