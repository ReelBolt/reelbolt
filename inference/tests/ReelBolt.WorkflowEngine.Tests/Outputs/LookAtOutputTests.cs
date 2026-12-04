#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using MassTransit;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Moq;
using ReelBolt.Inference.Api.Agents.Tools;
using ReelBolt.Inference.Api.Services.Assistant;
using ReelBolt.Inference.Api.Services.Avatars;
using ReelBolt.Inference.Api.Services.Outputs;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Inference;
using ReelBolt.Shared.IntegrationEvents;
using ReelBolt.WorkflowEngine.Tests.Agents;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Outputs;

/// <summary>
/// <c>LookAtOutput</c> (T-101): look at a render or project file with the vision service — stills of a
/// video (asked for, then answered once they exist), or a png/jpeg directly — and GetOutput's stills.
/// No live model: the chat client is a recording fake.
/// </summary>
public class LookAtOutputTests
{
    private readonly IConfirmationTokenService _tokens = ConfirmationTokenService.CreateEphemeral();
    private readonly List<MediaDerivativesRequested> _published = [];
    private readonly Mock<IInferenceProviderResolver> _resolver = new();

    private sealed class RecordingVision(string answer) : IChatClientFactory
    {
        public List<ChatMessage> Sent { get; } = [];
        public List<ChatOptions?> Options { get; } = [];

        public IChatClient Get(ResolvedInferenceProvider provider)
        {
            Mock<IChatClient> client = new();
            client
                .Setup(c => c.GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions?>(), It.IsAny<CancellationToken>()))
                .Returns<IEnumerable<ChatMessage>, ChatOptions?, CancellationToken>((messages, options, _) =>
                {
                    Sent.AddRange(messages);
                    Options.Add(options);
                    return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, answer)));
                });
            return client.Object;
        }

        public DataContent[] Images => [.. Sent.SelectMany(m => m.Contents).OfType<DataContent>()];
        public string Text => string.Join("\n", Sent.SelectMany(m => m.Contents).OfType<TextContent>().Select(t => t.Text));
    }

    /// <summary>A vision factory whose model call fails with text that names an internal host and a storage key.</summary>
    private sealed class FailingVision : IChatClientFactory
    {
        public const string Detail = "HTTP 502 from vision.internal:8443 for projects/p1/outputFiles/x/still-01.jpg";

        public IChatClient Get(ResolvedInferenceProvider provider)
        {
            Mock<IChatClient> client = new();
            client
                .Setup(c => c.GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions?>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new System.Net.Http.HttpRequestException(Detail));
            return client.Object;
        }
    }

    /// <summary>Records every log entry, so a test can prove the detail went to the server and the answer did not.</summary>
    private sealed class RecordingLogger : Microsoft.Extensions.Logging.ILogger<AssistantOutputTools>
    {
        public List<string> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(
            Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add(formatter(state, exception) + " | " + exception?.ToString());
    }

    private void WithVision() =>
        _resolver.Setup(r => r.ResolveVisionAsync(null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ResolvedInferenceProvider(
                Guid.NewGuid(), "vision", InferenceProviderKind.OpenAICompatible, "https://vision.example/v1", "gpt-4o", "placeholder", 30));

    private OutputLinkService Links(OutputsWorld w) => new(_tokens, new ConfigurationBuilder().Build(), w.Clock);

    private AssistantOutputTools Tools(OutputsWorld w, IChatClientFactory? vision, StillsExtractionGate? stillsGate = null, IMediaEgressCallPermission? mediaEgress = null)
    {
        var publish = new Mock<IPublishEndpoint>();
        publish.Setup(p => p.Publish(It.IsAny<MediaDerivativesRequested>(), It.IsAny<CancellationToken>()))
            .Callback<MediaDerivativesRequested, CancellationToken>((m, _) => _published.Add(m))
            .Returns(Task.CompletedTask);
        var access = TestTenancy.Access(w.Db, new OutputsUser(w.UserId, w.OrgId));
        return new AssistantOutputTools(
            w.Db, _tokens, access, new OutputDescriber(w.Db, w.Storage, Links(w), publish.Object), w.Storage,
            Mock.Of<IStorageObjectCopier>(), publish.Object, new RecordingSummarizationQueue(), null, null,
            _resolver.Object, vision, stillsGate ?? new StillsExtractionGate(w.Clock),
            mediaEgress: mediaEgress);
    }

    private static async Task<JsonElement> Invoke(AIFunction tool, params (string Key, object? Value)[] args)
    {
        var arguments = new AIFunctionArguments();
        foreach ((string k, object? v) in args) arguments[k] = v;
        object? raw = await tool.InvokeAsync(arguments);
        string text = raw switch
        {
            JsonElement e when e.ValueKind == JsonValueKind.String => e.GetString()!,
            JsonElement e => e.GetRawText(),
            _ => raw!.ToString()!
        };
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private static Task<JsonElement> Look(AssistantOutputTools tools, OutputsWorld w, params (string Key, object? Value)[] args) =>
        Invoke(tools.GetLookAtOutputTool(new AssistantToolContext(w.UserId, w.Project.Id)), args);

    private static void AssertNoStorageSecrets(OutputsWorld w, string body)
    {
        body.Should().NotContain("storageKey").And.NotContain("StorageKey").And.NotContain("storage_key");
        body.Should().NotContain(OutputsWorld.Bucket);
        body.Should().NotContain("X-Amz-");
        body.Should().NotContain("projects/");
        body.Should().NotContain("outputFiles").And.NotContain("agentFiles");
    }

    /// <summary>A stills set of the render: <paramref name="timesSec"/> stills, requested at <paramref name="requestedMs"/> (null = the even set).</summary>
    private static MediaDerivative AddStills(OutputsWorld w, double[] timesSec, int[]? requestedMs = null, ProjectFile? file = null)
    {
        string dir = $"projects/{w.Project.Id}/agentFiles/media-derivatives/s{Guid.NewGuid():N}";
        string paramsJson = requestedMs is null
            ? "{\"evenCount\":12,\"longSide\":1280,\"quality\":3,\"videoCodec\":\"mjpeg\"}"
            : "{\"longSide\":1280,\"quality\":3,\"timesMs\":[" + string.Join(',', requestedMs) + "],\"videoCodec\":\"mjpeg\"}";
        var row = new MediaDerivative
        {
            Id = Guid.NewGuid(),
            ProjectId = w.Project.Id,
            SourceKind = file is null ? MediaSourceKind.StepResult : MediaSourceKind.ProjectFile,
            SourceStepResultId = file is null ? w.Render.Id : null,
            SourceProjectFileId = file?.Id,
            SourceStorageKey = file?.StorageKey ?? w.RenderKey,
            Kind = MediaDerivativeKind.Stills,
            ParamsJson = paramsJson,
            StorageKey = $"{dir}/still-01.jpg",
            IndexStorageKey = $"{dir}/stills.json",
            StorageBucket = OutputsWorld.Bucket,
            MimeType = "image/jpeg",
            Width = 1280,
            Height = 720,
            CreatedAt = OutputsWorld.Now.UtcDateTime
        };
        w.Db.MediaDerivatives.Add(row);
        w.Db.SaveChanges();

        var entries = new List<object>();
        for (int i = 0; i < timesSec.Length; i++)
        {
            string leaf = $"still-{i + 1:00}.jpg";
            w.Storage.Objects[$"{dir}/{leaf}"] = Encoding.UTF8.GetBytes($"jpeg-{i}");
            entries.Add(new { atSec = timesSec[i], index = i, storageLeaf = leaf });
        }

        w.Storage.Objects[row.IndexStorageKey] = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { count = timesSec.Length, stills = entries }));
        return row;
    }

    // ---------------------------------------------------------------- F9: a moment by event id, F11: frames as images

    /// <summary>A video analysis whose event <c>e5</c> is at 4.4 s of a source that IS the render, trimmed in at 2 s.</summary>
    private static void SeedAnalysis(OutputsWorld w, Guid? sourceStepResultId = null, Guid? sourceProjectFileId = null)
    {
        WorkflowStep step = new() { Id = Guid.NewGuid(), WorkflowDefinitionId = w.Step.WorkflowDefinitionId, AgentDefinitionId = Guid.NewGuid(), StepOrder = 1, StepType = StepType.VideoAnalyze };
        string key = $"projects/{w.Project.Id}/agentFiles/video-analysis/{w.Execution.Id}/step-1-analysis.json";
        w.Db.WorkflowSteps.Add(step);
        w.Db.WorkflowStepResults.Add(new WorkflowStepResult
        {
            Id = Guid.NewGuid(),
            WorkflowExecutionId = w.Execution.Id,
            WorkflowStepId = step.Id,
            Status = StepStatus.Completed,
            ArtifactStorageKey = key,
            CompletedAt = OutputsWorld.Now.UtcDateTime,
        });
        w.Db.SaveChanges();
        var media = new ReelBolt.Shared.Workflows.VideoAnalysisMedia(30, 30, 1, 1920, 1080, "h264", "aac");
        var events = new List<ReelBolt.Shared.Workflows.VideoAnalysisRenderEvent>
        {
            new("e5", "hit", "hit", 132, 4.4, SourceIndex: 0, Type: "Hit", Origin: "Pixels", Strength: 0.9),
        };
        var artifact = new ReelBolt.Shared.Workflows.VideoAnalysisArtifact(
            2, media, [], [], [], [], [],
            new ReelBolt.Shared.Workflows.VideoAnalysisProvenance(ReelBolt.Shared.Workflows.VideoTranscriptionMode.Off, false, false),
            Sources: [new ReelBolt.Shared.Workflows.VideoAnalysisSourceInfo(0, "k", media, TrimInSec: 2, StepResultId: sourceProjectFileId is null ? sourceStepResultId ?? w.Render.Id : null, ProjectFileId: sourceProjectFileId)],
            Events: events);
        w.Storage.Objects[key] = Encoding.UTF8.GetBytes(
            JsonSerializer.Serialize(artifact, ReelBolt.Shared.Workflows.VideoEvents.VideoEventReader.ArtifactJsonOptions));
    }


    [Fact]
    public async Task An_event_id_is_resolved_to_its_time_on_the_server()
    {
        using OutputsWorld w = new();
        WithVision();
        SeedAnalysis(w);
        AddStills(w, [6.4], requestedMs: [6400]);
        var vision = new RecordingVision("The hit.");

        JsonElement r = await Look(Tools(w, vision), w, ("outputId", w.Render.Id), ("eventId", "e5"));

        r.GetProperty("eventId").GetString().Should().Be("e5");
        r.GetProperty("lookedAt").EnumerateArray().Single().GetProperty("atSec").GetDouble().Should().Be(6.4, "2 s trim-in plus the event's 4.4 s");
        vision.Text.Should().Contain("event e5");
    }

    [Theory]
    [InlineData("e999", "no event e999")]
    [InlineData("12", "looks like e12")]
    public async Task An_unknown_or_malformed_event_id_is_a_plain_refusal(string id, string expected)
    {
        using OutputsWorld w = new();
        WithVision();
        SeedAnalysis(w);

        JsonElement r = await Look(Tools(w, new RecordingVision("x")), w, ("outputId", w.Render.Id), ("eventId", id));

        r.GetProperty("error").GetString().Should().Contain(expected);
        _published.Should().BeEmpty();
    }

    [Fact]
    public async Task An_event_of_another_video_and_a_time_together_with_an_event_are_refused()
    {
        using OutputsWorld w = new();
        WithVision();
        SeedAnalysis(w, sourceStepResultId: Guid.NewGuid());

        JsonElement other = await Look(Tools(w, new RecordingVision("x")), w, ("outputId", w.Render.Id), ("eventId", "e5"));
        JsonElement both = await Look(Tools(w, new RecordingVision("x")), w, ("outputId", w.Render.Id), ("eventId", "e5"), ("atSeconds", new[] { 1.0 }));

        other.GetProperty("error").GetString().Should().Contain("different video");
        both.GetProperty("error").GetString().Should().Contain("either eventId or atSeconds");
    }

    [Fact]
    public async Task Over_MCP_the_frames_are_also_offered_as_images_and_bounded()
    {
        using OutputsWorld w = new();
        WithVision();
        AddStills(w, [0, 1, 2, 3, 4, 5, 6, 7]);
        AssistantToolImages.Slot slot = AssistantToolImages.Begin();

        JsonElement r = await LookAs(Tools(w, new RecordingVision("Fine.")), w, ExecutionInitiator.Mcp, ("outputId", w.Render.Id));

        slot.Images.Should().HaveCount(AssistantToolImages.MaxImages).And.OnlyContain(i => i.MimeType == "image/jpeg");
        r.GetProperty("framesReturned").GetInt32().Should().Be(slot.Images.Count);
    }

    [Fact]
    public async Task In_the_chat_no_frames_are_offered()
    {
        using OutputsWorld w = new();
        WithVision();
        AddStills(w, [0, 1]);
        AssistantToolImages.Slot slot = AssistantToolImages.Begin();

        JsonElement r = await LookAs(Tools(w, new RecordingVision("Fine.")), w, ExecutionInitiator.Assistant, ("outputId", w.Render.Id));

        slot.Images.Should().BeEmpty();
        r.TryGetProperty("framesReturned", out _).Should().BeFalse();
    }

    [Fact]
    public async Task A_project_with_avatars_and_no_agreement_does_not_send_frames_over_MCP()
    {
        using OutputsWorld w = new();
        WithVision();
        AddStills(w, [0, 1]);
        w.Db.ProjectAvatars.Add(new ProjectAvatar { Id = Guid.NewGuid(), ProjectId = w.Project.Id, ConsentAttestedAt = DateTime.UtcNow, ConsentAttestedByUserId = w.UserId });
        w.Db.SaveChanges();
        AssistantToolImages.Slot slot = AssistantToolImages.Begin();

        JsonElement r = await LookAs(Tools(w, new RecordingVision("Fine.")), w, ExecutionInitiator.Mcp, ("outputId", w.Render.Id));

        // The look itself is refused before any model call or frame (the vision gate), so nothing is attached.
        slot.Images.Should().BeEmpty();
        r.GetProperty("error").GetString().Should().Contain("avatars");
        r.TryGetProperty("answer", out _).Should().BeFalse();

        // With the project's agreement recorded the same look sends them.
        w.Project.SubjectMediaConsentAt = DateTime.UtcNow;
        w.Db.SaveChanges();
        AssistantToolImages.Slot after = AssistantToolImages.Begin();
        await LookAs(Tools(w, new RecordingVision("Fine.")), w, ExecutionInitiator.Mcp, ("outputId", w.Render.Id));
        after.Images.Should().HaveCount(2);
    }

    [Fact]
    public async Task Over_MCP_with_no_vision_service_the_frames_are_still_returned_with_a_note_and_no_model_call()
    {
        using OutputsWorld w = new();
        AddStills(w, [0, 1, 2]);
        AssistantToolImages.Slot slot = AssistantToolImages.Begin();
        var vision = new RecordingVision("never asked");

        JsonElement r = await LookAs(Tools(w, vision), w, ExecutionInitiator.Mcp, ("outputId", w.Render.Id));

        slot.Images.Should().HaveCount(3);
        vision.Sent.Should().BeEmpty("no model call is made, so nothing is charged");
        r.GetProperty("describeNote").GetString().Should().Contain("No description was made");
        r.GetProperty("framesReturned").GetInt32().Should().Be(3);
    }

    [Fact]
    public async Task In_the_chat_with_no_vision_service_the_look_is_still_refused()
    {
        using OutputsWorld w = new();
        AddStills(w, [0]);
        AssistantToolImages.Slot slot = AssistantToolImages.Begin();

        JsonElement r = await LookAs(Tools(w, new RecordingVision("x")), w, ExecutionInitiator.Assistant, ("outputId", w.Render.Id));

        r.GetProperty("error").GetString().Should().Contain("No vision service");
        slot.Images.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_output_from_before_the_quarantine_marker_gives_no_look_and_no_frames(bool byEvent)
    {
        using OutputsWorld w = new();
        WithVision();
        SeedAnalysis(w);
        AddStills(w, [6.4], requestedMs: [6400]);
        AddStills(w, [0, 1]);
        DateTime marker = DateTime.UtcNow.AddDays(-1);
        // The marker the serving gate (OutputGate, via FindSourceAsync) reads: output at or before it is held.
        w.Db.Projects.Single(p => p.Id == w.Project.Id).CsamOutputHoldAt = marker;
        w.Db.WorkflowExecutions.Single(e => e.Id == w.Execution.Id).FirstStartedAt = marker.AddSeconds(-3600);
        w.Db.WorkflowStepResults.Single(r => r.Id == w.Render.Id).ExecutedAt = marker.AddSeconds(-3600);
        await w.Db.SaveChangesAsync();
        AssistantToolImages.Slot slot = AssistantToolImages.Begin();
        var vision = new RecordingVision("must not be asked");

        JsonElement r = await LookAs(Tools(w, vision), w, ExecutionInitiator.Mcp,
            byEvent ? new (string Key, object? Value)[] { ("outputId", w.Render.Id), ("eventId", "e5") } : new (string Key, object? Value)[] { ("outputId", w.Render.Id) });

        slot.Images.Should().BeEmpty();
        vision.Sent.Should().BeEmpty();
        r.TryGetProperty("answer", out _).Should().BeFalse();
        r.TryGetProperty("framesReturned", out _).Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_output_from_before_the_content_quarantine_marker_returns_no_frames_but_keeps_its_description(bool byEvent)
    {
        using OutputsWorld w = new();
        WithVision();
        SeedAnalysis(w);
        AddStills(w, [6.4], requestedMs: [6400]);
        AddStills(w, [0, 1]);
        DateTime marker = DateTime.UtcNow.AddDays(-1);
        w.Db.Projects.Single(p => p.Id == w.Project.Id).ContentQuarantinedAt = marker;
        w.Db.WorkflowExecutions.Single(e => e.Id == w.Execution.Id).FirstStartedAt = marker.AddSeconds(-3600);
        w.Db.WorkflowStepResults.Single(r => r.Id == w.Render.Id).ExecutedAt = marker.AddSeconds(-3600);
        await w.Db.SaveChangesAsync();
        AssistantToolImages.Slot slot = AssistantToolImages.Begin();

        JsonElement r = await LookAs(Tools(w, new RecordingVision("Described.")), w, ExecutionInitiator.Mcp,
            byEvent ? new (string Key, object? Value)[] { ("outputId", w.Render.Id), ("eventId", "e5") } : new (string Key, object? Value)[] { ("outputId", w.Render.Id) });

        slot.Images.Should().BeEmpty();
        r.TryGetProperty("framesReturned", out _).Should().BeFalse();
        r.GetProperty("framesNote").GetString().Should().Be("Pictures of this output aren't available here.", "the note does not name the marker");
        r.GetProperty("answer").GetString().Should().Be("Described.", "the description path is unchanged");
    }

    [Fact]
    public async Task An_output_made_after_the_content_quarantine_marker_still_returns_its_frames()
    {
        using OutputsWorld w = new();
        WithVision();
        AddStills(w, [0, 1]);
        DateTime marker = DateTime.UtcNow.AddDays(-1);
        w.Db.Projects.Single(p => p.Id == w.Project.Id).ContentQuarantinedAt = marker;
        w.Db.WorkflowExecutions.Single(e => e.Id == w.Execution.Id).FirstStartedAt = marker.AddHours(1);
        w.Db.WorkflowStepResults.Single(r => r.Id == w.Render.Id).ExecutedAt = marker.AddHours(2);
        await w.Db.SaveChangesAsync();
        AssistantToolImages.Slot slot = AssistantToolImages.Begin();

        await LookAs(Tools(w, new RecordingVision("Fine.")), w, ExecutionInitiator.Mcp, ("outputId", w.Render.Id));

        slot.Images.Should().HaveCount(2);
    }

    /// <summary>A video or jpeg project file of the world's project, made by the engine (an output copy) at <paramref name="producedAt"/>.</summary>
    private static ProjectFile AddMadeFile(OutputsWorld w, string name, string mime, DateTime? producedAt, bool engineMade = true)
    {
        var file = new ProjectFile
        {
            Id = Guid.NewGuid(),
            ProjectId = w.Project.Id,
            OriginalFileName = name,
            MimeType = mime,
            SizeBytes = 100,
            StorageKey = engineMade ? $"projects/{w.Project.Id}/outputFiles/{Guid.NewGuid()}/{name}" : $"projects/{w.Project.Id}/userFiles/{Guid.NewGuid()}/{name}",
            Category = engineMade ? "outputFiles" : "userFiles",
            CsamStatus = CsamScanStatus.Clean,
            OutputProducedAt = producedAt,
            UploadedAt = producedAt ?? DateTime.UtcNow,
        };
        w.Db.ProjectFiles.Add(file);
        w.Db.SaveChanges();
        w.Storage.Objects[file.StorageKey] = Encoding.UTF8.GetBytes("jpeg-file");
        return file;
    }

    [Fact]
    public async Task An_event_id_on_a_picture_is_refused()
    {
        using OutputsWorld w = new();
        WithVision();
        ProjectFile picture = AddMadeFile(w, "p.jpg", "image/jpeg", null, engineMade: false);

        JsonElement r = await Look(Tools(w, new RecordingVision("x")), w, ("outputId", picture.Id), ("eventId", "e5"));

        r.GetProperty("error").GetString().Should().Contain("picture");
    }

    [Fact]
    public async Task An_event_of_a_project_file_source_resolves_to_its_time_and_asks_for_those_stills()
    {
        using OutputsWorld w = new();
        WithVision();
        ProjectFile video = AddMadeFile(w, "clip.mp4", "video/mp4", null, engineMade: false);
        SeedAnalysis(w, sourceProjectFileId: video.Id);

        JsonElement r = await Look(Tools(w, new RecordingVision("x")), w, ("outputId", video.Id), ("eventId", "e5"));

        r.GetProperty("status").GetString().Should().Be("pending");
        MediaDerivativesRequested request = _published.Should().ContainSingle().Subject;
        request.StillTimesSec.Should().Equal(6.4);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_engine_made_project_file_from_before_the_marker_returns_no_frames_but_a_later_one_does(bool byEvent)
    {
        using OutputsWorld w = new();
        WithVision();
        DateTime marker = DateTime.UtcNow.AddDays(-1);
        w.Db.Projects.Single(p => p.Id == w.Project.Id).ContentQuarantinedAt = marker;
        await w.Db.SaveChangesAsync();
        ProjectFile before = AddMadeFile(w, "old.mp4", "video/mp4", marker.AddHours(-2));
        ProjectFile after = AddMadeFile(w, "new.mp4", "video/mp4", marker.AddHours(2));
        ProjectFile upload = AddMadeFile(w, "mine.mp4", "video/mp4", null, engineMade: false);
        foreach (ProjectFile f in new[] { before, after, upload }) AddStills(w, [6.4], requestedMs: [6400], file: f);
        if (byEvent) { SeedAnalysis(w, sourceProjectFileId: before.Id); }
        (string Key, object? Value)[] Args(ProjectFile f) => byEvent ? [("outputId", f.Id), ("eventId", "e5")] : [("outputId", f.Id)];
        if (!byEvent) foreach (ProjectFile f in new[] { before, after, upload }) AddStills(w, [0, 1], file: f);

        AssistantToolImages.Slot slotBefore = AssistantToolImages.Begin();
        JsonElement old = await LookAs(Tools(w, new RecordingVision("Described.")), w, ExecutionInitiator.Mcp, Args(before));
        slotBefore.Images.Should().BeEmpty();
        old.GetProperty("framesNote").GetString().Should().Be("Pictures of this output aren't available here.");

        if (byEvent) { return; }
        AssistantToolImages.Slot slotAfter = AssistantToolImages.Begin();
        await LookAs(Tools(w, new RecordingVision("Described.")), w, ExecutionInitiator.Mcp, Args(after));
        slotAfter.Images.Should().NotBeEmpty("a file made after the marker still returns its frames");
        AssistantToolImages.Slot slotUpload = AssistantToolImages.Begin();
        await LookAs(Tools(w, new RecordingVision("Described.")), w, ExecutionInitiator.Mcp, Args(upload));
        slotUpload.Images.Should().NotBeEmpty("the customer's own upload is not an engine output");
    }

    [Fact]
    public async Task In_an_avatar_project_frames_need_the_call_to_say_allowMediaEgress_and_the_rule_to_grant_it()
    {
        using OutputsWorld w = new();
        WithVision();
        AddStills(w, [0, 1]);
        w.Db.ProjectAvatars.Add(new ProjectAvatar { Id = Guid.NewGuid(), ProjectId = w.Project.Id, ConsentAttestedAt = DateTime.UtcNow, ConsentAttestedByUserId = w.UserId });
        w.Db.SaveChanges();
        var granted = new Mock<ReelBolt.Inference.Api.Services.Avatars.IMediaEgressCallPermission>();
        granted.Setup(g => g.GrantorAsync(It.IsAny<ReelBolt.Inference.Api.Services.Avatars.MediaEgressCall>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("mcp");
        var denied = new Mock<ReelBolt.Inference.Api.Services.Avatars.IMediaEgressCallPermission>();
        denied.Setup(g => g.GrantorAsync(It.IsAny<ReelBolt.Inference.Api.Services.Avatars.MediaEgressCall>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string?)null);

        // The switch alone (no argument): nothing is sent, and the rule is not even asked.
        AssistantToolImages.Slot noArg = AssistantToolImages.Begin();
        await LookAs(Tools(w, new RecordingVision("x"), mediaEgress: granted.Object), w, ExecutionInitiator.Mcp, ("outputId", w.Render.Id));
        noArg.Images.Should().BeEmpty();
        granted.Verify(g => g.GrantorAsync(It.IsAny<ReelBolt.Inference.Api.Services.Avatars.MediaEgressCall>(), It.IsAny<CancellationToken>()), Times.Never);

        // The argument without the user's switch: nothing is sent.
        AssistantToolImages.Slot noSwitch = AssistantToolImages.Begin();
        await LookAs(Tools(w, new RecordingVision("x"), mediaEgress: denied.Object), w, ExecutionInitiator.Mcp, ("outputId", w.Render.Id), ("allowMediaEgress", true));
        noSwitch.Images.Should().BeEmpty();

        // Both: the frames go, and the rule was asked on its own surface.
        AssistantToolImages.Slot both = AssistantToolImages.Begin();
        await LookAs(Tools(w, new RecordingVision("x"), mediaEgress: granted.Object), w, ExecutionInitiator.Mcp, ("outputId", w.Render.Id), ("allowMediaEgress", true));
        both.Images.Should().HaveCount(2);
        granted.Verify(g => g.GrantorAsync(
            It.Is<ReelBolt.Inference.Api.Services.Avatars.MediaEgressCall>(c => c.Surface == ReelBolt.Inference.Api.Services.Avatars.MediaEgressSurface.OutputLook),
            It.IsAny<CancellationToken>()), Times.Once, "the vision gate asks first, on its own surface");
        granted.Verify(g => g.GrantorAsync(
            It.Is<ReelBolt.Inference.Api.Services.Avatars.MediaEgressCall>(c => c.Surface == ReelBolt.Inference.Api.Services.Avatars.MediaEgressSurface.OutputFrames
                && c.Via == ReelBolt.Inference.Api.Services.Avatars.MediaEgressVia.Mcp),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task A_picture_larger_than_the_frame_size_is_not_sent_to_the_assistant_and_the_note_is_honest_without_vision()
    {
        using OutputsWorld w = new();
        ProjectFile big = AddMadeFile(w, "big.jpg", "image/jpeg", null, engineMade: false);
        // A JPEG header declaring 3000 x 2000.
        w.Storage.Objects[big.StorageKey] = [0xFF, 0xD8, 0xFF, 0xC0, 0x00, 0x11, 0x08, 0x07, 0xD0, 0x0B, 0xB8, 0x03, 0x01, 0x22, 0x00, 0x02, 0x11, 0x01, 0x03, 0x11, 0x01, 0xFF, 0xD9];
        AssistantToolImages.Slot slot = AssistantToolImages.Begin();

        JsonElement r = await LookAs(Tools(w, new RecordingVision("x")), w, ExecutionInitiator.Mcp, ("outputId", big.Id));

        slot.Images.Should().BeEmpty();
        r.GetProperty("describeNote").GetString().Should().Contain("no frames were returned");
        r.TryGetProperty("framesReturned", out _).Should().BeFalse();
    }

    [Fact]
    public void The_image_slot_stops_at_its_byte_bound_and_a_closed_slot_drops_offers()
    {
        AssistantToolImages.Slot slot = AssistantToolImages.Begin();
        AssistantToolImages.Offer(new byte[600_000]).Should().BeTrue();
        AssistantToolImages.Offer(new byte[400_000]).Should().BeFalse("over the total byte bound");
        slot.Images.Should().ContainSingle();
    }

    // ---------------------------------------------------------------- pending

    [Fact]
    public async Task Without_stills_the_look_asks_for_them_once_and_says_pending()
    {
        using OutputsWorld w = new();
        WithVision();
        var vision = new RecordingVision("unused");

        JsonElement r = await Look(Tools(w, vision), w, ("outputId", w.Render.Id));

        r.GetProperty("status").GetString().Should().Be("pending");
        r.GetProperty("retryAfterSeconds").GetInt32().Should().Be(10);
        MediaDerivativesRequested request = _published.Should().ContainSingle().Subject;
        request.Kinds.Should().Equal(MediaDerivativeKind.Stills);
        request.SourceRef.Should().Be(new MediaSourceRef(MediaSourceKind.StepResult, w.Render.Id));
        request.SourceStorageKey.Should().Be(w.RenderKey);
        (request.StillTimesSec ?? []).Should().BeEmpty("no times asked: the evenly spaced set");
        vision.Sent.Should().BeEmpty("nothing is sent to the model until the stills exist");
        AssertNoStorageSecrets(w, r.GetRawText());
    }

    [Fact]
    public async Task Asking_at_times_with_only_the_even_set_requests_those_times()
    {
        using OutputsWorld w = new();
        WithVision();
        AddStills(w, [0, 5.5, 11]);

        JsonElement r = await Look(Tools(w, new RecordingVision("unused")), w,
            ("outputId", w.Render.Id), ("atSeconds", new[] { 12.04, 3.0 }));

        r.GetProperty("status").GetString().Should().Be("pending");
        _published.Should().ContainSingle().Which.StillTimesSec.Should().Equal(3.0, 12.0);
    }

    // ---------------------------------------------------------------- S-74: the stills ask is bounded

    /// <summary>
    /// S-74: the times are clamped to the source's own length BEFORE they are keyed on, so asking at 70 s and 80 s of
    /// a 61.2 s render is one ask for the last frame, not two extractions over the same pixels — and the answer says
    /// how long the video is and which times it read as what.
    /// </summary>
    [Fact]
    public async Task Times_beyond_the_video_are_clamped_to_its_length_and_the_answer_states_it()
    {
        using OutputsWorld w = new();
        WithVision();

        JsonElement r = await Look(Tools(w, new RecordingVision("unused")), w,
            ("outputId", w.Render.Id), ("atSeconds", new[] { 70.0, 80.0 }));

        r.GetProperty("status").GetString().Should().Be("pending");
        r.GetProperty("durationSec").GetDouble().Should().Be(61.2, "the render reports outputDurationSec");
        JsonElement[] clamped = [.. r.GetProperty("clampedTimes").EnumerateArray()];
        clamped.Should().HaveCount(2);
        clamped.Select(c => c.GetProperty("used").GetDouble()).Should().AllBeEquivalentTo(61.2);
        r.GetProperty("message").GetString().Should().Contain("61.2 s");

        MediaDerivativesRequested request = _published.Should().ContainSingle().Subject;
        request.StillTimesSec.Should().Equal([61.2], "both out-of-range times are the last frame, once");
    }

    /// <summary>
    /// S-74: a set already extracted for one out-of-range ask answers a DIFFERENT out-of-range ask, because both are
    /// the same clamped set — so the pixels are reused instead of a second extraction being minted for them.
    /// </summary>
    [Fact]
    public async Task A_clamped_ask_matches_the_set_already_extracted_for_another_out_of_range_time()
    {
        using OutputsWorld w = new();
        WithVision();
        AddStills(w, [61.2], requestedMs: [61200]);
        var vision = new RecordingVision("The last frame.");

        JsonElement r = await Look(Tools(w, vision), w, ("outputId", w.Render.Id), ("atSeconds", new[] { 999.0 }));

        r.GetProperty("answer").GetString().Should().Be("The last frame.");
        r.GetProperty("lookedAt").EnumerateArray().Single().GetProperty("atSec").GetDouble().Should().Be(61.2);
        _published.Should().BeEmpty("the set taken at the clamped time IS the ask");
        vision.Images.Should().ContainSingle();
    }

    /// <summary>
    /// S-74: the same ask made twice while the extraction is still in flight publishes ONE request — the second call
    /// reads as pending too, which is what it would have got anyway — while a genuinely different ask still publishes.
    /// </summary>
    [Fact]
    public async Task An_identical_ask_while_the_stills_are_in_flight_publishes_nothing_again()
    {
        using OutputsWorld w = new();
        WithVision();
        AssistantOutputTools tools = Tools(w, new RecordingVision("unused"));

        JsonElement first = await Look(tools, w, ("outputId", w.Render.Id), ("atSeconds", new[] { 5.0, 10.0 }));
        JsonElement second = await Look(tools, w, ("outputId", w.Render.Id), ("atSeconds", new[] { 10.04, 5.0 }));
        JsonElement other = await Look(tools, w, ("outputId", w.Render.Id), ("atSeconds", new[] { 30.0 }));

        first.GetProperty("status").GetString().Should().Be("pending");
        second.GetProperty("status").GetString().Should().Be("pending");
        other.GetProperty("status").GetString().Should().Be("pending");
        _published.Should().HaveCount(2, "the identical ask is deduped; the different one is a new extraction");
        _published[0].StillTimesSec.Should().Equal(5.0, 10.0);
        _published[1].StillTimesSec.Should().Equal(30.0);
    }

    /// <summary>
    /// S-74: one caller may start a bounded number of extractions in the window; past it the tool refuses plainly
    /// (nothing is published, so nothing is spent) instead of driving unbounded engine work from a free tool.
    /// </summary>
    [Fact]
    public async Task A_caller_past_its_window_bound_is_refused_and_publishes_nothing()
    {
        using OutputsWorld w = new();
        WithVision();
        AssistantOutputTools tools = Tools(w, new RecordingVision("unused"));

        for (int i = 0; i < StillsExtractionGate.MaxRequestsPerUserPerWindow; i++)
        {
            JsonElement ok = await Look(tools, w, ("outputId", w.Render.Id), ("atSeconds", new[] { i * 0.5 }));
            ok.GetProperty("status").GetString().Should().Be("pending");
        }

        JsonElement refused = await Look(tools, w, ("outputId", w.Render.Id), ("atSeconds", new[] { 59.5 }));

        refused.GetProperty("code").GetString().Should().Be("STILLS_REQUEST_BUDGET_EXHAUSTED");
        refused.GetProperty("error").GetString().Should().Contain("limit for one person");
        refused.GetProperty("retryAfterSeconds").GetInt32().Should().Be((int)StillsExtractionGate.Window.TotalSeconds);
        _published.Should().HaveCount(StillsExtractionGate.MaxRequestsPerUserPerWindow);

        // The window is rolling, not permanent: once it has passed the caller asks again normally.
        w.Clock.Now = OutputsWorld.Now + StillsExtractionGate.Window + TimeSpan.FromSeconds(1);
        JsonElement again = await Look(tools, w, ("outputId", w.Render.Id), ("atSeconds", new[] { 59.5 }));
        again.GetProperty("status").GetString().Should().Be("pending");
        _published.Should().HaveCount(StillsExtractionGate.MaxRequestsPerUserPerWindow + 1);
    }

    // ---------------------------------------------------------------- ready

    [Fact]
    public async Task With_stills_the_vision_model_gets_at_most_six_images_a_legend_and_the_default_question()
    {
        using OutputsWorld w = new();
        WithVision();
        AddStills(w, [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11]);
        var vision = new RecordingVision("A title card; the word 'LAUNCH' is cut off at the right edge.");

        JsonElement r = await Look(Tools(w, vision), w, ("outputId", w.Render.Id));

        vision.Images.Should().HaveCount(6);
        vision.Images.Should().OnlyContain(i => i.MediaType == "image/jpeg");
        vision.Text.Should().Contain(AssistantOutputTools.DefaultLookOutputQuestion);
        vision.Text.Should().Contain("image 1 = 0.0 s").And.Contain("image 6 = 11.0 s");
        vision.Options.Should().ContainSingle().Which!.MaxOutputTokens.Should().Be(1024);

        r.GetProperty("projectName").GetString().Should().Be("Launch Promo");
        r.GetProperty("output").GetProperty("id").GetGuid().Should().Be(w.Render.Id);
        r.GetProperty("output").GetProperty("name").GetString().Should().Be("final-cut.mp4");
        JsonElement[] looked = [.. r.GetProperty("lookedAt").EnumerateArray()];
        looked.Should().HaveCount(6);
        looked[0].GetProperty("index").GetInt32().Should().Be(1);
        looked[0].GetProperty("atSec").GetDouble().Should().Be(0);
        looked[5].GetProperty("atSec").GetDouble().Should().Be(11);
        r.GetProperty("model").GetString().Should().Be("gpt-4o");
        r.GetProperty("answer").GetString().Should().Contain("cut off");
        r.GetProperty("truncated").GetBoolean().Should().BeFalse();
        _published.Should().BeEmpty();
        AssertNoStorageSecrets(w, r.GetRawText());
    }

    [Fact]
    public async Task Asking_at_times_uses_the_set_taken_at_those_times_and_the_question_asked()
    {
        using OutputsWorld w = new();
        WithVision();
        AddStills(w, [0, 6, 12]);
        AddStills(w, [3, 12], requestedMs: [3000, 12000]);
        var vision = new RecordingVision("Two frames.");

        JsonElement r = await Look(Tools(w, vision), w,
            ("outputId", w.Render.Id), ("atSeconds", new[] { 12.0, 3.0 }), ("question", "Is the logo visible?"));

        vision.Images.Should().HaveCount(2);
        vision.Text.Should().Contain("Is the logo visible?").And.Contain("image 1 = 3.0 s").And.Contain("image 2 = 12.0 s");
        r.GetProperty("lookedAt").EnumerateArray().Select(e => e.GetProperty("atSec").GetDouble()).Should().Equal(3, 12);
        _published.Should().BeEmpty();
    }

    [Fact]
    public async Task A_long_answer_is_capped_and_flagged()
    {
        using OutputsWorld w = new();
        WithVision();
        AddStills(w, [0]);

        JsonElement r = await Look(Tools(w, new RecordingVision(new string('x', 5000))), w, ("outputId", w.Render.Id));

        r.GetProperty("answer").GetString().Should().HaveLength(3000);
        r.GetProperty("truncated").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task An_image_file_is_sent_directly()
    {
        using OutputsWorld w = new();
        WithVision();
        string imageKey = $"projects/{w.Project.Id}/userFiles/{Guid.NewGuid()}.png";
        var image = new ProjectFile
        {
            Id = Guid.NewGuid(),
            ProjectId = w.Project.Id,
            OriginalFileName = "poster.png",
            OriginalPath = "poster.png",
            Category = "userFiles",
            StorageKey = imageKey,
            StorageBucket = OutputsWorld.Bucket,
            MimeType = "image/png",
            SizeBytes = 8
        };
        w.Db.ProjectFiles.Add(image);
        w.Db.SaveChanges();
        w.Storage.Objects[imageKey] = Encoding.UTF8.GetBytes("png-body");
        var vision = new RecordingVision("A poster.");

        JsonElement r = await Look(Tools(w, vision), w, ("outputId", image.Id));

        vision.Images.Should().ContainSingle().Which.MediaType.Should().Be("image/png");
        r.GetProperty("output").GetProperty("name").GetString().Should().Be("poster.png");
        r.GetProperty("lookedAt").EnumerateArray().Should().ContainSingle();
        _published.Should().BeEmpty();
        AssertNoStorageSecrets(w, r.GetRawText());
    }

    // ---------------------------------------------------------------- bounds (C1, S-76)

    /// <summary>A PNG whose IHDR declares <paramref name="width"/> x <paramref name="height"/> (the body is not a real image).</summary>
    private static byte[] PngHeader(int width, int height)
    {
        byte[] b = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R',
            (byte)(width >> 24), (byte)(width >> 16), (byte)(width >> 8), (byte)width,
            (byte)(height >> 24), (byte)(height >> 16), (byte)(height >> 8), (byte)height, 8, 6, 0, 0, 0, 0, 0, 0, 0];
        return b;
    }

    private static ProjectFile AddImage(OutputsWorld w, byte[] body, string name = "poster.png")
    {
        string imageKey = $"projects/{w.Project.Id}/userFiles/{Guid.NewGuid()}.png";
        var image = new ProjectFile
        {
            Id = Guid.NewGuid(),
            ProjectId = w.Project.Id,
            OriginalFileName = name,
            OriginalPath = name,
            Category = "userFiles",
            StorageKey = imageKey,
            StorageBucket = OutputsWorld.Bucket,
            MimeType = "image/png",
            SizeBytes = body.Length
        };
        w.Db.ProjectFiles.Add(image);
        w.Db.SaveChanges();
        w.Storage.Objects[imageKey] = body;
        return image;
    }

    [Fact]
    public async Task An_image_over_the_look_pixel_cap_is_refused_and_nothing_is_sent()
    {
        using OutputsWorld w = new();
        WithVision();
        ProjectFile huge = AddImage(w, PngHeader(8000, 6000)); // 48 MP > MaxLookPixels
        var vision = new RecordingVision("unused");

        JsonElement r = await Look(Tools(w, vision), w, ("outputId", huge.Id));

        r.GetProperty("error").GetString().Should().Contain("too large").And.Contain("megapixels");
        vision.Sent.Should().BeEmpty();
    }

    [Fact]
    public async Task An_image_within_the_cap_is_still_sent()
    {
        using OutputsWorld w = new();
        WithVision();
        ProjectFile ok = AddImage(w, PngHeader(1920, 1080));
        var vision = new RecordingVision("A poster.");

        JsonElement r = await Look(Tools(w, vision), w, ("outputId", ok.Id));

        r.GetProperty("answer").GetString().Should().Be("A poster.");
        vision.Images.Should().ContainSingle();
    }

    [Fact]
    public async Task A_question_over_the_length_cap_is_refused_before_anything_is_requested_or_sent()
    {
        using OutputsWorld w = new();
        WithVision();
        var vision = new RecordingVision("unused");

        JsonElement r = await Look(Tools(w, vision), w,
            ("outputId", w.Render.Id), ("question", new string('q', AssistantOutputTools.MaxLookQuestionChars + 1)));

        r.GetProperty("error").GetString().Should().Contain(AssistantOutputTools.MaxLookQuestionChars.ToString(System.Globalization.CultureInfo.InvariantCulture));
        vision.Sent.Should().BeEmpty();
        _published.Should().BeEmpty();
    }

    [Fact]
    public async Task The_sizer_reports_what_the_look_will_send()
    {
        using OutputsWorld w = new();
        AssistantOutputTools tools = Tools(w, null);
        var context = new AssistantToolContext(w.UserId, w.Project.Id);
        ProjectFile image = AddImage(w, PngHeader(10, 10));

        LookOutputSizing? even = await tools.SizeLookOutputAsync(new Dictionary<string, object?> { ["outputId"] = w.Render.Id }, context, CancellationToken.None);
        LookOutputSizing? timed = await tools.SizeLookOutputAsync(new Dictionary<string, object?>
        {
            ["outputId"] = w.Render.Id.ToString(),
            ["atSeconds"] = JsonDocument.Parse("[1, 2.5]").RootElement,
            ["question"] = "Is it ok?"
        }, context, CancellationToken.None);
        LookOutputSizing? picture = await tools.SizeLookOutputAsync(new Dictionary<string, object?> { ["outputId"] = image.Id }, context, CancellationToken.None);
        (Project _, WorkflowStepResult theirs) = w.AddForeignProject();
        LookOutputSizing? foreign = await tools.SizeLookOutputAsync(new Dictionary<string, object?> { ["outputId"] = theirs.Id }, context, CancellationToken.None);

        (even!.Images, even.PixelsPerImage).Should().Be((AssistantOutputTools.MaxLookImages, AssistantOutputTools.MaxStillPixels));
        even.PromptChars.Should().BeGreaterThan(AssistantOutputTools.DefaultLookOutputQuestion.Length + "final-cut.mp4".Length);
        (timed!.Images, timed.PixelsPerImage).Should().Be((2, AssistantOutputTools.MaxStillPixels));
        timed.PromptChars.Should().BeLessThan(even.PromptChars, "a short question and two images");
        (picture!.Images, picture.PixelsPerImage).Should().Be((1, 100L), "an image is sized from its header");
        foreign.Should().BeNull();
    }

    // ---------------------------------------------------------------- S-75: the tool boundary

    /// <summary>
    /// S-75: the vision call, the stills lookup and the source lookup all fail sometimes, and an exception's own text
    /// names internal hosts and storage keys. The tool answers ONE fixed sentence with its own code, and the detail is
    /// logged server-side — never in the answer, never in the model's input.
    /// </summary>
    [Fact]
    public async Task A_vision_call_that_fails_answers_a_fixed_sentence_and_logs_the_detail()
    {
        using OutputsWorld w = new();
        WithVision();
        AddStills(w, [0, 5]);
        var logger = new RecordingLogger();
        var publish = new Mock<IPublishEndpoint>();
        var access = TestTenancy.Access(w.Db, new OutputsUser(w.UserId, w.OrgId));
        var tools = new AssistantOutputTools(
            w.Db, _tokens, access, new OutputDescriber(w.Db, w.Storage, Links(w), publish.Object), w.Storage,
            Mock.Of<IStorageObjectCopier>(), publish.Object, new RecordingSummarizationQueue(), null, null,
            _resolver.Object, new FailingVision(), new StillsExtractionGate(w.Clock), logger);

        JsonElement r = await Look(tools, w, ("outputId", w.Render.Id));

        r.GetProperty("code").GetString().Should().Be("LOOK_AT_OUTPUT_FAILED");
        string error = r.GetProperty("error").GetString()!;
        error.Should().StartWith("The output could not be looked at just now");
        error.Should().NotContain("vision.internal").And.NotContain("projects/").And.NotContain("HttpRequestException")
            .And.NotContain("502");
        r.GetRawText().Should().NotContain("vision.internal");

        logger.Entries.Should().ContainSingle("one failure, one log line")
            .Which.Should().Contain(FailingVision.Detail, "the operator diagnoses it from the log");
    }

    // ---------------------------------------------------------------- refusals

    [Fact]
    public async Task Without_a_vision_service_it_refuses_plainly_and_publishes_nothing()
    {
        using OutputsWorld w = new();

        JsonElement r = await Look(Tools(w, new RecordingVision("unused")), w, ("outputId", w.Render.Id));

        r.GetProperty("error").GetString().Should().Contain("No vision service");
        _published.Should().BeEmpty();
    }

    [Fact]
    public async Task Another_organizations_output_is_refused_and_nothing_is_published_or_sent()
    {
        using OutputsWorld w = new();
        WithVision();
        (Project theirs, WorkflowStepResult theirRender) = w.AddForeignProject();
        var vision = new RecordingVision("unused");
        AssistantOutputTools tools = Tools(w, vision);

        (await Look(tools, w, ("outputId", theirRender.Id))).GetProperty("error").GetString().Should().Be("output not found");
        (await Look(tools, w, ("outputId", theirRender.Id), ("projectId", theirs.Id))).GetProperty("error").GetString()
            .Should().Be("project not found");
        _published.Should().BeEmpty();
        vision.Sent.Should().BeEmpty();
    }

    [Fact]
    public async Task Audio_is_refused_without_a_model_call()
    {
        using OutputsWorld w = new();
        WithVision();
        var vision = new RecordingVision("unused");

        JsonElement r = await Look(Tools(w, vision), w, ("outputId", w.File.Id));

        r.GetProperty("error").GetString().Should().NotBeNullOrWhiteSpace();
        vision.Sent.Should().BeEmpty();
        _published.Should().BeEmpty();
    }

    [Fact]
    public void The_look_is_offered_separately_with_its_caption_for_the_registering_ticket()
    {
        using OutputsWorld w = new();
        AssistantOutputTools tools = Tools(w, null);

        tools.GetTools(new AssistantToolContext(w.UserId)).Select(t => t.Name).Should().NotContain("LookAtOutput");
        tools.GetLookAtOutputTool(new AssistantToolContext(w.UserId)).Name.Should().Be("LookAtOutput");
        AssistantOutputTools.LookCaptions.Should().ContainKey("LookAtOutput");
    }

    // ---------------------------------------------------------------- GetOutput stills

    [Fact]
    public async Task GetOutput_lists_the_stills_as_signed_links_that_resolve_to_each_still()
    {
        using OutputsWorld w = new();
        AddStills(w, [0, 4.5]);
        AssistantOutputTools tools = Tools(w, null);

        JsonElement r = await Invoke(tools.GetTools(new AssistantToolContext(w.UserId, w.Project.Id)).Single(t => t.Name == "GetOutput"),
            ("outputId", w.Render.Id));

        JsonElement frames = r.GetProperty("frames");
        frames.GetProperty("status").GetString().Should().Be("ready");
        JsonElement[] stills = [.. frames.GetProperty("stills").EnumerateArray()];
        stills.Select(s => s.GetProperty("atSec").GetDouble()).Should().Equal(0, 4.5);
        AssertNoStorageSecrets(w, r.GetRawText());

        string url = stills[1].GetProperty("url").GetString()!;
        url.Should().StartWith("/api/v1/output-links/");
        Links(w).TryVerify(url[(url.LastIndexOf('/') + 1)..], w.Clock.Now, out OutputLinkClaims claims).Should().BeTrue();
        ResolvedOutputObject? resolved = await new OutputLinkResolver(w.Db, w.Storage).ResolveAsync(claims, CancellationToken.None);
        resolved!.StorageKey.Should().EndWith("/still-02.jpg");
        resolved.ContentType.Should().Be("image/jpeg");
    }

    // ---------------------------------------------------------------- avatar gate (media egress)

    private static void AddAvatar(OutputsWorld w, AvatarSubjectKind kind = AvatarSubjectKind.Person)
    {
        bool isObject = kind != AvatarSubjectKind.Person;
        w.Db.ProjectAvatars.Add(new ProjectAvatar
        {
            Id = Guid.NewGuid(),
            ProjectId = w.Project.Id,
            SubjectKind = kind,
            Name = "Anna",
            ConsentAttestedByUserId = w.UserId,
            ConsentAttestedAt = DateTime.UtcNow,
            ConsentSubjectAdult = !isObject,
            RetentionUntil = DateTime.UtcNow.AddDays(90),
            CreatedByUserId = w.UserId
        });
        w.Db.SaveChanges();
    }

    private static Task<JsonElement> LookAs(AssistantOutputTools tools, OutputsWorld w, ExecutionInitiator who, params (string Key, object? Value)[] args) =>
        Invoke(tools.GetLookAtOutputTool(new AssistantToolContext(w.UserId, w.Project.Id, Initiator: who, ChatApproved: who == ExecutionInitiator.Assistant)), args);

    private static Mock<IMediaEgressCallPermission> Grant(string? grantor)
    {
        var permission = new Mock<IMediaEgressCallPermission>();
        permission.Setup(p => p.GrantorAsync(It.IsAny<MediaEgressCall>(), It.IsAny<CancellationToken>()))
            .Returns(new ValueTask<string?>(grantor));
        return permission;
    }

    [Fact]
    public async Task An_avatar_project_without_consent_is_refused_in_plain_words_and_nothing_is_sent()
    {
        using OutputsWorld w = new();
        WithVision();
        AddAvatar(w);
        ProjectFile image = AddImage(w, Encoding.UTF8.GetBytes("png-body"));
        var vision = new RecordingVision("A poster.");

        JsonElement r = await Look(Tools(w, vision, mediaEgress: Grant("x").Object), w, ("outputId", image.Id));

        vision.Images.Should().BeEmpty();
        string error = r.GetProperty("error").GetString()!;
        error.Should().Contain("media consent").And.Contain("allowMediaEgress");
        error.Should().NotContain(w.Project.Id.ToString()).And.NotContain(image.Id.ToString());
    }

    [Fact]
    public async Task An_object_only_project_without_consent_is_refused_too()
    {
        using OutputsWorld w = new();
        WithVision();
        AddAvatar(w, AvatarSubjectKind.Object);
        ProjectFile image = AddImage(w, Encoding.UTF8.GetBytes("png-body"));
        var vision = new RecordingVision("A poster.");

        JsonElement r = await Look(Tools(w, vision, mediaEgress: Grant(null).Object), w, ("outputId", image.Id));

        vision.Images.Should().BeEmpty();
        r.TryGetProperty("error", out _).Should().BeTrue();
    }

    [Fact]
    public async Task An_avatar_project_with_recorded_consent_is_looked_at()
    {
        using OutputsWorld w = new();
        WithVision();
        AddAvatar(w);
        w.Project.SubjectMediaConsentAt = DateTime.UtcNow;
        w.Db.SaveChanges();
        ProjectFile image = AddImage(w, Encoding.UTF8.GetBytes("png-body"));
        var vision = new RecordingVision("A poster.");
        Mock<IMediaEgressCallPermission> none = Grant(null);

        JsonElement r = await Look(Tools(w, vision, mediaEgress: none.Object), w, ("outputId", image.Id));

        vision.Images.Should().ContainSingle();
        r.GetProperty("answer").GetString().Should().Be("A poster.");
        none.Verify(p => p.GrantorAsync(It.IsAny<MediaEgressCall>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task allowMediaEgress_with_a_grant_looks_and_asks_the_output_look_surface()
    {
        using OutputsWorld w = new();
        WithVision();
        AddAvatar(w);
        ProjectFile image = AddImage(w, Encoding.UTF8.GetBytes("png-body"));
        var vision = new RecordingVision("A poster.");
        Mock<IMediaEgressCallPermission> grant = Grant("mcp");

        JsonElement r = await LookAs(Tools(w, vision, mediaEgress: grant.Object), w, ExecutionInitiator.Mcp,
            ("outputId", image.Id), ("allowMediaEgress", true));

        vision.Images.Should().ContainSingle();
        r.GetProperty("answer").GetString().Should().Be("A poster.");
        grant.Verify(p => p.GrantorAsync(
            It.Is<MediaEgressCall>(c => c.Surface == MediaEgressSurface.OutputLook && c.Via == MediaEgressVia.Mcp && c.ProjectId == w.Project.Id),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task allowMediaEgress_without_a_grant_is_refused()
    {
        using OutputsWorld w = new();
        WithVision();
        AddAvatar(w);
        ProjectFile image = AddImage(w, Encoding.UTF8.GetBytes("png-body"));
        var vision = new RecordingVision("A poster.");

        JsonElement r = await Look(Tools(w, vision, mediaEgress: Grant(null).Object), w,
            ("outputId", image.Id), ("allowMediaEgress", true));

        vision.Images.Should().BeEmpty();
        r.GetProperty("error").GetString().Should().Contain("media consent");
    }

    [Fact]
    public async Task A_project_with_no_avatars_is_unchanged_and_never_asks_the_rule()
    {
        using OutputsWorld w = new();
        WithVision();
        ProjectFile image = AddImage(w, Encoding.UTF8.GetBytes("png-body"));
        var vision = new RecordingVision("A poster.");
        Mock<IMediaEgressCallPermission> none = Grant(null);

        JsonElement r = await Look(Tools(w, vision, mediaEgress: none.Object), w, ("outputId", image.Id));

        vision.Images.Should().ContainSingle();
        r.GetProperty("answer").GetString().Should().Be("A poster.");
        none.Verify(p => p.GrantorAsync(It.IsAny<MediaEgressCall>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task With_the_real_rule_chat_is_refused_without_a_card_and_mcp_follows_the_users_setting()
    {
        foreach ((ExecutionInitiator who, bool mcpOn, bool allowed) in new[]
                 {
                     (ExecutionInitiator.Assistant, true, false),
                     (ExecutionInitiator.Mcp, false, false),
                     (ExecutionInitiator.Mcp, true, true)
                 })
        {
            using OutputsWorld w = new();
            WithVision();
            AddAvatar(w);
            w.Db.ApplicationUsers.Single(u => u.Id == w.UserId).McpMediaEgressEnabled = mcpOn;
            w.Db.SaveChanges();
            ProjectFile image = AddImage(w, Encoding.UTF8.GetBytes("png-body"));
            var vision = new RecordingVision("A poster.");

            JsonElement r = await LookAs(Tools(w, vision, mediaEgress: new MediaEgressCallPermission(w.Db)), w, who,
                ("outputId", image.Id), ("allowMediaEgress", true));

            (vision.Images.Length == 1).Should().Be(allowed, $"{who} with the MCP setting {mcpOn}");
            r.TryGetProperty("error", out _).Should().Be(!allowed);
        }
    }
}
