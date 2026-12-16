#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using ReelBolt.Inference.Api.Controllers;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.DeviceCloud;
using ReelBolt.Inference.Api.Services.FolderSync;
using ReelBolt.Inference.Api.Services.Storage;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Inference;
using ReelBolt.Shared.Moderation;
using ReelBolt.Shared.Tenancy;
using ReelBolt.WorkflowEngine.Tests.Billing;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.DeviceCloud;

/// <summary>The hosted device cloud contract (plan "Hosted (cloud-api)") checked at the controller and across worker restarts and races.</summary>
public class DeviceCloudContractTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task Start_refuses_an_acceptance_that_only_covers_an_older_lower_estimate()
    {
        long price = 4_000;
        Fixture f = new(new FakeNonWorkflowCharges { AvailableMillis = 100_000, EstimateBy = _ => price });
        DeviceCloudEstimateResponse estimate = (await f.Service().EstimateSpeechAsync(
            f.Device, new SpeechRequestBody("Hello there", null, null, null), CancellationToken.None)).Value!;

        price = 6_000;
        DeviceCloudRefusal refusal = (await f.Service().StartSpeechAsync(
            f.Device, new SpeechStartBody("Hello there", null, null, null, estimate.Credits), CancellationToken.None)).Refusal!;

        estimate.Credits.Should().Be(4);
        refusal.Status.Should().Be(409);
        refusal.Code.Should().Be("ESTIMATE_NOT_ACCEPTED");
        refusal.Extra!["credits"].Should().Be(6.0);
        f.Charges.Holds.Should().BeEmpty();
        (await f.Db.DeviceCloudJobs.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Start_holds_the_credits_and_queues_the_job_without_calling_any_provider()
    {
        Fixture f = new();

        await f.Service().StartSpeechAsync(f.Device, new SpeechStartBody("Hello there", null, null, null, 4), CancellationToken.None);
        await f.Service().StartVideoAsync(f.Device, new VideoStartBody("A boat", 5, "720p", "16:9", 4), CancellationToken.None);

        f.Charges.Holds.Should().HaveCount(2);
        (await f.Db.DeviceCloudJobs.Select(j => j.State).ToListAsync()).Should().Equal("queued", "queued");
        (await f.Db.DeviceCloudJobs.AllAsync(j => j.HoldReservationId != null)).Should().BeTrue();
        f.SpeechClient.Verify(c => c.SynthesizeAsync(It.IsAny<SpeechRequest>(), It.IsAny<CancellationToken>()), Times.Never);
        f.VideoClient.Verify(c => c.SubmitAsync(It.IsAny<VideoGenerationRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task A_speech_job_left_running_by_a_crashed_worker_is_failed_as_interrupted_after_the_restart_and_settled_once()
    {
        Fixture f = new();
        Guid jobId = (await f.Service().StartSpeechAsync(
            f.Device, new SpeechStartBody("Hello there", null, null, null, 4), CancellationToken.None)).Value!.JobId;
        DeviceCloudJob stranded = await f.Db.DeviceCloudJobs.SingleAsync();
        stranded.State = DeviceCloudJobStates.Running;
        stranded.RemoteJobId = DeviceCloudJobStates.ProviderCallMarker;
        await f.Db.SaveChangesAsync();

        await using InferenceApiDbContext restarted = f.OtherContext();
        await f.Processor(restarted).StepAsync(jobId, CancellationToken.None);
        await f.Processor(f.OtherContext()).StepAsync(jobId, CancellationToken.None);

        DeviceCloudJob settled = await f.OtherContext().DeviceCloudJobs.SingleAsync();
        settled.State.Should().Be("failed");
        settled.ErrorCode.Should().Be("CLOUD_JOB_INTERRUPTED");
        settled.CreditsChargedMillis.Should().Be(settled.HoldMillis);
        f.SpeechClient.Verify(c => c.SynthesizeAsync(It.IsAny<SpeechRequest>(), It.IsAny<CancellationToken>()), Times.Never);
        f.Charges.Settled.Should().ContainSingle().Which.ActualMillis.Should().Be(4_000);
        f.Charges.Released.Should().BeEmpty();
    }

    [Fact]
    public async Task A_submitted_video_is_polled_not_resubmitted_after_a_restart()
    {
        Fixture f = new();
        Guid jobId = (await f.Service().StartVideoAsync(
            f.Device, new VideoStartBody("A boat", 5, "720p", "16:9", 4), CancellationToken.None)).Value!.JobId;
        await f.Processor().StepAsync(jobId, CancellationToken.None);

        f.Poll = new ExternalJobStatus(ExternalJobState.Succeeded, "https://provider.invalid/clip.mp4", null);
        await f.Processor(f.OtherContext()).StepAsync(jobId, CancellationToken.None);

        f.VideoClient.Verify(c => c.SubmitAsync(It.IsAny<VideoGenerationRequest>(), It.IsAny<CancellationToken>()), Times.Once);
        (await f.OtherContext().DeviceCloudJobs.SingleAsync()).State.Should().Be("succeeded");
        f.Charges.Settled.Should().ContainSingle();
    }

    [Fact]
    public async Task Two_workers_on_the_same_running_job_settle_it_once()
    {
        Fixture f = new();
        Guid jobId = (await f.Service().StartSpeechAsync(
            f.Device, new SpeechStartBody("Hello there", null, null, null, 4), CancellationToken.None)).Value!.JobId;
        f.SecondWorkerDuringSynthesis(jobId);

        await f.Processor().StepAsync(jobId, CancellationToken.None);

        (await f.OtherContext().DeviceCloudJobs.SingleAsync()).State.Should().Be("succeeded");
        f.Charges.Settled.Should().ContainSingle();
        f.Charges.Released.Should().BeEmpty();
        f.Stored.Should().ContainSingle();
    }

    [Fact]
    public async Task A_running_job_is_sent_to_the_provider_by_only_one_worker()
    {
        Fixture f = new();
        Guid jobId = (await f.Service().StartSpeechAsync(
            f.Device, new SpeechStartBody("Hello there", null, null, null, 4), CancellationToken.None)).Value!.JobId;
        f.SecondWorkerDuringSynthesis(jobId);

        await f.Processor().StepAsync(jobId, CancellationToken.None);

        f.SynthesisCalls.Should().Be(1, "a second API instance must not re-run a job another instance has claimed");
    }

    [Fact]
    public async Task A_cancel_that_loses_to_the_completion_leaves_the_settled_job_alone()
    {
        Fixture f = new();
        Guid jobId = (await f.Service().StartSpeechAsync(
            f.Device, new SpeechStartBody("Hello there", null, null, null, 4), CancellationToken.None)).Value!.JobId;
        await using InferenceApiDbContext canceller = f.OtherContext();
        DeviceCloudJob? stale = null;
        f.SpeechClient.Setup(c => c.SynthesizeAsync(It.IsAny<SpeechRequest>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                stale = await canceller.DeviceCloudJobs.SingleAsync();
                return new SynthesizedSpeech(new MemoryStream(f.Wav), "audio/wav");
            });

        await f.Processor().StepAsync(jobId, CancellationToken.None);
        DeviceCloudJob after = await f.Service(canceller).CancelAsync(stale!, CancellationToken.None);

        after.State.Should().Be("succeeded");
        f.Charges.Settled.Should().ContainSingle();
        f.Charges.Released.Should().BeEmpty();
    }

    [Fact]
    public async Task Another_computer_gets_a_named_404_on_the_job_its_result_and_its_cancel()
    {
        Fixture f = new();
        Guid jobId = (await f.Service().StartSpeechAsync(
            f.Device, new SpeechStartBody("Hello there", null, null, null, 4), CancellationToken.None)).Value!.JobId;
        await f.Processor().StepAsync(jobId, CancellationToken.None);
        DeviceCloudController other = f.Controller(new DeviceContext(Guid.NewGuid(), "Other PC", f.Device.OrganizationId, f.Device.PairingUserId));

        foreach (IActionResult answer in new[]
                 {
                     await other.GetJob(jobId, CancellationToken.None),
                     await other.GetResult(jobId, CancellationToken.None),
                     await other.Cancel(jobId, CancellationToken.None)
                 })
        {
            ObjectResult refused = answer.Should().BeOfType<ObjectResult>().Subject;
            refused.StatusCode.Should().Be(404);
            Json(refused.Value).GetProperty("code").GetString().Should().Be("CLOUD_JOB_NOT_FOUND");
        }

        f.Storage.Verify(s => s.DownloadAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        (await f.OtherContext().DeviceCloudJobs.SingleAsync()).State.Should().Be("succeeded");
        f.Charges.Released.Should().BeEmpty();
    }

    [Fact]
    public async Task A_pairing_user_who_may_no_longer_edit_is_refused_on_estimates_video_start_result_and_cancel()
    {
        Fixture f = new() { PairingUserRole = null };
        Guid jobId = (await f.Service().StartSpeechAsync(
            f.Device, new SpeechStartBody("Hello there", null, null, null, 4), CancellationToken.None)).Value!.JobId;
        DeviceCloudController controller = f.Controller();

        foreach (IActionResult answer in new[]
                 {
                     await controller.EstimateSpeech(new SpeechRequestBody("Hi", null, null, null), CancellationToken.None),
                     await controller.EstimateVideo(new VideoRequestBody("A boat", 5, "720p", "16:9"), CancellationToken.None),
                     await controller.StartVideo(new VideoStartBody("A boat", 5, "720p", "16:9", 4), CancellationToken.None),
                     await controller.GetResult(jobId, CancellationToken.None),
                     await controller.Cancel(jobId, CancellationToken.None)
                 })
        {
            answer.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(403);
        }

        f.Charges.Holds.Should().ContainSingle();
        f.Charges.Released.Should().BeEmpty();
        (await f.OtherContext().DeviceCloudJobs.SingleAsync()).State.Should().Be("queued");
    }

    [Fact]
    public async Task A_pairing_user_who_may_no_longer_edit_is_refused_on_image_estimate_and_start_with_nothing_held()
    {
        Fixture f = new() { PairingUserRole = null };
        DeviceCloudController controller = f.Controller();

        foreach (IActionResult answer in new[]
                 {
                     await controller.EstimateImage(new ImageRequestBody("generate", "A red fox", "1:1", null), CancellationToken.None),
                     await controller.StartImage(new ImageStartBody("generate", "A red fox", "1:1", null, 4), CancellationToken.None)
                 })
        {
            answer.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(403);
        }

        f.Charges.Holds.Should().BeEmpty();
        (await f.OtherContext().DeviceCloudJobs.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Start_answers_202_with_the_job_id_in_camel_case()
    {
        Fixture f = new();

        ObjectResult answer = (await f.Controller().StartSpeech(new SpeechStartBody("Hello there", null, null, null, 4), CancellationToken.None))
            .Should().BeOfType<ObjectResult>().Subject;

        answer.StatusCode.Should().Be(202);
        Guid.Parse(Json(answer.Value).GetProperty("jobId").GetString()!).Should().Be((await f.Db.DeviceCloudJobs.SingleAsync()).Id);
    }

    [Fact]
    public async Task The_named_refusals_carry_the_documented_status_code_and_extra_field()
    {
        Fixture shortBalance = new(new FakeNonWorkflowCharges { RefuseHolds = true, AvailableMillis = 1_000 });
        Fixture noVideoPlan = new() { VideoAllowed = false };
        Fixture noProvider = new() { Speech = null };
        Fixture lowAcceptance = new();

        JsonElement insufficient = Refused(await shortBalance.Controller().StartSpeech(new SpeechStartBody("Hi", null, null, null, 4), CancellationToken.None), 402);
        JsonElement entitled = Refused(await noVideoPlan.Controller().StartVideo(new VideoStartBody("A boat", 5, "720p", "16:9", 4), CancellationToken.None), 403);
        JsonElement estimate = Refused(await lowAcceptance.Controller().StartSpeech(new SpeechStartBody("Hi", null, null, null, 1), CancellationToken.None), 409);
        JsonElement provider = Refused(await noProvider.Controller().StartSpeech(new SpeechStartBody("Hi", null, null, null, 4), CancellationToken.None), 404);

        insufficient.GetProperty("code").GetString().Should().Be("INSUFFICIENT_CREDITS");
        insufficient.GetProperty("missing").GetDouble().Should().Be(3);
        insufficient.GetProperty("message").GetString().Should().NotBeNullOrWhiteSpace();
        entitled.GetProperty("code").GetString().Should().Be("PLAN_NOT_ENTITLED");
        entitled.GetProperty("feature").GetString().Should().Be("videoGeneration");
        estimate.GetProperty("code").GetString().Should().Be("ESTIMATE_NOT_ACCEPTED");
        provider.GetProperty("code").GetString().Should().Be("CLOUD_PROVIDER_NOT_CONFIGURED");
    }

    [Fact]
    public async Task Estimates_are_rate_limited_per_computer_and_the_answer_carries_Retry_After()
    {
        Fixture f = new() { MaxEstimatesPerMinute = 1 };
        DeviceCloudController controller = f.Controller();

        (await controller.EstimateSpeech(new SpeechRequestBody("One", null, null, null), CancellationToken.None))
            .Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(200);
        JsonElement limited = Refused(await controller.EstimateVideo(new VideoRequestBody("A boat", 5, "720p", "16:9"), CancellationToken.None), 429);

        limited.GetProperty("code").GetString().Should().Be("CLOUD_RATE_LIMITED");
        controller.Response.Headers.RetryAfter.ToString().Should().MatchRegex("^[1-9][0-9]?$");
    }

    [Fact]
    public async Task A_blocked_speech_text_is_refused_before_any_hold()
    {
        Fixture f = new() { Blocked = true };

        DeviceCloudRefusal refusal = (await f.Service().StartSpeechAsync(
            f.Device, new SpeechStartBody("Hello there", null, null, null, 4), CancellationToken.None)).Refusal!;

        refusal.Status.Should().Be(400);
        refusal.Code.Should().Be("CONTENT_BLOCKED");
        f.Charges.Holds.Should().BeEmpty();
    }

    [Fact]
    public async Task A_clip_above_the_plans_output_height_is_refused_like_hosted_generation()
    {
        Fixture f = new() { MaxOutputHeight = 720 };

        DeviceCloudOutcome<DeviceCloudStartedResponse> outcome = await f.Service().StartVideoAsync(
            f.Device, new VideoStartBody("A boat", 5, "1080p", "16:9", 4), CancellationToken.None);

        outcome.Refusal.Should().NotBeNull("hosted video generation refuses a clip above the plan's maxOutputHeight (AppModelRules.PlanFeature)");
        outcome.Refusal!.Code.Should().Be("PLAN_NOT_ENTITLED");
        f.Charges.Holds.Should().BeEmpty();
    }

    [Fact]
    public async Task The_answers_use_the_documented_camel_case_field_names()
    {
        Fixture f = new();
        DeviceCloudAccountResponse account = await f.Service().AccountAsync(f.Device, CancellationToken.None);
        DeviceCloudEstimateResponse estimate = (await f.Service().EstimateSpeechAsync(
            f.Device, new SpeechRequestBody("Hello there", null, null, null), CancellationToken.None)).Value!;
        DeviceCloudJobResponse failed = DeviceCloudService.Describe(new DeviceCloudJob { State = "failed", ErrorCode = "CLOUD_PROVIDER_FAILED", Message = "No." });

        Names(Json(account)).Should().Equal("billingEnabled", "plan", "balanceCredits", "features");
        Names(Json(account).GetProperty("plan")).Should().Equal("id", "name");
        Names(Json(account).GetProperty("features")).Should().Equal("voice", "videoGeneration", "imageGeneration");
        Names(Json(estimate)).Should().Equal("credits", "balanceCredits", "affordable");
        Names(Json(failed)).Should().Equal("state", "errorCode", "message");
    }

    private static JsonElement Json(object? value) => JsonSerializer.SerializeToElement(value, Web);

    private static string[] Names(JsonElement element) => element.EnumerateObject().Select(p => p.Name).ToArray();

    private static JsonElement Refused(IActionResult answer, int status)
    {
        ObjectResult result = answer.Should().BeOfType<ObjectResult>().Subject;
        result.StatusCode.Should().Be(status);
        return Json(result.Value);
    }

    private sealed class FakeClock(DateTimeOffset start) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => start;
    }

    private sealed class Fixture
    {
        private readonly DbContextOptions<InferenceApiDbContext> _dbOptions =
            new DbContextOptionsBuilder<InferenceApiDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;

        private readonly DeviceCloudJobSignal _signal = new();
        private DeviceCloudRateLimiter? _limiter;
        private bool _memberSeeded;

        public Fixture(FakeNonWorkflowCharges? charges = null)
        {
            Charges = charges ?? new FakeNonWorkflowCharges { AvailableMillis = 10_000 };
            Db = new InferenceApiDbContext(_dbOptions);
            Device = new DeviceContext(Guid.NewGuid(), "Studio PC", Guid.NewGuid(), Guid.NewGuid());
            Wav = new byte[44 + 32_000];
            "RIFF"u8.CopyTo(Wav);
            BitConverter.GetBytes(32_000u).CopyTo(Wav, 28);
            Speech = new ResolvedSpeechSynthesisProvider(Guid.NewGuid(), "speech", InferenceProviderKind.OpenAICompatible, "https://x", "tts-1", "k", 60);
            ResolvedVideoGenerationProvider video = new(Guid.NewGuid(), "video", InferenceProviderKind.FalAi, "https://x", "video-1", "k", 60);

            SpeechClient.Setup(c => c.SynthesizeAsync(It.IsAny<SpeechRequest>(), It.IsAny<CancellationToken>()))
                .Returns(() => Task.FromResult(new SynthesizedSpeech(new MemoryStream(Wav), "audio/wav")));
            VideoClient.Setup(c => c.Describe(It.IsAny<string>())).Returns(new VideoGenerationCapabilities(
                new Dictionary<string, decimal> { ["720p"] = 0.1m, ["1080p"] = 0.2m }, 2, 10, ["16:9", "9:16"]));
            VideoClient.Setup(c => c.SubmitAsync(It.IsAny<VideoGenerationRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ExternalJobHandle("remote-1"));
            VideoClient.Setup(c => c.PollAsync(It.IsAny<ExternalJobHandle>(), It.IsAny<CancellationToken>()))
                .Returns(() => Task.FromResult(Poll));
            VideoClient.Setup(c => c.DownloadAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns(() => Task.FromResult<Stream>(new MemoryStream([1, 2, 3])));
            SpeechFactory.Setup(x => x.Get(It.IsAny<ResolvedSpeechSynthesisProvider>())).Returns(SpeechClient.Object);
            VideoFactory.Setup(x => x.Get(It.IsAny<ResolvedVideoGenerationProvider>())).Returns(VideoClient.Object);
            Providers.Setup(p => p.ResolveSpeechSynthesisAsync(It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
                .Returns(() => Task.FromResult(Speech));
            Providers.Setup(p => p.ResolveVideoGenerationAsync(It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
                .Returns(() => Task.FromResult<ResolvedVideoGenerationProvider?>(video));
            Entitlements.Setup(e => e.GetAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
                .Returns(() => new ValueTask<OrganizationEntitlementSet>(new OrganizationEntitlementSet
                {
                    Tier = "starter",
                    VideoGenAllowed = VideoAllowed,
                    MaxOutputHeight = MaxOutputHeight
                }));
            Moderation.Setup(m => m.ModerateAsync(It.IsAny<ModerationInput>(), It.IsAny<ModerationAttribution>(), It.IsAny<CancellationToken>()))
                .Returns(() => Task.FromResult(new ModerationDecision(
                    Blocked ? ModerationAction.Block : ModerationAction.Allow, true, false, null, Blocked ? "Not allowed." : string.Empty, "sha")));
            Storage.Setup(s => s.UploadAsync(
                    It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<string>(),
                    It.IsAny<IReadOnlyDictionary<string, string>?>(), It.IsAny<CancellationToken>(), It.IsAny<string>(), It.IsAny<string?>()))
                .Returns((Guid projectId, Guid fileId, Stream content, string fileName, string _, IReadOnlyDictionary<string, string>? _, CancellationToken _, string category, string? _) =>
                {
                    using MemoryStream copy = new();
                    content.CopyTo(copy);
                    string key = $"projects/{projectId}/{category}/{fileId}{Path.GetExtension(fileName)}";
                    lock (Stored) Stored[key] = copy.ToArray();
                    return Task.FromResult(new StoredFileObject(key, "bucket", $"projects/{projectId}/{category}/", null, category, fileName, fileName, null, fileName));
                });
            Storage.Setup(s => s.DownloadAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns((Guid _, string key, CancellationToken _) => Task.FromResult<Stream>(new MemoryStream(Stored[key])));
        }

        public InferenceApiDbContext Db { get; }

        public FakeNonWorkflowCharges Charges { get; }

        public DeviceContext Device { get; }

        public byte[] Wav { get; }

        public ResolvedSpeechSynthesisProvider? Speech { get; set; }

        public ExternalJobStatus Poll { get; set; } = new(ExternalJobState.Running, null, null);

        public bool VideoAllowed { get; set; } = true;

        public int MaxOutputHeight { get; set; } = OrganizationEntitlementSet.UnlimitedInt;

        public bool Blocked { get; set; }

        public int MaxEstimatesPerMinute { get; set; } = 100;

        public OrganizationRole? PairingUserRole { get; set; } = OrganizationRole.Member;

        public int SynthesisCalls { get; private set; }

        public Dictionary<string, byte[]> Stored { get; } = [];

        public Mock<ISpeechSynthesisClient> SpeechClient { get; } = new();

        public Mock<IVideoGenerationClient> VideoClient { get; } = new();

        public Mock<ISpeechSynthesisClientFactory> SpeechFactory { get; } = new();

        public Mock<IVideoGenerationClientFactory> VideoFactory { get; } = new();

        public Mock<IInferenceProviderResolver> Providers { get; } = new();

        public Mock<IOrganizationEntitlements> Entitlements { get; } = new();

        public Mock<IContentModerationGate> Moderation { get; } = new();

        public Mock<IFileStorageService> Storage { get; } = new();

        private FakeClock Clock { get; } = new(Now);

        private DeviceCloudOptions Options => new()
        {
            MaxStartsPerMinute = 100,
            MaxEstimatesPerMinute = MaxEstimatesPerMinute,
            MaxOpenJobsPerDevice = 100,
            MaxOpenJobsPerOrganization = 100
        };

        public InferenceApiDbContext OtherContext() => new(_dbOptions);

        public void SecondWorkerDuringSynthesis(Guid jobId) =>
            SpeechClient.Setup(c => c.SynthesizeAsync(It.IsAny<SpeechRequest>(), It.IsAny<CancellationToken>()))
                .Returns(async () =>
                {
                    if (++SynthesisCalls == 1)
                    {
                        await using InferenceApiDbContext second = OtherContext();
                        await Processor(second).StepAsync(jobId, CancellationToken.None);
                    }

                    return new SynthesizedSpeech(new MemoryStream(Wav), "audio/wav");
                });

        public DeviceCloudService Service(InferenceApiDbContext? db = null)
        {
            _limiter ??= new DeviceCloudRateLimiter(Microsoft.Extensions.Options.Options.Create(Options), Clock);
            return new DeviceCloudService(
                db ?? Db, Providers.Object, VideoFactory.Object, Entitlements.Object, _limiter, _signal,
                Microsoft.Extensions.Options.Options.Create(Options), NullLogger<DeviceCloudService>.Instance, Charges, Moderation.Object, Clock);
        }

        public DeviceCloudJobProcessor Processor(InferenceApiDbContext? db = null) => new(
            db ?? Db, Providers.Object, SpeechFactory.Object, VideoFactory.Object, Storage.Object,
            Microsoft.Extensions.Options.Options.Create(Options), NullLogger<DeviceCloudJobProcessor>.Instance, Charges, Clock);

        public DeviceCloudController Controller(DeviceContext? device = null)
        {
            if (PairingUserRole is { } role && !_memberSeeded)
            {
                Db.OrganizationMemberships.Add(new OrganizationMembership { OrganizationId = Device.OrganizationId, UserId = Device.PairingUserId, Role = role });
                Db.SaveChanges();
                _memberSeeded = true;
            }

            DeviceCloudController controller = new(Service(), new DeviceProjectAccess(Db), Storage.Object);
            DefaultHttpContext http = new();
            http.Items[DeviceRequestAuthenticator.ItemKey] = device ?? Device;
            controller.ControllerContext = new ControllerContext { HttpContext = http };
            return controller;
        }
    }
}
