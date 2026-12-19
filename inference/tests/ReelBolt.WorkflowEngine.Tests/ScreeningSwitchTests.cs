using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using ReelBolt.Inference.Api.Controllers.PublicApi;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Analysis;
using ReelBolt.Inference.Api.Services.Auth;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.Shared.Analysis;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.IntegrationEvents;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

public sealed class ScreeningSwitchTests : System.IDisposable
{
    private readonly InferenceApiDbContext _db = new(new DbContextOptionsBuilder<InferenceApiDbContext>()
        .UseInMemoryDatabase("screening-" + System.Guid.NewGuid()).Options);

    private readonly System.Guid _projectId = System.Guid.NewGuid();
    private string _mediaRef = "file:" + System.Guid.NewGuid();

    public void Dispose() => _db.Dispose();

    private void SeedMedia()
    {
        _db.Projects.Add(new Project { Id = _projectId, Name = "P", OwnerId = System.Guid.NewGuid(), OrganizationId = System.Guid.NewGuid(), CreatedAt = System.DateTime.UtcNow, UpdatedAt = System.DateTime.UtcNow });
        ProjectFile file = new()
        {
            Id = System.Guid.NewGuid(),
            ProjectId = _projectId,
            OriginalFileName = "talk.mp4",
            MimeType = "video/mp4",
            StorageKey = $"projects/{_projectId}/userFiles/talk.mp4",
            StorageBucket = "b",
            SizeBytes = 10,
            CsamStatus = CsamScanStatus.Clean
        };
        _db.ProjectFiles.Add(file);
        _db.MediaDerivatives.Add(new MediaDerivative
        {
            Id = System.Guid.NewGuid(),
            ProjectId = _projectId,
            SourceProjectFileId = file.Id,
            SourceKind = MediaSourceKind.ProjectFile,
            SourceStorageKey = file.StorageKey,
            CacheKey = System.Guid.NewGuid().ToString("N"),
            Kind = MediaDerivativeKind.Thumbnail,
            StorageKey = "x",
            StorageBucket = "b",
            SourceProbeJson = new MediaSourceProbe(90, 30, 1, 1920, 1080, "h264", "aac", "mp4", 2, 48000, null, true).ToJson()
        });
        _db.SaveChanges();
        _mediaRef = $"file:{file.Id}";
    }

    private IProjectAccessService Access(ProjectAccessOutcome outcome)
    {
        Mock<IProjectAccessService> access = new();
        Project? project = outcome == ProjectAccessOutcome.Found ? _db.Projects.Find(_projectId) : null;
        access.Setup(a => a.GetAsync(It.IsAny<System.Guid>(), It.IsAny<ProjectPermission>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProjectAccessResult(outcome, project));
        return access.Object;
    }

    private MediaAnalysisReader Reader(bool? enabled, ProjectAccessOutcome outcome = ProjectAccessOutcome.Found, IScreeningKindReader? fake = null) => new(
        _db, Access(outcome),
        enabled is null ? null : Options.Create(new ScreeningOptions { Enabled = enabled.Value }))
    {
        FindScreeningReader = kind => fake is not null && fake.Kind == kind?.Trim().ToLowerInvariant() ? fake : null
    };

    private sealed class FakeScreeningReader(string kind) : IScreeningKindReader
    {
        public string Kind => kind;

        public ScreeningReadContext? Seen { get; private set; }

        public Task<MediaAnalysisAnswer> ReadAsync(ScreeningReadContext context, CancellationToken ct)
        {
            Seen = context;
            return Task.FromResult(new MediaAnalysisAnswer(context.Query.MediaRef, kind, AnalysisAnswerStatus.Ready, null));
        }
    }

    [Fact]
    public void The_stored_kinds_are_unchanged_and_the_screening_kinds_are_a_separate_list()
    {
        MediaAnalysisKinds.All.Should().Equal("silence", "shots", "motion", "transcript", "beats", "events", "shot_look", "subtitle_track", "shot_captions");
        MediaAnalysisKinds.Screening.Should().Equal("screening", "audio", "transitions", "cutpoints", "text");
        MediaAnalysisKinds.ScreeningReadable.Should().Equal("shot_captions", "shot_look", "subtitle_track");
        MediaAnalysisKinds.All.Intersect(MediaAnalysisKinds.Screening).Should().BeEmpty();
    }

    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    public async Task A_screening_kind_is_refused_by_name_on_the_reader_while_off(bool? enabled)
    {
        SeedMedia();
        foreach (string kind in MediaAnalysisKinds.Screening)
        {
            MediaAnalysisAnswer answer = await Reader(enabled).GetMediaAnalysisAsync(_projectId, new(_mediaRef, kind));
            answer.Status.Should().Be(AnalysisAnswerStatus.Refused);
            answer.Code.Should().Be(ScreeningCodes.Disabled);
            answer.Items.Should().BeNull();
        }
    }

    [Fact]
    public async Task A_screening_kind_with_no_reader_answers_not_built_on_the_reader_while_on()
    {
        SeedMedia();
        foreach (string kind in MediaAnalysisKinds.Screening.Concat(MediaAnalysisKinds.ScreeningReadable))
        {
            MediaAnalysisAnswer answer = await Reader(true).GetMediaAnalysisAsync(_projectId, new(_mediaRef, kind));
            answer.Status.Should().Be(AnalysisAnswerStatus.Refused);
            answer.Code.Should().Be(ScreeningCodes.KindNotBuilt);
            answer.Items.Should().BeNull();
        }
    }

    [Theory]
    [InlineData("audio")]
    [InlineData("transitions")]
    [InlineData("cutpoints")]
    public async Task A_built_screening_kind_is_never_answered_as_not_built_while_on(string kind)
    {
        SeedMedia();
        MediaAnalysisReader reader = new(_db, Access(ProjectAccessOutcome.Found), Options.Create(new ScreeningOptions { Enabled = true }));

        MediaAnalysisAnswer answer = await reader.GetMediaAnalysisAsync(_projectId, new(_mediaRef, kind));

        ScreeningKindReaders.Find(kind).Should().NotBeNull();
        answer.Code.Should().NotBe(ScreeningCodes.KindNotBuilt);
        answer.Code.Should().NotBe(ScreeningCodes.Disabled);
    }

    [Fact]
    public async Task Reading_text_with_the_switch_on_answers_not_built_with_no_next_step_even_with_a_reader_registered()
    {
        SeedMedia();
        MediaAnalysisReader reader = new(_db, Access(ProjectAccessOutcome.Found), Options.Create(new ScreeningOptions { Enabled = true }))
        {
            FindScreeningReader = _ => new FakeScreeningReader(MediaAnalysisKinds.Text)
        };

        MediaAnalysisAnswer answer = await reader.GetMediaAnalysisAsync(_projectId, new(_mediaRef, MediaAnalysisKinds.Text));

        answer.Status.Should().Be(AnalysisAnswerStatus.Refused);
        answer.Code.Should().Be(ScreeningCodes.KindNotBuilt);
        answer.NextStep.Should().BeNull();
        answer.Items.Should().BeNull();
        ScreeningKindReaders.Find(MediaAnalysisKinds.Text).Should().BeNull();
        ScreeningGate.RefuseStart(MediaAnalysisKinds.Text, true, true)!.Code.Should().Be(ScreeningCodes.KindNotBuilt);
    }

    [Fact]
    public async Task The_stored_kind_names_the_reader_did_not_know_stay_unknown_while_off()
    {
        SeedMedia();
        foreach (string kind in MediaAnalysisKinds.ScreeningReadable)
        {
            MediaAnalysisAnswer answer = await Reader(false).GetMediaAnalysisAsync(_projectId, new(_mediaRef, kind));
            answer.Status.Should().Be(AnalysisAnswerStatus.Refused);
            answer.Code.Should().BeNull();
            answer.Note.Should().Contain("is not an analysis kind");
        }
    }

    [Theory]
    [InlineData(null, ProjectAccessOutcome.Forbidden)]
    [InlineData(false, ProjectAccessOutcome.Forbidden)]
    [InlineData(true, ProjectAccessOutcome.Forbidden)]
    [InlineData(null, ProjectAccessOutcome.NotFound)]
    [InlineData(false, ProjectAccessOutcome.NotFound)]
    [InlineData(true, ProjectAccessOutcome.NotFound)]
    public async Task A_caller_without_access_gets_the_answer_an_existing_kind_gets_for_a_screening_kind(bool? enabled, ProjectAccessOutcome outcome)
    {
        SeedMedia();
        FakeScreeningReader fake = new(MediaAnalysisKinds.Audio);
        MediaAnalysisAnswer existing = await Reader(enabled, outcome, fake).GetMediaAnalysisAsync(_projectId, new(_mediaRef, "shots"));

        foreach (string kind in MediaAnalysisKinds.Screening.Concat(enabled == true ? MediaAnalysisKinds.ScreeningReadable : []))
        {
            MediaAnalysisAnswer answer = await Reader(enabled, outcome, fake).GetMediaAnalysisAsync(_projectId, new(_mediaRef, kind));

            answer.Status.Should().Be(existing.Status, kind);
            answer.Note.Should().Be(existing.Note, kind);
            answer.Code.Should().BeNull(kind);
            answer.Items.Should().BeNull(kind);
        }

        fake.Seen.Should().BeNull("a reader is never called before access is opened");
    }

    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_member_asking_for_media_the_project_does_not_have_gets_the_answer_an_existing_kind_gets(bool? enabled)
    {
        SeedMedia();
        MediaAnalysisQuery Absent(string kind) => new("file:" + System.Guid.NewGuid(), kind);
        MediaAnalysisAnswer existing = await Reader(enabled).GetMediaAnalysisAsync(_projectId, Absent("shots"));

        foreach (string kind in MediaAnalysisKinds.Screening)
        {
            MediaAnalysisAnswer answer = await Reader(enabled).GetMediaAnalysisAsync(_projectId, Absent(kind));

            answer.Status.Should().Be(existing.Status, kind);
            answer.Note.Should().Be(existing.Note, kind);
            answer.Code.Should().BeNull(kind);
        }
    }

    [Fact]
    public async Task A_screening_reader_is_handed_the_access_that_was_already_opened()
    {
        SeedMedia();
        FakeScreeningReader fake = new(MediaAnalysisKinds.Audio);

        MediaAnalysisAnswer answer = await Reader(true, fake: fake).GetMediaAnalysisAsync(_projectId, new(_mediaRef, " Audio "));

        answer.Status.Should().Be(AnalysisAnswerStatus.Ready);
        fake.Seen.Should().NotBeNull();
        fake.Seen!.ProjectId.Should().Be(_projectId);
        fake.Seen.Opened.Source.FileId.Should().NotBeNull();
        fake.Seen.Opened.OrganizationId.Should().NotBe(System.Guid.Empty);
    }

    [Fact]
    public async Task A_screening_reader_is_never_called_while_the_switch_is_off()
    {
        SeedMedia();
        FakeScreeningReader fake = new(MediaAnalysisKinds.Audio);

        MediaAnalysisAnswer answer = await Reader(false, fake: fake).GetMediaAnalysisAsync(_projectId, new(_mediaRef, MediaAnalysisKinds.Audio));

        answer.Code.Should().Be(ScreeningCodes.Disabled);
        fake.Seen.Should().BeNull();
    }

    [Fact]
    public void A_metered_screening_kind_is_metered_only_while_the_switch_is_on_and_no_other_answer_changes()
    {
        string[] metered = [MediaAnalysisKinds.Audio];

        MediaAnalysisKinds.IsMetered(MediaAnalysisKinds.Audio, true, metered).Should().BeTrue();
        MediaAnalysisKinds.IsMetered(MediaAnalysisKinds.Audio, false, metered).Should().BeFalse();
        MediaAnalysisKinds.IsMetered(MediaAnalysisKinds.Cutpoints, true, metered).Should().BeFalse();
        foreach (string kind in MediaAnalysisKinds.All.Concat(MediaAnalysisKinds.Screening))
        {
            MediaAnalysisKinds.IsMetered(kind, false, metered).Should().Be(MediaAnalysisKinds.IsMetered(kind), kind);
            MediaAnalysisKinds.IsMetered(kind, true, []).Should().Be(MediaAnalysisKinds.IsMetered(kind), kind);
        }

        MediaAnalysisKinds.MeteredScreening.Should().OnlyContain(k => MediaAnalysisKinds.IsScreening(k));
    }

    [Fact]
    public void The_switch_reads_only_true_and_never_throws()
    {
        foreach (string? off in new[] { null, "", " ", "1", "yes", "on", "false", "0", "truee", "t" })
            ScreeningOptions.ParseEnabled(off).Should().BeFalse(off);
        foreach (string on in new[] { "true", "TRUE", "True", " true ", "\ttrue\n" })
            ScreeningOptions.ParseEnabled(on).Should().BeTrue(on);
    }

    [Theory]
    [InlineData("true")]
    [InlineData("True")]
    [InlineData(" TRUE ")]
    [InlineData("false")]
    [InlineData("")]
    [InlineData("1")]
    [InlineData("yes")]
    public void The_hosted_services_read_the_switch_value_like_the_local_engine(string value)
    {
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string> { ["MediaAnalysis:Screening:Enabled"] = value })
            .Build();
        ServiceCollection services = new();
        services.AddScreeningSwitch(configuration);
        using ServiceProvider provider = services.BuildServiceProvider();

        bool hosted = false;
        System.Action read = () => hosted = provider.GetRequiredService<IOptions<ScreeningOptions>>().Value.Enabled;

        read.Should().NotThrow("the value '{0}' must not break every analysis route", value);
        hosted.Should().Be(ScreeningOptions.ParseEnabled(value));
    }

    [Fact]
    public async Task The_container_builds_the_reader_with_the_switch()
    {
        SeedMedia();
        ServiceCollection services = new();
        services.Configure<ScreeningOptions>(o => o.Enabled = true);
        services.AddScoped(_ => _db);
        services.AddScoped(_ => Access(ProjectAccessOutcome.Found));
        services.AddScoped<MediaAnalysisReader>();
        using ServiceProvider provider = services.BuildServiceProvider();
        using IServiceScope scope = provider.CreateScope();

        MediaAnalysisAnswer answer = await scope.ServiceProvider.GetRequiredService<MediaAnalysisReader>()
            .GetMediaAnalysisAsync(_projectId, new(_mediaRef, MediaAnalysisKinds.Text));

        answer.Code.Should().NotBe(ScreeningCodes.Disabled);
    }

    [Theory]
    [InlineData(false, "screening_disabled")]
    [InlineData(true, "screening_kind_not_built")]
    public async Task The_public_api_answers_a_screening_kind_with_a_409_and_its_code(bool enabled, string code)
    {
        SeedMedia();
        PublicMediaController controller = new(Access(ProjectAccessOutcome.Found), Reader(enabled), null!, null!);

        foreach (string kind in MediaAnalysisKinds.Screening)
        {
            ActionResult result = await controller.GetAnalysis(_projectId, _mediaRef, kind, null, null, null, null, default);

            ObjectResult error = result.Should().BeAssignableTo<ObjectResult>().Subject;
            error.StatusCode.Should().Be(409);
            JsonSerializer.Serialize(error.Value).Should().Contain(code);
        }
    }

    [Fact]
    public void The_seams_register_exactly_the_implementations_found_and_find_only_those_kinds()
    {
        ServiceCollection services = new();
        System.Action register = () => services.AddScreeningProducers();

        register.Should().NotThrow();
        services.Should().HaveCount(ScreeningHandlers.TypesOf<IScreeningProducer>(typeof(IScreeningProducer).Assembly).Count);
        services.Should().OnlyContain(d => d.ServiceType == typeof(IScreeningProducer) && d.Lifetime == ServiceLifetime.Singleton);

        HashSet<string> readable = ScreeningHandlers.Create<IScreeningKindReader>(typeof(IScreeningKindReader).Assembly).Select(r => r.Kind).ToHashSet();
        foreach (string kind in MediaAnalysisKinds.Screening.Concat(MediaAnalysisKinds.ScreeningReadable))
            (ScreeningKindReaders.Find(kind) is not null).Should().Be(readable.Contains(kind) && !ScreeningGate.IsUnbuilt(kind), kind);
    }
}
