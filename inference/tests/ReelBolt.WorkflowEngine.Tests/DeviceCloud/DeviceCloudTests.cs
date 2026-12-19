#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using ReelBolt.Inference.Api.Controllers;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.DeviceCloud;
using ReelBolt.Inference.Api.Services.FolderSync;
using ReelBolt.Inference.Api.Services.Storage;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Inference;
using ReelBolt.Shared.Metering;
using ReelBolt.Shared.Moderation;
using ReelBolt.Shared.Tenancy;
using ReelBolt.WorkflowEngine.Tests.Billing;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.DeviceCloud;

public class DeviceCloudTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Account_reports_the_plan_the_balance_and_which_features_the_plan_allows()
    {
        Fixture f = new() { VideoAllowed = false };

        DeviceCloudAccountResponse account = await f.Service().AccountAsync(f.Device, CancellationToken.None);

        account.BillingEnabled.Should().BeTrue();
        account.Plan.Should().Be(new DeviceCloudPlan("starter", "Starter"));
        account.BalanceCredits.Should().Be(10);
        account.Features.Should().Be(new DeviceCloudFeatureFlags(true, false, true));
    }

    [Fact]
    public async Task A_server_that_cannot_check_credits_refuses_to_start_anything()
    {
        Fixture f = new();
        DeviceCloudService service = new(
            f.Db, f.Providers.Object, f.VideoFactory.Object, f.Entitlements.Object,
            new DeviceCloudRateLimiter(Microsoft.Extensions.Options.Options.Create(new DeviceCloudOptions())), new DeviceCloudJobSignal(),
            Microsoft.Extensions.Options.Options.Create(new DeviceCloudOptions()), NullLogger<DeviceCloudService>.Instance);

        DeviceCloudRefusal refusal = (await service.StartSpeechAsync(
            f.Device, new SpeechStartBody("Hello", null, null, null, 4), CancellationToken.None)).Refusal!;

        refusal.Status.Should().Be(503);
        refusal.Code.Should().Be("CLOUD_CREDITS_UNAVAILABLE");
        (await f.Db.DeviceCloudJobs.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task A_speech_estimate_answers_credits_and_balance_without_holding_anything()
    {
        Fixture f = new();

        DeviceCloudOutcome<DeviceCloudEstimateResponse> outcome = await f.Service().EstimateSpeechAsync(
            f.Device, new SpeechRequestBody("Hello there", null, "en", "wav"), CancellationToken.None);

        outcome.Value.Should().Be(new DeviceCloudEstimateResponse(4, null, null, 10, true, null, null));
        f.Charges.Holds.Should().BeEmpty();
    }

    [Fact]
    public async Task An_estimate_above_the_balance_is_not_affordable_and_names_the_shortfall()
    {
        Fixture f = new(new FakeNonWorkflowCharges { AvailableMillis = 1_500 });

        DeviceCloudEstimateResponse estimate = (await f.Service().EstimateSpeechAsync(
            f.Device, new SpeechRequestBody("Hello there", null, null, null), CancellationToken.None)).Value!;

        estimate.Affordable.Should().BeFalse();
        estimate.Code.Should().Be("INSUFFICIENT_CREDITS");
        estimate.Message.Should().Contain("credits");
    }

    [Fact]
    public async Task A_video_estimate_for_a_plan_without_video_says_so_in_the_estimate()
    {
        Fixture f = new() { VideoAllowed = false };

        DeviceCloudEstimateResponse estimate = (await f.Service().EstimateVideoAsync(
            f.Device, new VideoRequestBody("A boat", 5, "720p", "16:9"), CancellationToken.None)).Value!;

        estimate.Affordable.Should().BeFalse();
        estimate.Code.Should().Be("PLAN_NOT_ENTITLED");
    }

    [Fact]
    public async Task No_speech_provider_is_a_named_404()
    {
        Fixture f = new() { Speech = null };

        DeviceCloudRefusal refusal = (await f.Service().EstimateSpeechAsync(
            f.Device, new SpeechRequestBody("Hello", null, null, null), CancellationToken.None)).Refusal!;

        refusal.Status.Should().Be(404);
        refusal.Code.Should().Be("CLOUD_PROVIDER_NOT_CONFIGURED");
    }

    [Fact]
    public async Task Start_without_the_accepted_estimate_is_a_409_and_holds_nothing()
    {
        Fixture f = new();

        DeviceCloudRefusal refusal = (await f.Service().StartSpeechAsync(
            f.Device, new SpeechStartBody("Hello there", null, null, null, 1), CancellationToken.None)).Refusal!;

        refusal.Status.Should().Be(409);
        refusal.Code.Should().Be("ESTIMATE_NOT_ACCEPTED");
        f.Charges.Holds.Should().BeEmpty();
        (await f.Db.DeviceCloudJobs.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Start_with_no_accepted_amount_at_all_is_refused_the_same_way()
    {
        Fixture f = new();

        DeviceCloudRefusal refusal = (await f.Service().StartSpeechAsync(
            f.Device, new SpeechStartBody("Hello there", null, null, null, null), CancellationToken.None)).Refusal!;

        refusal.Code.Should().Be("ESTIMATE_NOT_ACCEPTED");
    }

    [Fact]
    public async Task A_short_balance_is_a_402_with_the_credits_missing_and_no_job()
    {
        Fixture f = new(new FakeNonWorkflowCharges { RefuseHolds = true, AvailableMillis = 1_000 });

        DeviceCloudRefusal refusal = (await f.Service().StartSpeechAsync(
            f.Device, new SpeechStartBody("Hello there", null, null, null, 4), CancellationToken.None)).Refusal!;

        refusal.Status.Should().Be(402);
        refusal.Code.Should().Be("INSUFFICIENT_CREDITS");
        refusal.Extra!["missing"].Should().Be(3.0);
        (await f.Db.DeviceCloudJobs.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Video_start_on_a_plan_without_video_is_a_403_naming_the_feature_and_holds_nothing()
    {
        Fixture f = new() { VideoAllowed = false };

        DeviceCloudRefusal refusal = (await f.Service().StartVideoAsync(
            f.Device, new VideoStartBody("A boat", 5, "720p", "16:9", 4), CancellationToken.None)).Refusal!;

        refusal.Status.Should().Be(403);
        refusal.Code.Should().Be("PLAN_NOT_ENTITLED");
        refusal.Extra!["feature"].Should().Be("videoGeneration");
        f.Charges.Holds.Should().BeEmpty();
    }

    [Fact]
    public async Task A_blocked_prompt_is_refused_before_any_hold()
    {
        Fixture f = new() { Blocked = true };

        DeviceCloudRefusal refusal = (await f.Service().StartVideoAsync(
            f.Device, new VideoStartBody("A boat", 5, "720p", "16:9", 4), CancellationToken.None)).Refusal!;

        refusal.Status.Should().Be(400);
        refusal.Code.Should().Be("CONTENT_BLOCKED");
        f.Charges.Holds.Should().BeEmpty();
        (await f.Db.DeviceCloudJobs.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Moderation_reads_the_prompt_as_the_pairing_user()
    {
        Fixture f = new();

        await f.Service().StartVideoAsync(f.Device, new VideoStartBody("A boat at dawn", 5, "720p", "16:9", 4), CancellationToken.None);

        f.Moderation.Verify(m => m.ModerateAsync(
            It.Is<ModerationInput>(i => i.Text == "A boat at dawn"),
            It.Is<ModerationAttribution>(a => a.OrganizationId == f.Device.OrganizationId && a.UserId == f.Device.PairingUserId
                && a.Surface == ModerationSurface.GenerationPrompt),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(0, "720p", "16:9")]
    [InlineData(99, "720p", "16:9")]
    [InlineData(5, "4k", "16:9")]
    [InlineData(5, "720p", "3:1")]
    public async Task A_video_request_outside_what_the_model_offers_is_a_named_400(int seconds, string resolution, string ratio)
    {
        Fixture f = new();

        DeviceCloudRefusal refusal = (await f.Service().EstimateVideoAsync(
            f.Device, new VideoRequestBody("A boat", seconds, resolution, ratio), CancellationToken.None)).Refusal!;

        refusal.Status.Should().Be(400);
        refusal.Code.Should().Be("CLOUD_REQUEST_INVALID");
    }

    [Fact]
    public async Task Speech_runs_to_a_stored_result_and_the_hold_is_settled_at_the_estimate()
    {
        Fixture f = new();
        Guid jobId = (await f.Service().StartSpeechAsync(
            f.Device, new SpeechStartBody("Hello there", "alloy", "en", "wav", 4), CancellationToken.None)).Value!.JobId;

        f.Charges.Holds.Should().ContainSingle().Which.EstimateMillis.Should().Be(4_000);
        (await f.Db.DeviceCloudJobs.SingleAsync()).State.Should().Be("queued");

        await f.Processor().StepAsync(jobId, CancellationToken.None);

        DeviceCloudJob job = await f.Db.DeviceCloudJobs.SingleAsync();
        job.State.Should().Be("succeeded");
        job.ContentType.Should().Be("audio/wav");
        job.SizeBytes.Should().Be(f.Wav.Length);
        job.DurationSec.Should().Be(1.0);
        job.ResultExpiresAt.Should().Be(Now.UtcDateTime.AddHours(24));
        f.Stored.Values.Single().Should().Equal(f.Wav);
        f.Charges.Settled.Should().ContainSingle().Which.ActualMillis.Should().Be(4_000);
        f.Charges.Released.Should().BeEmpty();
        DeviceCloudService.Describe(job).CreditsCharged.Should().Be(4);
    }

    [Fact]
    public async Task A_speech_provider_that_throws_fails_the_job_and_releases_the_hold()
    {
        Fixture f = new();
        f.SpeechClient.Setup(c => c.SynthesizeAsync(It.IsAny<SpeechRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("secret provider detail"));
        Guid jobId = (await f.Service().StartSpeechAsync(
            f.Device, new SpeechStartBody("Hello there", null, null, null, 4), CancellationToken.None)).Value!.JobId;

        await f.Processor().StepAsync(jobId, CancellationToken.None);

        DeviceCloudJob job = await f.Db.DeviceCloudJobs.SingleAsync();
        job.State.Should().Be("failed");
        job.ErrorCode.Should().Be("CLOUD_PROVIDER_FAILED");
        job.Message.Should().NotContain("secret");
        f.Charges.Settled.Should().BeEmpty();
        f.Charges.Released.Should().ContainSingle();
    }

    [Fact]
    public async Task Video_is_submitted_then_polled_then_stored_and_settled()
    {
        Fixture f = new();
        Guid jobId = (await f.Service().StartVideoAsync(
            f.Device, new VideoStartBody("A boat", 5, "720p", "16:9", 4), CancellationToken.None)).Value!.JobId;

        await f.Processor().StepAsync(jobId, CancellationToken.None);
        (await f.Db.DeviceCloudJobs.SingleAsync()).State.Should().Be("running");
        (await f.Db.DeviceCloudJobs.SingleAsync()).RemoteJobId.Should().Be("remote-1");
        f.VideoClient.Verify(c => c.SubmitAsync(
            It.Is<VideoGenerationRequest>(r => r.PromptText == "A boat" && r.DurationSeconds == 5 && r.Resolution == "720p" && r.Ratio == "16:9" && r.NoVendorRetention),
            It.IsAny<CancellationToken>()), Times.Once);

        await f.Processor().StepAsync(jobId, CancellationToken.None);
        (await f.Db.DeviceCloudJobs.SingleAsync()).State.Should().Be("running");
        f.Charges.Settled.Should().BeEmpty();

        f.Poll = new ExternalJobStatus(ExternalJobState.Succeeded, "https://provider.invalid/clip.mp4", null);
        await f.Processor().StepAsync(jobId, CancellationToken.None);

        DeviceCloudJob job = await f.Db.DeviceCloudJobs.SingleAsync();
        job.State.Should().Be("succeeded");
        job.ContentType.Should().Be("video/mp4");
        job.DurationSec.Should().Be(5);
        f.Stored.Values.Single().Should().Equal(f.Clip);
        f.Charges.Settled.Should().ContainSingle().Which.ActualMillis.Should().Be(4_000);
    }

    [Fact]
    public async Task A_poll_that_throws_once_keeps_the_video_open_and_it_then_succeeds_and_is_charged()
    {
        Fixture f = new();
        Guid jobId = (await f.Service().StartVideoAsync(
            f.Device, new VideoStartBody("A boat", 5, "720p", "16:9", 4), CancellationToken.None)).Value!.JobId;
        await f.Processor().StepAsync(jobId, CancellationToken.None);
        f.VideoClient.SetupSequence(c => c.PollAsync(It.IsAny<ExternalJobHandle>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("503"))
            .ReturnsAsync(new ExternalJobStatus(ExternalJobState.Succeeded, "https://provider.invalid/clip.mp4", null));

        await f.Processor().StepAsync(jobId, CancellationToken.None);
        (await f.Db.DeviceCloudJobs.SingleAsync()).State.Should().Be("running");
        f.Charges.Released.Should().BeEmpty();
        f.Charges.Settled.Should().BeEmpty();

        await f.Processor().StepAsync(jobId, CancellationToken.None);

        (await f.Db.DeviceCloudJobs.SingleAsync()).State.Should().Be("succeeded");
        f.Charges.Settled.Should().ContainSingle().Which.ActualMillis.Should().Be(4_000);
        f.Charges.Released.Should().BeEmpty();
    }

    [Fact]
    public async Task A_download_that_throws_once_keeps_the_video_open_and_it_then_succeeds_and_is_charged()
    {
        Fixture f = new();
        Guid jobId = (await f.Service().StartVideoAsync(
            f.Device, new VideoStartBody("A boat", 5, "720p", "16:9", 4), CancellationToken.None)).Value!.JobId;
        await f.Processor().StepAsync(jobId, CancellationToken.None);
        f.Poll = new ExternalJobStatus(ExternalJobState.Succeeded, "https://provider.invalid/clip.mp4", null);
        f.VideoClient.SetupSequence(c => c.DownloadAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("502"))
            .Returns(Task.FromResult<Stream>(new MemoryStream(f.Clip)));

        await f.Processor().StepAsync(jobId, CancellationToken.None);
        (await f.Db.DeviceCloudJobs.SingleAsync()).State.Should().Be("running");
        f.Charges.Released.Should().BeEmpty();

        await f.Processor().StepAsync(jobId, CancellationToken.None);

        (await f.Db.DeviceCloudJobs.SingleAsync()).State.Should().Be("succeeded");
        f.Charges.Settled.Should().ContainSingle().Which.ActualMillis.Should().Be(4_000);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_vendor_http_timeout_during_poll_or_download_keeps_the_video_open_and_it_then_succeeds_charged_once(bool duringPoll)
    {
        Fixture f = new();
        Guid jobId = (await f.Service().StartVideoAsync(
            f.Device, new VideoStartBody("A boat", 5, "720p", "16:9", 4), CancellationToken.None)).Value!.JobId;
        await f.Processor().StepAsync(jobId, CancellationToken.None);
        ExternalJobStatus done = new(ExternalJobState.Succeeded, "https://provider.invalid/clip.mp4", null);
        if (duringPoll)
        {
            f.VideoClient.SetupSequence(c => c.PollAsync(It.IsAny<ExternalJobHandle>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout"))
                .ReturnsAsync(done);
        }
        else
        {
            f.Poll = done;
            f.VideoClient.SetupSequence(c => c.DownloadAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout"))
                .Returns(Task.FromResult<Stream>(new MemoryStream(f.Clip)));
        }

        await f.Processor().StepAsync(jobId, CancellationToken.None);
        (await f.Db.DeviceCloudJobs.SingleAsync()).State.Should().Be("running");
        f.Charges.Released.Should().BeEmpty();

        await f.Processor().StepAsync(jobId, CancellationToken.None);

        (await f.Db.DeviceCloudJobs.SingleAsync()).State.Should().Be("succeeded");
        f.Charges.Settled.Should().ContainSingle().Which.ActualMillis.Should().Be(4_000);
        f.Charges.Released.Should().BeEmpty();
    }

    [Fact]
    public async Task A_video_the_provider_fails_releases_the_hold_and_shows_no_provider_detail()
    {
        Fixture f = new();
        Guid jobId = (await f.Service().StartVideoAsync(
            f.Device, new VideoStartBody("A boat", 5, "720p", "16:9", 4), CancellationToken.None)).Value!.JobId;
        await f.Processor().StepAsync(jobId, CancellationToken.None);

        f.Poll = new ExternalJobStatus(ExternalJobState.Failed, null, "vendor internal reason");
        await f.Processor().StepAsync(jobId, CancellationToken.None);

        DeviceCloudJob job = await f.Db.DeviceCloudJobs.SingleAsync();
        job.State.Should().Be("failed");
        job.ErrorCode.Should().Be("CLOUD_PROVIDER_FAILED");
        job.Message.Should().NotContain("vendor");
        f.Charges.Released.Should().ContainSingle();
        f.Charges.Settled.Should().BeEmpty();
    }

    [Fact]
    public async Task A_video_still_running_past_the_deadline_fails_with_a_named_timeout()
    {
        Fixture f = new();
        Guid jobId = (await f.Service().StartVideoAsync(
            f.Device, new VideoStartBody("A boat", 5, "720p", "16:9", 4), CancellationToken.None)).Value!.JobId;
        await f.Processor().StepAsync(jobId, CancellationToken.None);

        f.Clock.Advance(TimeSpan.FromMinutes(31));
        await f.Processor().StepAsync(jobId, CancellationToken.None);

        DeviceCloudJob job = await f.Db.DeviceCloudJobs.SingleAsync();
        job.ErrorCode.Should().Be("CLOUD_PROVIDER_TIMED_OUT");
        f.Charges.Released.Should().ContainSingle();
    }

    [Fact]
    public async Task Cancelling_an_open_job_releases_the_hold_and_the_worker_then_leaves_it_alone()
    {
        Fixture f = new();
        Guid jobId = (await f.Service().StartVideoAsync(
            f.Device, new VideoStartBody("A boat", 5, "720p", "16:9", 4), CancellationToken.None)).Value!.JobId;
        DeviceCloudService service = f.Service();

        DeviceCloudJob cancelled = await service.CancelAsync((await service.FindAsync(f.Device, jobId, CancellationToken.None))!, CancellationToken.None);
        await f.Processor().StepAsync(jobId, CancellationToken.None);

        cancelled.State.Should().Be("cancelled");
        f.Charges.Released.Should().ContainSingle();
        f.VideoClient.Verify(c => c.SubmitAsync(It.IsAny<VideoGenerationRequest>(), It.IsAny<CancellationToken>()), Times.Never);
        (await f.Db.DeviceCloudJobs.SingleAsync()).State.Should().Be("cancelled");
    }

    [Fact]
    public async Task Cancelling_a_finished_job_changes_nothing()
    {
        Fixture f = new();
        Guid jobId = (await f.Service().StartSpeechAsync(
            f.Device, new SpeechStartBody("Hello there", null, null, null, 4), CancellationToken.None)).Value!.JobId;
        await f.Processor().StepAsync(jobId, CancellationToken.None);
        DeviceCloudService service = f.Service();

        DeviceCloudJob job = await service.CancelAsync((await service.FindAsync(f.Device, jobId, CancellationToken.None))!, CancellationToken.None);

        job.State.Should().Be("succeeded");
        f.Charges.Released.Should().BeEmpty();
    }

    [Fact]
    public async Task A_computer_never_sees_another_computers_job()
    {
        Fixture f = new();
        Guid jobId = (await f.Service().StartSpeechAsync(
            f.Device, new SpeechStartBody("Hello there", null, null, null, 4), CancellationToken.None)).Value!.JobId;
        DeviceContext other = new(Guid.NewGuid(), "Other PC", f.Device.OrganizationId, f.Device.PairingUserId);
        DeviceContext elsewhere = new(f.Device.DeviceId, "Studio PC", Guid.NewGuid(), f.Device.PairingUserId);

        (await f.Service().FindAsync(other, jobId, CancellationToken.None)).Should().BeNull();
        (await f.Service().FindAsync(elsewhere, jobId, CancellationToken.None)).Should().BeNull();
        (await f.Service().FindAsync(f.Device, jobId, CancellationToken.None)).Should().NotBeNull();
    }

    [Fact]
    public async Task Starts_are_rate_limited_per_computer_with_a_retry_hint()
    {
        Fixture f = new() { MaxStartsPerMinute = 1 };
        await f.Service().StartSpeechAsync(f.Device, new SpeechStartBody("One", null, null, null, 4), CancellationToken.None);

        DeviceCloudRefusal refusal = (await f.Service().StartSpeechAsync(
            f.Device, new SpeechStartBody("Two", null, null, null, 4), CancellationToken.None)).Refusal!;

        refusal.Status.Should().Be(429);
        refusal.Code.Should().Be("CLOUD_RATE_LIMITED");
        ((int)refusal.Extra!["retryAfterSec"]!).Should().BeInRange(1, 60);
    }

    [Fact]
    public async Task Too_many_open_jobs_is_a_named_429_and_takes_no_hold()
    {
        Fixture f = new() { MaxOpenJobsPerDevice = 1 };
        await f.Service().StartSpeechAsync(f.Device, new SpeechStartBody("One", null, null, null, 4), CancellationToken.None);

        DeviceCloudRefusal refusal = (await f.Service().StartSpeechAsync(
            f.Device, new SpeechStartBody("Two", null, null, null, 4), CancellationToken.None)).Refusal!;

        refusal.Status.Should().Be(429);
        refusal.Code.Should().Be("CLOUD_TOO_MANY_JOBS");
        f.Charges.Holds.Should().HaveCount(1);
    }

    [Fact]
    public async Task Results_are_deleted_after_their_retention_and_then_report_as_removed()
    {
        Fixture f = new();
        Guid jobId = (await f.Service().StartSpeechAsync(
            f.Device, new SpeechStartBody("Hello there", null, null, null, 4), CancellationToken.None)).Value!.JobId;
        await f.Processor().StepAsync(jobId, CancellationToken.None);

        f.Clock.Advance(TimeSpan.FromHours(25));
        int deleted = await f.Processor().DeleteExpiredResultsAsync(CancellationToken.None);

        deleted.Should().Be(1);
        f.Deleted.Should().ContainSingle();
        (await f.Db.DeviceCloudJobs.SingleAsync()).ResultDeletedAt.Should().NotBeNull();
    }

    [Theory]
    [InlineData("4K", 720, "PLAN_NOT_ENTITLED")]
    [InlineData("2K", 720, "PLAN_NOT_ENTITLED")]
    [InlineData("UHD", 1080, "PLAN_NOT_ENTITLED")]
    [InlineData("768P", 720, "PLAN_NOT_ENTITLED")]
    [InlineData("1080p", 720, "PLAN_NOT_ENTITLED")]
    [InlineData("garbage", 2160, "CLOUD_RESOLUTION_UNKNOWN")]
    [InlineData("4K", 2160, null)]
    [InlineData("1080p", 1080, null)]
    public async Task A_video_resolution_is_checked_against_the_plan_at_estimate_and_start(string resolution, int cap, string? code)
    {
        Fixture f = new() { MaxOutputHeight = cap };

        DeviceCloudOutcome<DeviceCloudEstimateResponse> estimate = await f.Service().EstimateVideoAsync(
            f.Device, new VideoRequestBody("A boat", 5, resolution, "16:9"), CancellationToken.None);
        DeviceCloudOutcome<DeviceCloudStartedResponse> start = await f.Service().StartVideoAsync(
            f.Device, new VideoStartBody("A boat", 5, resolution, "16:9", 4), CancellationToken.None);

        (estimate.Refusal?.Code ?? estimate.Value!.Code).Should().Be(code);
        start.Refusal?.Code.Should().Be(code);
        if (code is not null) f.Charges.Holds.Should().BeEmpty();
    }

    [Fact]
    public async Task The_result_streams_the_stored_bytes_and_a_removed_result_is_a_410()
    {
        Fixture f = new();
        Guid jobId = (await f.Service().StartSpeechAsync(
            f.Device, new SpeechStartBody("Hello there", null, null, null, 4), CancellationToken.None)).Value!.JobId;
        await f.Processor().StepAsync(jobId, CancellationToken.None);
        DeviceCloudController controller = f.Controller();

        FileStreamResult file = (await controller.GetResult(jobId, CancellationToken.None)).Should().BeOfType<FileStreamResult>().Subject;
        file.ContentType.Should().Be("audio/wav");
        controller.Response.Headers.CacheControl.ToString().Should().Contain("no-store");
        controller.Response.Headers["X-Content-Type-Options"].ToString().Should().Be("nosniff");
        controller.Response.Headers["Content-Security-Policy"].ToString().Should().Contain("sandbox");
        controller.Response.Headers["Content-Disposition"].ToString().Should().StartWith("attachment");
        using MemoryStream copy = new();
        await file.FileStream.CopyToAsync(copy);
        copy.ToArray().Should().Equal(f.Wav);

        f.Clock.Advance(TimeSpan.FromHours(25));
        await f.Processor().DeleteExpiredResultsAsync(CancellationToken.None);
        ObjectResult gone = (await controller.GetResult(jobId, CancellationToken.None)).Should().BeOfType<ObjectResult>().Subject;
        gone.StatusCode.Should().Be(410);
    }

    [Fact]
    public async Task A_result_that_is_not_ready_is_a_409()
    {
        Fixture f = new();
        Guid jobId = (await f.Service().StartSpeechAsync(
            f.Device, new SpeechStartBody("Hello there", null, null, null, 4), CancellationToken.None)).Value!.JobId;

        ObjectResult result = (await f.Controller().GetResult(jobId, CancellationToken.None)).Should().BeOfType<ObjectResult>().Subject;

        result.StatusCode.Should().Be(409);
    }

    [Fact]
    public async Task A_pairing_user_who_may_no_longer_edit_is_refused_on_every_route()
    {
        Fixture f = new() { PairingUserRole = null };
        DeviceCloudController controller = f.Controller();

        (await controller.Account(CancellationToken.None)).Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(403);
        (await controller.StartSpeech(new SpeechStartBody("Hi", null, null, null, 4), CancellationToken.None))
            .Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(403);
        (await controller.GetJob(Guid.NewGuid(), CancellationToken.None)).Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(403);
        f.Charges.Holds.Should().BeEmpty();
    }

    [Fact]
    public void The_routes_are_exactly_the_documented_ones_behind_the_device_filter()
    {
        Type type = typeof(DeviceCloudController);
        type.GetCustomAttribute<RouteAttribute>()!.Template.Should().Be("api/v1/device/cloud");
        type.GetCustomAttribute<ServiceFilterAttribute>()!.ServiceType.Should().Be(typeof(DeviceAuthenticationFilter));

        string[] routes = type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .SelectMany(m => m.GetCustomAttributes<HttpMethodAttribute>())
            .Select(a => $"{a.HttpMethods.Single()} {a.Template}")
            .Order()
            .ToArray();

        routes.Should().Equal(
            "GET account",
            "GET jobs/{jobId:guid}",
            "GET jobs/{jobId:guid}/result",
            "POST image/estimate",
            "POST image/start",
            "POST jobs/{jobId:guid}/cancel",
            "POST speech/estimate",
            "POST speech/start",
            "POST video/estimate",
            "POST video/start");
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    [InlineData(true, false, false)]
    public async Task A_cloned_voices_vendor_id_is_never_taken_from_the_client(bool consented, bool revoked, bool otherOrganization)
    {
        Fixture f = new();
        await f.SeedVoiceAsync("clone-1", ProjectVoiceSource.Cloned, consented, revoked, otherOrganization ? Guid.NewGuid() : null);

        DeviceCloudRefusal refusal = (await f.Service().StartSpeechAsync(
            f.Device, new SpeechStartBody("Hello there", "clone-1", null, null, 4), CancellationToken.None)).Refusal!;

        refusal.Code.Should().Be("CLOUD_VOICE_NOT_ALLOWED");
        refusal.Status.Should().Be(400);
        f.Charges.Holds.Should().BeEmpty();
        (await f.Db.DeviceCloudJobs.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task A_vendor_id_shared_with_a_revoked_clone_is_refused_even_beside_a_library_row()
    {
        Fixture f = new();
        await f.SeedVoiceAsync("clone-2", ProjectVoiceSource.Cloned, true, true);
        await f.SeedVoiceAsync("clone-2", ProjectVoiceSource.Library);

        DeviceCloudRefusal refusal = (await f.Service().EstimateSpeechAsync(
            f.Device, new SpeechRequestBody("Hello there", "clone-2", null, null), CancellationToken.None)).Refusal!;

        refusal.Code.Should().Be("CLOUD_VOICE_NOT_ALLOWED");
    }

    [Fact]
    public async Task A_consented_voice_of_the_workspace_is_spoken_through_its_resolved_vendor_id()
    {
        Fixture f = new();
        f.RecordSpokenVoice();
        Guid voiceId = await f.SeedVoiceAsync("clone-3", ProjectVoiceSource.Cloned);

        Guid jobId = (await f.Service().StartSpeechAsync(
            f.Device, new SpeechStartBody("Hello there", voiceId.ToString(), null, null, 4), CancellationToken.None)).Value!.JobId;
        await f.Processor().StepAsync(jobId, CancellationToken.None);

        f.SpokenVoice.Should().Be("clone-3");
        (await f.Db.DeviceCloudJobs.SingleAsync()).State.Should().Be("succeeded");
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    public async Task A_voice_the_workspace_may_not_speak_is_refused_by_its_id(bool consented, bool revoked, bool otherOrganization)
    {
        Fixture f = new();
        Guid voiceId = await f.SeedVoiceAsync("clone-4", ProjectVoiceSource.Cloned, consented, revoked, otherOrganization ? Guid.NewGuid() : null);

        DeviceCloudRefusal refusal = (await f.Service().StartSpeechAsync(
            f.Device, new SpeechStartBody("Hello there", voiceId.ToString(), null, null, 4), CancellationToken.None)).Refusal!;

        refusal.Code.Should().Be("CLOUD_VOICE_NOT_ALLOWED");
        f.Charges.Holds.Should().BeEmpty();
    }

    [Fact]
    public async Task A_stock_voice_id_and_a_library_voice_pass_through_unchanged()
    {
        Fixture f = new();
        f.RecordSpokenVoice();
        await f.SeedVoiceAsync("library-1", ProjectVoiceSource.Library);

        Guid stock = (await f.Service().StartSpeechAsync(
            f.Device, new SpeechStartBody("Hello there", "alloy", null, null, 4), CancellationToken.None)).Value!.JobId;
        await f.Processor().StepAsync(stock, CancellationToken.None);
        f.SpokenVoice.Should().Be("alloy");

        Guid library = (await f.Service().StartSpeechAsync(
            f.Device, new SpeechStartBody("Hello there", "library-1", null, null, 4), CancellationToken.None)).Value!.JobId;
        await f.Processor().StepAsync(library, CancellationToken.None);
        f.SpokenVoice.Should().Be("library-1");
    }

    [Fact]
    public async Task A_vendor_id_that_is_neither_stock_nor_a_library_voice_of_the_workspace_is_refused()
    {
        Fixture f = new();
        await f.SeedVoiceAsync("elsewhere-1", ProjectVoiceSource.Library, organizationId: Guid.NewGuid());

        foreach (string id in new[] { "never-seen", "elsewhere-1" })
        {
            DeviceCloudRefusal refusal = (await f.Service().EstimateSpeechAsync(
                f.Device, new SpeechRequestBody("Hello there", id, null, null), CancellationToken.None)).Refusal!;
            refusal.Code.Should().Be("CLOUD_VOICE_NOT_ALLOWED");
        }
    }

    [Fact]
    public async Task A_voice_revoked_after_the_start_fails_the_job_before_the_provider_and_releases_the_hold()
    {
        Fixture f = new();
        Guid voiceId = await f.SeedVoiceAsync("clone-5", ProjectVoiceSource.Cloned);
        Guid jobId = (await f.Service().StartSpeechAsync(
            f.Device, new SpeechStartBody("Hello there", voiceId.ToString(), null, null, 4), CancellationToken.None)).Value!.JobId;
        ProjectVoice voice = await f.Db.ProjectVoices.SingleAsync();
        voice.ConsentRevokedAt = Now.UtcDateTime;
        await f.Db.SaveChangesAsync();

        await f.Processor().StepAsync(jobId, CancellationToken.None);

        DeviceCloudJob job = await f.Db.DeviceCloudJobs.SingleAsync();
        job.State.Should().Be("failed");
        job.ErrorCode.Should().Be("CLOUD_VOICE_NOT_ALLOWED");
        f.SpeechClient.Verify(c => c.SynthesizeAsync(It.IsAny<SpeechRequest>(), It.IsAny<CancellationToken>()), Times.Never);
        f.Charges.Released.Should().ContainSingle();
        f.Charges.Settled.Should().BeEmpty();
    }

    [Fact]
    public async Task A_cancel_that_lands_before_the_worker_claims_the_job_stops_the_provider_call()
    {
        Fixture f = new();
        Guid jobId = (await f.Service().StartSpeechAsync(
            f.Device, new SpeechStartBody("Hello there", null, null, null, 4), CancellationToken.None)).Value!.JobId;
        (await f.Db.DeviceCloudJobs.SingleAsync()).State.Should().Be("queued");
        await using InferenceApiDbContext other = f.OtherContext();
        DeviceCloudService canceller = f.Service(other);
        await canceller.CancelAsync(await other.DeviceCloudJobs.SingleAsync(), CancellationToken.None);

        await f.Processor().StepAsync(jobId, CancellationToken.None);

        f.SpeechClient.Verify(c => c.SynthesizeAsync(It.IsAny<SpeechRequest>(), It.IsAny<CancellationToken>()), Times.Never);
        (await f.OtherContext().DeviceCloudJobs.SingleAsync()).State.Should().Be("cancelled");
        f.Charges.Released.Should().ContainSingle();
        f.Charges.Settled.Should().BeEmpty();
    }

    [Fact]
    public async Task A_speech_job_cancelled_while_the_provider_works_is_charged_and_not_delivered()
    {
        Fixture f = new();
        Guid jobId = (await f.Service().StartSpeechAsync(
            f.Device, new SpeechStartBody("Hello there", null, null, null, 4), CancellationToken.None)).Value!.JobId;
        f.SpeechClient.Setup(c => c.SynthesizeAsync(It.IsAny<SpeechRequest>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                await using InferenceApiDbContext other = f.OtherContext();
                await f.Service(other).CancelAsync(await other.DeviceCloudJobs.SingleAsync(), CancellationToken.None);
                return new SynthesizedSpeech(new MemoryStream(f.Wav), "audio/wav");
            });

        await f.Processor().StepAsync(jobId, CancellationToken.None);

        await using InferenceApiDbContext check = f.OtherContext();
        DeviceCloudJob job = await check.DeviceCloudJobs.SingleAsync();
        job.State.Should().Be("cancelled");
        job.ResultStorageKey.Should().BeNull();
        f.Charges.Settled.Should().ContainSingle().Which.ActualMillis.Should().Be(4_000);
        f.Charges.Released.Should().BeEmpty();
    }

    [Fact]
    public async Task A_video_cancelled_after_it_was_submitted_is_charged_instead_of_released()
    {
        Fixture f = new();
        Guid jobId = (await f.Service().StartVideoAsync(
            f.Device, new VideoStartBody("A boat", 5, "720p", "16:9", 4), CancellationToken.None)).Value!.JobId;
        await f.Processor().StepAsync(jobId, CancellationToken.None);
        await using InferenceApiDbContext other = f.OtherContext();

        DeviceCloudJob cancelled = await f.Service(other).CancelAsync(await other.DeviceCloudJobs.SingleAsync(), CancellationToken.None);
        f.Poll = new ExternalJobStatus(ExternalJobState.Succeeded, "https://provider.invalid/clip.mp4", null);
        await f.Processor().StepAsync(jobId, CancellationToken.None);

        cancelled.State.Should().Be("cancelled");
        f.Charges.Settled.Should().ContainSingle().Which.ActualMillis.Should().Be(4_000);
        f.Charges.Released.Should().BeEmpty();
        f.Stored.Should().BeEmpty();
        (await f.OtherContext().DeviceCloudJobs.SingleAsync()).State.Should().Be("cancelled");
    }

    [Fact]
    public async Task Two_cancels_close_the_hold_once()
    {
        Fixture f = new();
        await f.Service().StartVideoAsync(
            f.Device, new VideoStartBody("A boat", 5, "720p", "16:9", 4), CancellationToken.None);
        await using InferenceApiDbContext first = f.OtherContext();
        await using InferenceApiDbContext second = f.OtherContext();
        DeviceCloudJob a = await first.DeviceCloudJobs.SingleAsync();
        DeviceCloudJob b = await second.DeviceCloudJobs.SingleAsync();

        await f.Service(first).CancelAsync(a, CancellationToken.None);
        await f.Service(second).CancelAsync(b, CancellationToken.None);

        f.Charges.Released.Should().ContainSingle();
    }

    private static async Task MarkRunningAsync(InferenceApiDbContext db, Guid jobId, string? claimedBy, DateTime? leaseExpiresAt, string? remoteJobId = null)
    {
        DeviceCloudJob job = await db.DeviceCloudJobs.SingleAsync(j => j.Id == jobId);
        job.State = "running";
        job.ClaimedBy = claimedBy;
        job.LeaseExpiresAt = leaseExpiresAt;
        job.RemoteJobId = remoteJobId;
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task A_running_job_with_a_live_lease_is_not_claimed_by_another_worker()
    {
        Fixture f = new();
        Guid jobId = (await f.Service().StartSpeechAsync(
            f.Device, new SpeechStartBody("Hello there", null, null, null, 4), CancellationToken.None)).Value!.JobId;
        await MarkRunningAsync(f.Db, jobId, "other-replica", Now.UtcDateTime.AddMinutes(2));

        await f.Processor(f.OtherContext()).StepAsync(jobId, CancellationToken.None);

        f.SpeechClient.Verify(c => c.SynthesizeAsync(It.IsAny<SpeechRequest>(), It.IsAny<CancellationToken>()), Times.Never);
        (await f.Db.DeviceCloudJobs.SingleAsync()).State.Should().Be("running");
        f.Charges.Settled.Should().BeEmpty();
        f.Charges.Released.Should().BeEmpty();
    }

    [Fact]
    public async Task A_second_worker_stepping_while_the_first_is_in_the_provider_call_does_not_call_the_provider_again()
    {
        Fixture f = new();
        Guid jobId = (await f.Service().StartSpeechAsync(
            f.Device, new SpeechStartBody("Hello there", null, null, null, 4), CancellationToken.None)).Value!.JobId;
        DeviceCloudJobProcessor second = f.Processor(f.OtherContext());
        f.SpeechClient.Setup(c => c.SynthesizeAsync(It.IsAny<SpeechRequest>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                await second.StepAsync(jobId, CancellationToken.None);
                return new SynthesizedSpeech(new MemoryStream(f.Wav), "audio/wav");
            });

        await f.Processor().StepAsync(jobId, CancellationToken.None);

        f.SpeechClient.Verify(c => c.SynthesizeAsync(It.IsAny<SpeechRequest>(), It.IsAny<CancellationToken>()), Times.Once);
        (await f.Db.DeviceCloudJobs.SingleAsync()).State.Should().Be("succeeded");
        f.Charges.Settled.Should().ContainSingle();
    }

    [Fact]
    public async Task A_speech_job_abandoned_in_the_provider_call_is_failed_and_charged_never_run_again()
    {
        Fixture f = new();
        Guid jobId = (await f.Service().StartSpeechAsync(
            f.Device, new SpeechStartBody("Hello there", null, null, null, 4), CancellationToken.None)).Value!.JobId;
        await MarkRunningAsync(f.Db, jobId, "crashed-replica", Now.UtcDateTime.AddMinutes(1), DeviceCloudJobStates.ProviderCallMarker);
        f.Clock.Advance(TimeSpan.FromMinutes(30));

        await f.Processor().StepAsync(jobId, CancellationToken.None);

        f.SpeechClient.Verify(c => c.SynthesizeAsync(It.IsAny<SpeechRequest>(), It.IsAny<CancellationToken>()), Times.Never);
        DeviceCloudJob job = await f.Db.DeviceCloudJobs.SingleAsync();
        job.State.Should().Be("failed");
        job.ErrorCode.Should().Be("CLOUD_JOB_INTERRUPTED");
        f.Charges.Settled.Should().ContainSingle().Which.ActualMillis.Should().Be(job.HoldMillis);
        f.Charges.Released.Should().BeEmpty();
    }

    [Fact]
    public async Task A_job_abandoned_after_the_claim_but_before_any_provider_call_releases_the_hold()
    {
        Fixture f = new();
        Guid jobId = (await f.Service().StartSpeechAsync(
            f.Device, new SpeechStartBody("Hello there", null, null, null, 4), CancellationToken.None)).Value!.JobId;
        await MarkRunningAsync(f.Db, jobId, "crashed-replica", Now.UtcDateTime.AddMinutes(1));
        f.Clock.Advance(TimeSpan.FromMinutes(30));

        await f.Processor().StepAsync(jobId, CancellationToken.None);

        f.SpeechClient.Verify(c => c.SynthesizeAsync(It.IsAny<SpeechRequest>(), It.IsAny<CancellationToken>()), Times.Never);
        (await f.Db.DeviceCloudJobs.SingleAsync()).ErrorCode.Should().Be("CLOUD_JOB_INTERRUPTED");
        f.Charges.Released.Should().ContainSingle();
        f.Charges.Settled.Should().BeEmpty();
    }

    [Fact]
    public async Task Cancelling_a_running_job_releases_the_hold_only_when_no_provider_call_was_made()
    {
        Fixture f = new();
        Guid untouched = (await f.Service().StartSpeechAsync(
            f.Device, new SpeechStartBody("Hello there", null, null, null, 4), CancellationToken.None)).Value!.JobId;
        await MarkRunningAsync(f.Db, untouched, "replica", Now.UtcDateTime.AddMinutes(1));
        await f.Service().CancelAsync(await f.Db.DeviceCloudJobs.SingleAsync(j => j.Id == untouched), CancellationToken.None);
        f.Charges.Released.Should().ContainSingle();
        f.Charges.Settled.Should().BeEmpty();

        Guid submitted = (await f.Service().StartSpeechAsync(
            f.Device, new SpeechStartBody("Hello there", null, null, null, 4), CancellationToken.None)).Value!.JobId;
        await MarkRunningAsync(f.Db, submitted, "replica", Now.UtcDateTime.AddMinutes(1), DeviceCloudJobStates.ProviderCallMarker);
        await f.Service().CancelAsync(await f.Db.DeviceCloudJobs.SingleAsync(j => j.Id == submitted), CancellationToken.None);
        f.Charges.Released.Should().ContainSingle();
        f.Charges.Settled.Should().ContainSingle();
    }

    [Fact]
    public async Task A_cancel_that_read_the_job_before_the_provider_call_was_marked_still_charges_once()
    {
        Fixture f = new();
        Guid jobId = (await f.Service().StartSpeechAsync(
            f.Device, new SpeechStartBody("Hello there", null, null, null, 4), CancellationToken.None)).Value!.JobId;
        await MarkRunningAsync(f.Db, jobId, "replica", Now.UtcDateTime.AddMinutes(1));
        await using InferenceApiDbContext canceller = f.OtherContext();
        DeviceCloudJob stale = await canceller.DeviceCloudJobs.SingleAsync(j => j.Id == jobId);

        await using (InferenceApiDbContext worker = f.OtherContext())
        {
            DeviceCloudJob marked = await worker.DeviceCloudJobs.SingleAsync(j => j.Id == jobId);
            marked.RemoteJobId = DeviceCloudJobStates.ProviderCallMarker;
            marked.ClaimedBy = "replica" + DeviceCloudJobStates.ProviderCalledSuffix;
            await worker.SaveChangesAsync();
        }

        DeviceCloudJob after = await f.Service(canceller).CancelAsync(stale, CancellationToken.None);

        after.State.Should().Be("cancelled");
        f.Charges.Released.Should().BeEmpty();
        f.Charges.Settled.Should().ContainSingle();
    }

    [Fact]
    public async Task The_reconciler_closes_the_hold_of_a_terminal_job_whose_close_never_ran()
    {
        Fixture f = new();
        Guid charged = (await f.Service().StartSpeechAsync(
            f.Device, new SpeechStartBody("Hello there", null, null, null, 4), CancellationToken.None)).Value!.JobId;
        Guid free = (await f.Service().StartSpeechAsync(
            f.Device, new SpeechStartBody("Hello there", null, null, null, 4), CancellationToken.None)).Value!.JobId;
        foreach ((Guid id, string state, long millis) in new[] { (charged, "succeeded", 4_000L), (free, "failed", 0L) })
        {
            DeviceCloudJob job = await f.Db.DeviceCloudJobs.SingleAsync(j => j.Id == id);
            job.State = state;
            job.CreditsChargedMillis = millis;
            job.CompletedAt = Now.UtcDateTime;
            await f.Db.SaveChangesAsync();
        }

        await f.Processor().ReconcileHoldsAsync(CancellationToken.None);
        f.Charges.Settled.Should().BeEmpty();
        f.Clock.Advance(TimeSpan.FromMinutes(10));
        await f.Processor().ReconcileHoldsAsync(CancellationToken.None);
        await f.Processor().ReconcileHoldsAsync(CancellationToken.None);

        f.Charges.Settled.Should().ContainSingle().Which.ActualMillis.Should().Be(4_000);
        f.Charges.Released.Should().ContainSingle();
        (await f.Db.DeviceCloudJobs.AllAsync(j => j.HoldClosed)).Should().BeTrue();
    }

    [Fact]
    public async Task A_charged_cancel_reports_the_credits_charged_and_a_free_one_does_not()
    {
        Fixture f = new();
        Guid started = (await f.Service().StartSpeechAsync(
            f.Device, new SpeechStartBody("Hello there", null, null, null, 4), CancellationToken.None)).Value!.JobId;
        await MarkRunningAsync(f.Db, started, "replica", Now.UtcDateTime.AddMinutes(1), DeviceCloudJobStates.ProviderCallMarker);
        Guid queued = (await f.Service().StartSpeechAsync(
            f.Device, new SpeechStartBody("Hello there", null, null, null, 4), CancellationToken.None)).Value!.JobId;

        DeviceCloudJob chargedJob = await f.Service().CancelAsync(await f.Db.DeviceCloudJobs.SingleAsync(j => j.Id == started), CancellationToken.None);
        DeviceCloudJob freeJob = await f.Service().CancelAsync(await f.Db.DeviceCloudJobs.SingleAsync(j => j.Id == queued), CancellationToken.None);

        DeviceCloudService.Describe(chargedJob).CreditsCharged.Should().Be(4);
        DeviceCloudService.Describe(freeJob).CreditsCharged.Should().BeNull();
    }

    [Fact]
    public async Task A_result_whose_object_is_missing_is_a_410_not_a_500()
    {
        Fixture f = new();
        Guid jobId = (await f.Service().StartSpeechAsync(
            f.Device, new SpeechStartBody("Hello there", null, null, null, 4), CancellationToken.None)).Value!.JobId;
        await f.Processor().StepAsync(jobId, CancellationToken.None);
        f.Storage.Setup(s => s.DownloadAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new FileNotFoundException());

        ObjectResult gone = (await f.Controller().GetResult(jobId, CancellationToken.None)).Should().BeOfType<ObjectResult>().Subject;

        gone.StatusCode.Should().Be(410);
        System.Text.Json.JsonSerializer.SerializeToElement(gone.Value).GetProperty("code").GetString().Should().Be("CLOUD_RESULT_EXPIRED");
    }

    [Fact]
    public async Task A_result_swept_from_the_bucket_is_a_410_not_a_500()
    {
        Fixture f = new();
        Guid jobId = (await f.Service().StartSpeechAsync(
            f.Device, new SpeechStartBody("Hello there", null, null, null, 4), CancellationToken.None)).Value!.JobId;
        await f.Processor().StepAsync(jobId, CancellationToken.None);
        f.Storage.Setup(s => s.DownloadAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Amazon.S3.AmazonS3Exception("NoSuchKey") { StatusCode = System.Net.HttpStatusCode.NotFound });

        ObjectResult gone = (await f.Controller().GetResult(jobId, CancellationToken.None)).Should().BeOfType<ObjectResult>().Subject;

        gone.StatusCode.Should().Be(410);
        System.Text.Json.JsonSerializer.SerializeToElement(gone.Value).GetProperty("code").GetString().Should().Be("CLOUD_RESULT_EXPIRED");
    }

    [Fact]
    public async Task An_interrupted_job_that_was_charged_reports_the_credits_charged()
    {
        Fixture f = new();
        Guid jobId = (await f.Service().StartSpeechAsync(
            f.Device, new SpeechStartBody("Hello there", null, null, null, 4), CancellationToken.None)).Value!.JobId;
        await MarkRunningAsync(f.Db, jobId, "crashed-replica", Now.UtcDateTime.AddMinutes(1), DeviceCloudJobStates.ProviderCallMarker);
        f.Clock.Advance(TimeSpan.FromMinutes(30));

        await f.Processor().StepAsync(jobId, CancellationToken.None);

        DeviceCloudJob job = await f.Db.DeviceCloudJobs.SingleAsync();
        job.ErrorCode.Should().Be("CLOUD_JOB_INTERRUPTED");
        DeviceCloudService.Describe(job).CreditsCharged.Should().Be(4);
    }

    [Fact]
    public async Task A_slow_result_upload_is_not_failed_as_interrupted_by_another_worker()
    {
        Fixture f = new();
        Guid jobId = (await f.Service().StartSpeechAsync(
            f.Device, new SpeechStartBody("Hello there", null, null, null, 4), CancellationToken.None)).Value!.JobId;
        DeviceCloudJobProcessor second = f.Processor(f.OtherContext());
        f.SpeechClient.Setup(c => c.SynthesizeAsync(It.IsAny<SpeechRequest>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                f.Clock.Advance(TimeSpan.FromMinutes(3) + TimeSpan.FromSeconds(50));
                return Task.FromResult(new SynthesizedSpeech(new MemoryStream(f.Wav), "audio/wav"));
            });
        f.Storage.Setup(s => s.UploadAsync(
                It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>(), It.IsAny<CancellationToken>(), It.IsAny<string>(), It.IsAny<string?>()))
            .Returns(async (Guid projectId, Guid fileId, Stream content, string fileName, string _, IReadOnlyDictionary<string, string>? _, CancellationToken _, string category, string? _) =>
            {
                f.Clock.Advance(TimeSpan.FromMinutes(2));
                await second.StepAsync(jobId, CancellationToken.None);
                string key = $"projects/{projectId}/{category}/{fileId}{Path.GetExtension(fileName)}";
                return new StoredFileObject(key, "bucket", $"projects/{projectId}/{category}/", null, category, fileName, fileName, null, fileName);
            });

        await f.Processor().StepAsync(jobId, CancellationToken.None);

        await using InferenceApiDbContext fresh = f.OtherContext();
        DeviceCloudJob job = await fresh.DeviceCloudJobs.SingleAsync();
        job.ErrorCode.Should().BeNull();
        job.State.Should().Be("succeeded");
        f.Charges.Settled.Should().ContainSingle();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(16)]
    public async Task Two_workers_finishing_the_same_video_leave_one_stored_result_that_is_never_deleted(int advanceMinutes)
    {
        Fixture f = new();
        Guid jobId = (await f.Service().StartVideoAsync(
            f.Device, new VideoStartBody("A boat", 5, "720p", "16:9", 4), CancellationToken.None)).Value!.JobId;
        await f.Processor().StepAsync(jobId, CancellationToken.None);
        f.Poll = new ExternalJobStatus(ExternalJobState.Succeeded, "https://provider.invalid/clip.mp4", null);
        DeviceCloudJobProcessor second = f.Processor(f.OtherContext());
        bool raced = false;
        f.VideoClient.Setup(c => c.DownloadAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                if (!raced)
                {
                    raced = true;
                    f.Clock.Advance(TimeSpan.FromMinutes(advanceMinutes));
                    await second.StepAsync(jobId, CancellationToken.None);
                }

                return new MemoryStream(f.Clip);
            });

        await f.Processor().StepAsync(jobId, CancellationToken.None);

        DeviceCloudJob job = await f.OtherContext().DeviceCloudJobs.SingleAsync();
        job.State.Should().Be("succeeded");
        f.Charges.Settled.Should().ContainSingle();
        f.Charges.Released.Should().BeEmpty();
        f.Stored.Should().ContainKey(job.ResultStorageKey!);
        f.Deleted.Should().NotContain(job.ResultStorageKey!);
    }

    [Fact]
    public async Task The_lease_covers_the_provider_call_and_not_only_the_upload()
    {
        Fixture f = new();
        Guid jobId = (await f.Service().StartSpeechAsync(
            f.Device, new SpeechStartBody("Hello there", null, null, null, 4), CancellationToken.None)).Value!.JobId;
        DateTime? leaseDuringCall = null;
        f.SpeechClient.Setup(c => c.SynthesizeAsync(It.IsAny<SpeechRequest>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                leaseDuringCall = (await f.OtherContext().DeviceCloudJobs.SingleAsync()).LeaseExpiresAt;
                return new SynthesizedSpeech(new MemoryStream(f.Wav), "audio/wav");
            });

        await f.Processor().StepAsync(jobId, CancellationToken.None);

        leaseDuringCall.Should().BeOnOrAfter(Now.UtcDateTime + TimeSpan.FromMinutes(15));
    }

    [Fact]
    public async Task A_video_abandoned_before_its_provider_id_was_saved_is_failed_and_charged_never_submitted_again()
    {
        Fixture f = new();
        Guid jobId = (await f.Service().StartVideoAsync(
            f.Device, new VideoStartBody("A boat", 5, "720p", "16:9", 4), CancellationToken.None)).Value!.JobId;
        await MarkRunningAsync(f.Db, jobId, "crashed-replica", Now.UtcDateTime.AddMinutes(1), DeviceCloudJobStates.ProviderCallMarker);
        f.Clock.Advance(TimeSpan.FromMinutes(30));

        await f.Processor().StepAsync(jobId, CancellationToken.None);

        f.VideoClient.Verify(c => c.SubmitAsync(It.IsAny<VideoGenerationRequest>(), It.IsAny<CancellationToken>()), Times.Never);
        (await f.Db.DeviceCloudJobs.SingleAsync()).ErrorCode.Should().Be("CLOUD_JOB_INTERRUPTED");
        f.Charges.Settled.Should().ContainSingle();
    }

    [Fact]
    public async Task A_video_with_a_provider_id_is_polled_again_after_a_restart_and_never_resubmitted()
    {
        Fixture f = new();
        Guid jobId = (await f.Service().StartVideoAsync(
            f.Device, new VideoStartBody("A boat", 5, "720p", "16:9", 4), CancellationToken.None)).Value!.JobId;
        await MarkRunningAsync(f.Db, jobId, "crashed-replica", Now.UtcDateTime.AddMinutes(1), "remote-1");
        f.Clock.Advance(TimeSpan.FromMinutes(5));
        f.Poll = new ExternalJobStatus(ExternalJobState.Running, null, null);

        await f.Processor().StepAsync(jobId, CancellationToken.None);

        f.VideoClient.Verify(c => c.SubmitAsync(It.IsAny<VideoGenerationRequest>(), It.IsAny<CancellationToken>()), Times.Never);
        f.VideoClient.Verify(c => c.PollAsync(It.IsAny<ExternalJobHandle>(), It.IsAny<CancellationToken>()), Times.Once);
        (await f.Db.DeviceCloudJobs.SingleAsync()).State.Should().Be("running");
    }

    [Fact]
    public async Task A_start_that_loses_the_open_job_race_is_refused_and_releases_its_hold()
    {
        Fixture f = new() { MaxOpenJobsPerDevice = 1 };
        f.Moderation.Setup(m => m.ModerateAsync(It.IsAny<ModerationInput>(), It.IsAny<ModerationAttribution>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                f.Moderation.Reset();
                f.Moderation.Setup(m => m.ModerateAsync(It.IsAny<ModerationInput>(), It.IsAny<ModerationAttribution>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync(new ModerationDecision(ModerationAction.Allow, true, false, null, string.Empty, "sha"));
                await f.Service(f.OtherContext()).StartSpeechAsync(
                    f.Device, new SpeechStartBody("Rival", null, null, null, 4), CancellationToken.None);
                return new ModerationDecision(ModerationAction.Allow, true, false, null, string.Empty, "sha");
            });

        DeviceCloudRefusal refusal = (await f.Service().StartSpeechAsync(
            f.Device, new SpeechStartBody("Hello there", null, null, null, 4), CancellationToken.None)).Refusal!;

        refusal.Code.Should().Be("CLOUD_TOO_MANY_JOBS");
        (await f.Db.DeviceCloudJobs.CountAsync(j => j.State == "queued" || j.State == "running")).Should().Be(1);
        f.Charges.Released.Should().ContainSingle();
    }

    private static string Png(int extra = 8) => Convert.ToBase64String(PngBytes(extra));

    private static byte[] PngBytes(int extra = 8)
    {
        byte[] bytes = new byte[24 + extra];
        new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }.CopyTo(bytes, 0);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(16), 1);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(20), 1);
        return bytes;
    }

    private static ImageStartBody Generate(string prompt = "A red fox", string? ratio = "1:1", double? accept = 4) =>
        new("generate", prompt, ratio, null, accept);

    private static ImageStartBody Edit(string? source, string prompt = "Make it night", double? accept = 4) =>
        new("edit", prompt, null, source, accept);

    [Fact]
    public async Task Account_reports_image_generation_as_a_feature()
    {
        Fixture f = new();

        DeviceCloudAccountResponse account = await f.Service().AccountAsync(f.Device, CancellationToken.None);

        account.Features.ImageGeneration.Should().BeTrue();
    }

    [Fact]
    public async Task An_image_estimate_answers_one_unit_credits_without_holding_or_calling_a_provider()
    {
        Fixture f = new();

        DeviceCloudEstimateResponse estimate = (await f.Service().EstimateImageAsync(
            f.Device, new ImageRequestBody("generate", "A red fox", "16:9", null), CancellationToken.None)).Value!;

        estimate.Credits.Should().Be(4);
        estimate.Affordable.Should().BeTrue();
        f.Charges.Holds.Should().BeEmpty();
        f.Charges.Estimates.Should().ContainSingle().Which.Capability.Should().Be(InferenceProviderCapability.ImageGeneration);
        f.ImageClient.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task An_edit_estimate_prices_the_edit_capability_and_stages_nothing()
    {
        Fixture f = new();

        await f.Service().EstimateImageAsync(f.Device, new ImageRequestBody("edit", "Night", null, Png()), CancellationToken.None);

        f.Charges.Estimates.Should().ContainSingle().Which.Capability.Should().Be(InferenceProviderCapability.ImageEdit);
        f.Stored.Should().BeEmpty();
    }

    [Fact]
    public async Task A_picture_generates_with_no_voice_or_consent_record_and_settles_at_the_estimate()
    {
        Fixture f = new();
        Guid jobId = (await f.Service().StartImageAsync(f.Device, Generate(), CancellationToken.None)).Value!.JobId;
        f.ImageClient.Verify(c => c.GenerateAsync(It.IsAny<ImageGenerationRequest>(), It.IsAny<CancellationToken>()), Times.Never);

        await f.Processor().StepAsync(jobId, CancellationToken.None);

        DeviceCloudJob job = await f.Db.DeviceCloudJobs.SingleAsync();
        job.State.Should().Be("succeeded");
        job.ContentType.Should().Be("image/png");
        (await f.Db.ProjectVoices.CountAsync()).Should().Be(0);
        f.Stored.Values.Single().Should().Equal(f.Picture);
        f.ImageClient.Verify(c => c.GenerateAsync(
            It.Is<ImageGenerationRequest>(r => r.Prompt == "A red fox" && r.AspectRatio == "1:1" && r.Count == 1), It.IsAny<CancellationToken>()), Times.Once);
        f.Charges.Settled.Should().ContainSingle().Which.ActualMillis.Should().Be(4_000);
    }

    [Fact]
    public async Task An_edit_stages_the_source_under_the_job_key_sends_it_and_deletes_it_with_the_job()
    {
        Fixture f = new();
        Guid jobId = (await f.Service().StartImageAsync(f.Device, Edit(Png()), CancellationToken.None)).Value!.JobId;
        string sourceKey = f.Stored.Keys.Single();
        sourceKey.Should().Contain(jobId.ToString());
        DeviceCloudWork.Read((await f.Db.DeviceCloudJobs.SingleAsync()).RequestJson)!.SourceKey.Should().Be(sourceKey);

        await f.Processor().StepAsync(jobId, CancellationToken.None);

        f.ImageClient.Verify(c => c.EditAsync(
            It.Is<ImageEditRequest>(r => r.SourceImageUrl.StartsWith("data:image/png;base64,") && r.NoVendorRetention), It.IsAny<CancellationToken>()), Times.Once);
        (await f.Db.DeviceCloudJobs.SingleAsync()).State.Should().Be("succeeded");
        f.Deleted.Should().Contain(sourceKey);
        f.Charges.Estimates.Should().OnlyContain(e => e.Capability == InferenceProviderCapability.ImageEdit);
    }

    [Fact]
    public async Task A_jpeg_result_is_served_as_jpeg_with_no_store_and_a_gone_result_is_a_410()
    {
        Fixture f = new();
        f.Picture = [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3];
        Guid jobId = (await f.Service().StartImageAsync(f.Device, Generate(), CancellationToken.None)).Value!.JobId;
        await f.Processor().StepAsync(jobId, CancellationToken.None);
        DeviceCloudController controller = f.Controller();

        FileStreamResult file = (await controller.GetResult(jobId, CancellationToken.None)).Should().BeOfType<FileStreamResult>().Subject;

        file.ContentType.Should().Be("image/jpeg");
        controller.Response.Headers.CacheControl.ToString().Should().Contain("no-store");
        controller.Response.Headers["Content-Disposition"].ToString().Should().Contain("image.jpg");

        f.Clock.Advance(TimeSpan.FromHours(25));
        await f.Processor().DeleteExpiredResultsAsync(CancellationToken.None);
        (await controller.GetResult(jobId, CancellationToken.None)).Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(410);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not base64 !!")]
    [InlineData("AAECAwQFBgcICQ==")]
    public async Task An_edit_with_a_missing_or_unreadable_source_is_a_named_400_and_takes_nothing(string? source)
    {
        Fixture f = new();

        DeviceCloudRefusal refusal = (await f.Service().StartImageAsync(f.Device, Edit(source), CancellationToken.None)).Refusal!;

        refusal.Status.Should().Be(400);
        refusal.Code.Should().Be("CLOUD_IMAGE_SOURCE_INVALID");
        f.Charges.Holds.Should().BeEmpty();
        f.Stored.Should().BeEmpty();
        (await f.Db.DeviceCloudJobs.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task A_source_above_the_limit_is_a_named_400_before_any_hold()
    {
        Fixture f = new() { MaxImageSourceBytes = 64 };

        DeviceCloudRefusal refusal = (await f.Service().StartImageAsync(f.Device, Edit(Png(200)), CancellationToken.None)).Refusal!;

        refusal.Status.Should().Be(400);
        refusal.Code.Should().Be("CLOUD_IMAGE_SOURCE_TOO_LARGE");
        f.Charges.Holds.Should().BeEmpty();
        f.Stored.Should().BeEmpty();
    }

    [Theory]
    [InlineData("generate", "", null, null)]
    [InlineData("generate", "A fox", "5:4", null)]
    [InlineData("generate", "A fox", null, "AAAA")]
    [InlineData("paint", "A fox", null, null)]
    [InlineData(null, "A fox", null, null)]
    public async Task A_malformed_image_request_is_a_named_400(string? mode, string prompt, string? ratio, string? source)
    {
        Fixture f = new();

        DeviceCloudRefusal refusal = (await f.Service().StartImageAsync(
            f.Device, new ImageStartBody(mode, prompt, ratio, source, 4), CancellationToken.None)).Refusal!;

        refusal.Code.Should().Be("CLOUD_REQUEST_INVALID");
        f.Charges.Holds.Should().BeEmpty();
    }

    [Fact]
    public async Task An_image_prompt_over_the_limit_is_refused()
    {
        Fixture f = new();

        DeviceCloudRefusal refusal = (await f.Service().StartImageAsync(
            f.Device, Generate(new string('a', 4001)), CancellationToken.None)).Refusal!;

        refusal.Code.Should().Be("CLOUD_REQUEST_INVALID");
    }

    [Fact]
    public async Task A_blocked_image_prompt_is_refused_before_any_hold_or_staging()
    {
        Fixture f = new() { Blocked = true };

        DeviceCloudRefusal refusal = (await f.Service().StartImageAsync(f.Device, Edit(Png()), CancellationToken.None)).Refusal!;

        refusal.Code.Should().Be("CONTENT_BLOCKED");
        f.Charges.Holds.Should().BeEmpty();
        f.Stored.Should().BeEmpty();
    }

    [Fact]
    public async Task An_image_start_without_the_accepted_estimate_is_a_409_and_stages_nothing()
    {
        Fixture f = new();

        DeviceCloudRefusal refusal = (await f.Service().StartImageAsync(f.Device, Edit(Png(), accept: 1), CancellationToken.None)).Refusal!;

        refusal.Status.Should().Be(409);
        refusal.Code.Should().Be("ESTIMATE_NOT_ACCEPTED");
        f.Charges.Holds.Should().BeEmpty();
        f.Stored.Should().BeEmpty();
    }

    [Fact]
    public async Task No_image_provider_is_a_named_404()
    {
        Fixture f = new() { ImageGeneration = null };

        DeviceCloudRefusal refusal = (await f.Service().StartImageAsync(f.Device, Generate(), CancellationToken.None)).Refusal!;

        refusal.Status.Should().Be(404);
        refusal.Code.Should().Be("CLOUD_PROVIDER_NOT_CONFIGURED");
    }

    [Fact]
    public async Task A_short_balance_for_an_edit_is_a_402_and_leaves_no_staged_source()
    {
        Fixture f = new(new FakeNonWorkflowCharges { RefuseHolds = true, AvailableMillis = 1_000 });

        DeviceCloudRefusal refusal = (await f.Service().StartImageAsync(f.Device, Edit(Png()), CancellationToken.None)).Refusal!;

        refusal.Status.Should().Be(402);
        f.Stored.Should().BeEmpty();
    }

    [Fact]
    public async Task Cancelling_a_queued_edit_releases_the_hold_deletes_the_source_and_never_calls_the_provider()
    {
        Fixture f = new();
        Guid jobId = (await f.Service().StartImageAsync(f.Device, Edit(Png()), CancellationToken.None)).Value!.JobId;
        string sourceKey = f.Stored.Keys.Single();
        await using InferenceApiDbContext other = f.OtherContext();
        await f.Service(other).CancelAsync(await other.DeviceCloudJobs.SingleAsync(), CancellationToken.None);

        await f.Processor().StepAsync(jobId, CancellationToken.None);

        f.ImageClient.Verify(c => c.EditAsync(It.IsAny<ImageEditRequest>(), It.IsAny<CancellationToken>()), Times.Never);
        f.Charges.Released.Should().ContainSingle();
        f.Charges.Settled.Should().BeEmpty();
        f.Deleted.Should().Contain(sourceKey);
    }

    [Fact]
    public async Task An_image_cancelled_while_the_provider_works_is_charged_and_not_delivered()
    {
        Fixture f = new();
        Guid jobId = (await f.Service().StartImageAsync(f.Device, Generate(), CancellationToken.None)).Value!.JobId;
        f.ImageClient.Setup(c => c.GenerateAsync(It.IsAny<ImageGenerationRequest>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                await using InferenceApiDbContext other = f.OtherContext();
                await f.Service(other).CancelAsync(await other.DeviceCloudJobs.SingleAsync(), CancellationToken.None);
                return f.Generated();
            });

        await f.Processor().StepAsync(jobId, CancellationToken.None);

        await using InferenceApiDbContext check = f.OtherContext();
        DeviceCloudJob job = await check.DeviceCloudJobs.SingleAsync();
        job.State.Should().Be("cancelled");
        job.ResultStorageKey.Should().BeNull();
        f.Charges.Settled.Should().ContainSingle().Which.ActualMillis.Should().Be(4_000);
        f.Charges.Released.Should().BeEmpty();
    }

    [Fact]
    public async Task An_image_provider_that_throws_fails_the_job_releases_the_hold_and_deletes_the_source()
    {
        Fixture f = new();
        Guid jobId = (await f.Service().StartImageAsync(f.Device, Edit(Png()), CancellationToken.None)).Value!.JobId;
        string sourceKey = f.Stored.Keys.Single();
        f.ImageClient.Setup(c => c.EditAsync(It.IsAny<ImageEditRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("vendor internal reason"));

        await f.Processor().StepAsync(jobId, CancellationToken.None);

        DeviceCloudJob job = await f.Db.DeviceCloudJobs.SingleAsync();
        job.State.Should().Be("failed");
        job.ErrorCode.Should().Be("CLOUD_PROVIDER_FAILED");
        job.Message.Should().NotContain("vendor");
        f.Charges.Released.Should().ContainSingle();
        f.Deleted.Should().Contain(sourceKey);
    }

    [Fact]
    public async Task A_provider_answer_with_no_picture_fails_the_job_and_releases_the_hold()
    {
        Fixture f = new();
        Guid jobId = (await f.Service().StartImageAsync(f.Device, Generate(), CancellationToken.None)).Value!.JobId;
        f.ImageClient.Setup(c => c.GenerateAsync(It.IsAny<ImageGenerationRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GeneratedImageSet([]));

        await f.Processor().StepAsync(jobId, CancellationToken.None);

        (await f.Db.DeviceCloudJobs.SingleAsync()).ErrorCode.Should().Be("CLOUD_RESULT_MISSING");
        f.Charges.Released.Should().ContainSingle();
    }

    [Fact]
    public async Task An_edit_whose_source_vanished_fails_before_the_provider_and_releases_the_hold()
    {
        Fixture f = new();
        Guid jobId = (await f.Service().StartImageAsync(f.Device, Edit(Png()), CancellationToken.None)).Value!.JobId;
        f.Stored.Clear();

        await f.Processor().StepAsync(jobId, CancellationToken.None);

        (await f.Db.DeviceCloudJobs.SingleAsync()).ErrorCode.Should().Be("CLOUD_IMAGE_SOURCE_INVALID");
        f.ImageClient.Verify(c => c.EditAsync(It.IsAny<ImageEditRequest>(), It.IsAny<CancellationToken>()), Times.Never);
        f.Charges.Released.Should().ContainSingle();
    }

    [Fact]
    public async Task An_image_job_abandoned_in_the_provider_call_is_failed_and_charged_never_called_again()
    {
        Fixture f = new();
        Guid jobId = (await f.Service().StartImageAsync(f.Device, Generate(), CancellationToken.None)).Value!.JobId;
        await MarkRunningAsync(f.Db, jobId, "dead-worker:called", Now.UtcDateTime.AddMinutes(-1), DeviceCloudJobStates.ProviderCallMarker);

        await f.Processor().StepAsync(jobId, CancellationToken.None);

        (await f.Db.DeviceCloudJobs.SingleAsync()).ErrorCode.Should().Be("CLOUD_JOB_INTERRUPTED");
        f.ImageClient.Verify(c => c.GenerateAsync(It.IsAny<ImageGenerationRequest>(), It.IsAny<CancellationToken>()), Times.Never);
        f.Charges.Settled.Should().ContainSingle().Which.ActualMillis.Should().Be(4_000);
    }

    [Fact]
    public async Task The_reconciler_closes_the_hold_of_a_finished_image_whose_close_never_ran()
    {
        Fixture f = new();
        Guid jobId = (await f.Service().StartImageAsync(f.Device, Generate(), CancellationToken.None)).Value!.JobId;
        await f.Processor().StepAsync(jobId, CancellationToken.None);
        DeviceCloudJob job = await f.Db.DeviceCloudJobs.SingleAsync();
        f.Charges.Settled.Clear();
        job.HoldClosed = false;
        await f.Db.SaveChangesAsync();
        f.Clock.Advance(TimeSpan.FromMinutes(10));

        (await f.Processor().ReconcileHoldsAsync(CancellationToken.None)).Should().Be(1);

        f.Charges.Settled.Should().ContainSingle();
    }

    [Fact]
    public async Task An_image_job_is_never_visible_to_another_computer()
    {
        Fixture f = new();
        Guid jobId = (await f.Service().StartImageAsync(f.Device, Generate(), CancellationToken.None)).Value!.JobId;
        DeviceContext other = new(Guid.NewGuid(), "Other", f.Device.OrganizationId, Guid.NewGuid());

        (await f.Service().FindAsync(other, jobId, CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task One_image_job_charges_the_hold_once_and_the_settle_equals_the_estimate_and_the_recorded_charge()
    {
        Fixture f = new();
        DeviceCloudEstimateResponse estimate = (await f.Service().EstimateImageAsync(
            f.Device, new ImageRequestBody("generate", "A red fox", "1:1", null), CancellationToken.None)).Value!;
        Guid jobId = (await f.Service().StartImageAsync(f.Device, Generate(accept: estimate.Credits), CancellationToken.None)).Value!.JobId;

        await f.Processor().StepAsync(jobId, CancellationToken.None);
        await f.Processor().StepAsync(jobId, CancellationToken.None);

        DeviceCloudJob job = await f.Db.DeviceCloudJobs.SingleAsync();
        long estimateMillis = (long)Math.Round(estimate.Credits * 1000);
        f.Charges.Holds.Should().ContainSingle().Which.EstimateMillis.Should().Be(estimateMillis);
        f.Charges.Settled.Should().ContainSingle().Which.ActualMillis.Should().Be(estimateMillis);
        f.Charges.Released.Should().BeEmpty();
        job.CreditsChargedMillis.Should().Be(estimateMillis);
        job.HoldMillis.Should().Be(estimateMillis);
        job.HoldClosed.Should().BeTrue();
        DeviceCloudService.Describe(job).CreditsCharged.Should().Be(estimate.Credits);
    }

    [Fact]
    public async Task The_metered_image_call_is_attributed_to_the_workspace_as_editor_usage_and_adds_no_second_debit()
    {
        Fixture f = new();
        CapturingSink sink = new();
        UsageRecorder recorder = new(new StaticPriceService(), sink, NullLogger<UsageRecorder>.Instance);
        f.ImageFactory.Setup(x => x.Get(It.IsAny<ResolvedImageProvider>()))
            .Returns((ResolvedImageProvider provider) => new MeteringImageClient(f.ImageClient.Object, provider, recorder));
        Guid jobId = (await f.Service().StartImageAsync(f.Device, Generate(), CancellationToken.None)).Value!.JobId;

        await f.Processor().StepAsync(jobId, CancellationToken.None);
        await recorder.StartAsync(CancellationToken.None);
        await recorder.StopAsync(CancellationToken.None);

        UsageEvent row = sink.Events.Should().ContainSingle().Subject;
        row.OrganizationId.Should().Be(f.Device.OrganizationId);
        row.Source.Should().Be(UsageSource.Editor);
        row.Source.Should().NotBe(UsageSource.Unattributed);
        f.Charges.Holds.Should().ContainSingle();
        f.Charges.Settled.Should().ContainSingle().Which.ActualMillis.Should().Be(4_000);
        f.Charges.Released.Should().BeEmpty();
    }

    [Fact]
    public async Task A_source_picture_is_sampled_and_screened_with_the_prompt()
    {
        Fixture f = new();
        ModerationInput? seen = null;
        f.Moderation.Setup(m => m.ModerateAsync(It.IsAny<ModerationInput>(), It.IsAny<ModerationAttribution>(), It.IsAny<CancellationToken>()))
            .Callback((ModerationInput input, ModerationAttribution _, CancellationToken _) => seen = input)
            .ReturnsAsync(new ModerationDecision(ModerationAction.Allow, true, false, null, string.Empty, "sha"));

        (await f.Service().StartImageAsync(f.Device, Edit(Png()), CancellationToken.None)).Value.Should().NotBeNull();

        seen!.Images.Should().ContainSingle().Which.Bytes.Should().Equal(9, 9, 9);
        f.Sampler.Verify(x => x.SampleAsync(It.IsAny<Stream>(), "image/png", It.IsAny<CancellationToken>()), Times.AtLeastOnce);
    }

    [Fact]
    public async Task A_blocked_source_picture_is_refused_on_estimate_and_start_with_nothing_held_or_staged()
    {
        Fixture f = new();
        f.Moderation.Setup(m => m.ModerateAsync(It.IsAny<ModerationInput>(), It.IsAny<ModerationAttribution>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ModerationInput input, ModerationAttribution _, CancellationToken _) => new ModerationDecision(
                input.Images.Count > 0 ? ModerationAction.Block : ModerationAction.Allow, true, false, null, "Not allowed.", "sha"));

        DeviceCloudRefusal estimate = (await f.Service().EstimateImageAsync(
            f.Device, new ImageRequestBody("edit", "Night", null, Png()), CancellationToken.None)).Refusal!;
        DeviceCloudRefusal start = (await f.Service().StartImageAsync(f.Device, Edit(Png()), CancellationToken.None)).Refusal!;

        estimate.Code.Should().Be("CONTENT_BLOCKED");
        start.Code.Should().Be("CONTENT_BLOCKED");
        f.Charges.Holds.Should().BeEmpty();
        f.Stored.Should().BeEmpty();
        (await f.Db.DeviceCloudJobs.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task A_sampler_failure_screens_the_prompt_only_and_proceeds_like_the_app()
    {
        Fixture f = new();
        f.Sampler.Setup(x => x.SampleAsync(It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("ffmpeg"));

        (await f.Service().StartImageAsync(f.Device, Edit(Png()), CancellationToken.None)).Value.Should().NotBeNull();

        f.Charges.Holds.Should().ContainSingle();
    }

    [Theory]
    [InlineData("failure")]
    [InlineData("empty")]
    public async Task A_sample_with_a_failure_or_no_frames_screens_the_prompt_only_and_proceeds_like_the_app(string kind)
    {
        Fixture f = new();
        ModerationInput? seen = null;
        f.Sampler.Setup(x => x.SampleAsync(It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ModerationMediaSample(
                kind == "failure" ? [] : [], null, ModerationContentKind.Text, kind == "failure" ? "decode failed" : null));
        f.Moderation.Setup(m => m.ModerateAsync(It.IsAny<ModerationInput>(), It.IsAny<ModerationAttribution>(), It.IsAny<CancellationToken>()))
            .Callback((ModerationInput input, ModerationAttribution _, CancellationToken _) => seen = input)
            .ReturnsAsync(new ModerationDecision(ModerationAction.Allow, true, false, null, string.Empty, "sha"));

        (await f.Service().StartImageAsync(f.Device, Edit(Png()), CancellationToken.None)).Value.Should().NotBeNull();

        seen!.Images.Should().BeEmpty();
        seen.Text.Should().Be("Make it night");
        f.Charges.Holds.Should().ContainSingle();
    }

    private static string PngWithSize(int width, int height)
    {
        byte[] bytes = PngBytes(40);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(16), (uint)width);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(20), (uint)height);
        return Convert.ToBase64String(bytes);
    }

    [Theory]
    [InlineData(9000, 10)]
    [InlineData(7000, 7000)]
    public async Task A_source_with_oversize_dimensions_is_refused_on_estimate_and_start_before_any_sampling(int width, int height)
    {
        Fixture f = new();

        DeviceCloudRefusal estimate = (await f.Service().EstimateImageAsync(
            f.Device, new ImageRequestBody("edit", "Night", null, PngWithSize(width, height)), CancellationToken.None)).Refusal!;
        DeviceCloudRefusal start = (await f.Service().StartImageAsync(f.Device, Edit(PngWithSize(width, height)), CancellationToken.None)).Refusal!;

        estimate.Code.Should().Be("CLOUD_IMAGE_SOURCE_TOO_LARGE");
        start.Code.Should().Be("CLOUD_IMAGE_SOURCE_TOO_LARGE");
        f.Sampler.VerifyNoOtherCalls();
        f.Moderation.Verify(m => m.ModerateAsync(It.IsAny<ModerationInput>(), It.IsAny<ModerationAttribution>(), It.IsAny<CancellationToken>()), Times.Never);
        f.Charges.Holds.Should().BeEmpty();
        f.Stored.Should().BeEmpty();
    }

    [Fact]
    public async Task A_source_within_the_dimension_limits_is_accepted()
    {
        Fixture f = new();

        (await f.Service().StartImageAsync(f.Device, Edit(PngWithSize(8192, 4000)), CancellationToken.None)).Value.Should().NotBeNull();
    }

    [Fact]
    public async Task A_source_with_a_truncated_header_is_refused_as_invalid_before_any_sampling()
    {
        Fixture f = new();
        string truncated = Convert.ToBase64String(PngBytes(0)[..12]);

        DeviceCloudRefusal refusal = (await f.Service().StartImageAsync(f.Device, Edit(truncated), CancellationToken.None)).Refusal!;

        refusal.Code.Should().Be("CLOUD_IMAGE_SOURCE_INVALID");
        f.Sampler.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Start_samples_and_moderates_the_source_exactly_once()
    {
        Fixture f = new();

        await f.Service().StartImageAsync(f.Device, Edit(PngWithSize(100, 100)), CancellationToken.None);

        f.Sampler.Verify(x => x.SampleAsync(It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        f.Moderation.Verify(m => m.ModerateAsync(It.IsAny<ModerationInput>(), It.IsAny<ModerationAttribution>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task The_largest_accepted_source_still_fits_the_signed_body_limit_and_one_byte_more_is_refused()
    {
        DeviceCloudOptions limits = new();
        byte[] atCap = new byte[limits.MaxImageSourceBytes];
        PngBytes(0).CopyTo(atCap, 0);
        ImageStartBody body = new("edit", new string('\u00e9', 4000), "16:9", Convert.ToBase64String(atCap), 123456.789);

        int bodyBytes = System.Text.Encoding.UTF8.GetByteCount(System.Text.Json.JsonSerializer.Serialize(body));

        bodyBytes.Should().BeLessThanOrEqualTo(DeviceRequestAuthenticator.MaxBodyBytes);
        DeviceCloudImages.DecodeSource(body.SourceImage!, limits).Value.Should().NotBeNull();
        DeviceCloudImages.DecodeSource(Convert.ToBase64String(new byte[limits.MaxImageSourceBytes + 1]), limits)
            .Refusal!.Code.Should().Be("CLOUD_IMAGE_SOURCE_TOO_LARGE");
    }

    [Fact]
    public async Task A_webp_vendor_result_is_stored_and_served_as_webp_instead_of_failing()
    {
        Fixture f = new();
        f.Picture = [.. "RIFF"u8.ToArray(), 4, 0, 0, 0, .. "WEBP"u8.ToArray(), 1, 2, 3, 4];
        Guid jobId = (await f.Service().StartImageAsync(f.Device, Generate(), CancellationToken.None)).Value!.JobId;
        await f.Processor().StepAsync(jobId, CancellationToken.None);
        DeviceCloudController controller = f.Controller();

        FileStreamResult file = (await controller.GetResult(jobId, CancellationToken.None)).Should().BeOfType<FileStreamResult>().Subject;

        (await f.Db.DeviceCloudJobs.SingleAsync()).State.Should().Be("succeeded");
        file.ContentType.Should().Be("image/webp");
        controller.Response.Headers["Content-Disposition"].ToString().Should().Contain("image.webp");
    }

    [Fact]
    public async Task A_webp_source_is_still_refused_because_the_contract_takes_png_or_jpeg()
    {
        Fixture f = new();
        string webp = Convert.ToBase64String([.. "RIFF"u8.ToArray(), 4, 0, 0, 0, .. "WEBP"u8.ToArray(), 1, 2, 3, 4]);

        DeviceCloudRefusal refusal = (await f.Service().StartImageAsync(f.Device, Edit(webp), CancellationToken.None)).Refusal!;

        refusal.Code.Should().Be("CLOUD_IMAGE_SOURCE_INVALID");
    }

    private const string GenerateModel = "flux-2-pro";
    private const string EditModel = "fal-ai/qwen-image-edit-2511";

    private static long ByVariant(PriceRequest request) => request.Variant switch
    {
        "1MP" => 1_000,
        "4MP" => 4_000,
        "9MP" => 9_000,
        _ => 20_000
    };

    private static Fixture SizePriced()
    {
        Fixture f = new(new FakeNonWorkflowCharges { AvailableMillis = 100_000, EstimateBy = ByVariant });
        f.ImageGeneration = new ResolvedImageProvider(Guid.NewGuid(), "bfl", InferenceProviderKind.BlackForestLabs, InferenceProviderCapability.ImageGeneration, "https://x", GenerateModel, "test-not-a-key", 60);
        f.ImageEdit = new ResolvedImageProvider(Guid.NewGuid(), "fal-edit", InferenceProviderKind.FalAi, InferenceProviderCapability.ImageEdit, "https://x", EditModel, "test-not-a-key", 60);
        return f;
    }

    private static void MeterAt(Fixture f, long millis)
    {
        UsageRecorder recorder = new(new PerImagePrice(millis), new CapturingSink(), NullLogger<UsageRecorder>.Instance);
        f.ImageFactory.Setup(x => x.Get(It.IsAny<ResolvedImageProvider>()))
            .Returns((ResolvedImageProvider provider) => new MeteringImageClient(f.ImageClient.Object, provider, recorder));
    }

    private sealed class PerImagePrice(long millis) : IModelPriceService
    {
        public ValueTask<PriceQuote> PriceAsync(PriceRequest request, CancellationToken ct = default) =>
            ValueTask.FromResult(new PriceQuote(millis, millis / 1000m, Guid.NewGuid()));

        public ValueTask<PriceQuote> PriceQuotedUsdAsync(
            decimal costUsd, UsageKind unit, UsageBillingMode billingMode, DateTime? at = null, CancellationToken ct = default) =>
            ValueTask.FromResult(new PriceQuote(millis, costUsd, null));

        public void Invalidate()
        {
        }
    }

    [Theory]
    [InlineData("1:1")]
    [InlineData("16:9")]
    [InlineData("3:4")]
    public async Task A_generation_is_held_at_the_models_documented_output_size_whatever_the_ratio(string ratio)
    {
        Fixture f = SizePriced();

        DeviceCloudEstimateResponse estimate = (await f.Service().EstimateImageAsync(
            f.Device, new ImageRequestBody("generate", "A red fox", ratio, null), CancellationToken.None)).Value!;

        estimate.Credits.Should().Be(4);
        f.Charges.Estimates.Should().ContainSingle().Which.Variant.Should().Be("4MP");
    }

    [Fact]
    public async Task An_edit_is_held_at_the_size_of_its_source_picture_when_the_model_documents_no_larger_output()
    {
        Fixture f = SizePriced();

        DeviceCloudEstimateResponse small = (await f.Service().EstimateImageAsync(
            f.Device, new ImageRequestBody("edit", "Night", null, PngWithSize(64, 64)), CancellationToken.None)).Value!;
        DeviceCloudEstimateResponse large = (await f.Service().EstimateImageAsync(
            f.Device, new ImageRequestBody("edit", "Night", null, PngWithSize(3000, 3000)), CancellationToken.None)).Value!;

        small.Credits.Should().Be(1);
        large.Credits.Should().Be(9);
        f.Charges.Estimates.Select(e => e.Variant).Should().Equal("1MP", "9MP");
    }

    [Fact]
    public async Task A_size_priced_job_settles_at_what_metering_recorded_below_the_hold()
    {
        Fixture f = SizePriced();
        MeterAt(f, 500);
        Guid jobId = (await f.Service().StartImageAsync(f.Device, Generate(accept: 4), CancellationToken.None)).Value!.JobId;

        await f.Processor().StepAsync(jobId, CancellationToken.None);

        f.Charges.Holds.Should().ContainSingle().Which.EstimateMillis.Should().Be(4_000);
        (await f.Db.DeviceCloudJobs.SingleAsync()).CreditsChargedMillis.Should().Be(500);
        f.Charges.Settled.Should().ContainSingle().Which.ActualMillis.Should().Be(500);
    }

    [Fact]
    public async Task A_measured_size_above_what_the_customer_accepted_is_capped_at_the_accepted_credits_once()
    {
        Fixture f = SizePriced();
        MeterAt(f, 6_000);
        Guid jobId = (await f.Service().StartImageAsync(f.Device, Generate(accept: 4), CancellationToken.None)).Value!.JobId;

        await f.Processor().StepAsync(jobId, CancellationToken.None);

        (await f.Db.DeviceCloudJobs.SingleAsync()).CreditsChargedMillis.Should().Be(4_000);
        f.Charges.Settled.Should().ContainSingle().Which.ActualMillis.Should().Be(4_000);
        f.Charges.UncappedSettles.Should().ContainSingle();
    }

    [Fact]
    public async Task A_measured_size_above_the_hold_but_within_the_accepted_credits_is_charged_as_metered()
    {
        Fixture f = SizePriced();
        MeterAt(f, 4_500);
        Guid jobId = (await f.Service().StartImageAsync(f.Device, Generate(accept: 5), CancellationToken.None)).Value!.JobId;

        await f.Processor().StepAsync(jobId, CancellationToken.None);

        f.Charges.Holds.Should().ContainSingle().Which.EstimateMillis.Should().Be(4_000);
        (await f.Db.DeviceCloudJobs.SingleAsync()).CreditsChargedMillis.Should().Be(4_500);
        f.Charges.Settled.Should().ContainSingle().Which.ActualMillis.Should().Be(4_500);
    }

    [Fact]
    public async Task A_measured_size_below_the_accepted_credits_is_charged_as_metered()
    {
        Fixture f = SizePriced();
        MeterAt(f, 3_000);
        Guid jobId = (await f.Service().StartImageAsync(f.Device, Generate(accept: 5), CancellationToken.None)).Value!.JobId;

        await f.Processor().StepAsync(jobId, CancellationToken.None);

        f.Charges.Settled.Should().ContainSingle().Which.ActualMillis.Should().Be(3_000);
    }

    [Fact]
    public async Task A_settle_above_the_hold_closes_the_job_and_the_hold_once_without_failing()
    {
        Fixture f = SizePriced();
        MeterAt(f, 4_800);
        Guid jobId = (await f.Service().StartImageAsync(f.Device, Generate(accept: 5), CancellationToken.None)).Value!.JobId;

        await f.Processor().StepAsync(jobId, CancellationToken.None);
        await f.Processor().StepAsync(jobId, CancellationToken.None);

        DeviceCloudJob job = await f.Db.DeviceCloudJobs.SingleAsync();
        job.State.Should().Be("succeeded");
        job.HoldClosed.Should().BeTrue();
        f.Charges.Settled.Should().ContainSingle().Which.ActualMillis.Should().Be(4_800);
        f.Charges.Released.Should().BeEmpty();
    }

    [Fact]
    public async Task A_job_created_before_acceptance_was_recorded_is_capped_at_its_hold()
    {
        Fixture f = SizePriced();
        MeterAt(f, 6_000);
        Guid jobId = (await f.Service().StartImageAsync(f.Device, Generate(accept: 5), CancellationToken.None)).Value!.JobId;
        DeviceCloudJob stored = await f.Db.DeviceCloudJobs.SingleAsync();
        stored.RequestJson = (DeviceCloudWork.Read(stored.RequestJson)! with { AcceptedMillis = null }).ToJson();
        await f.Db.SaveChangesAsync();

        await f.Processor().StepAsync(jobId, CancellationToken.None);

        f.Charges.Settled.Should().ContainSingle().Which.ActualMillis.Should().Be(4_000);
    }

    [Theory]
    [InlineData("image/gif", "GIF89a", "image.gif")]
    [InlineData("image/bmp", "BM", "image.bmp")]
    [InlineData("application/octet-stream", "ZZZZ", "image.bin")]
    public async Task A_paid_result_in_another_format_is_stored_under_its_own_type_and_settled(string type, string head, string name)
    {
        Fixture f = new();
        f.Picture = [.. System.Text.Encoding.ASCII.GetBytes(head), .. new byte[40]];
        Guid jobId = (await f.Service().StartImageAsync(f.Device, Generate(), CancellationToken.None)).Value!.JobId;

        await f.Processor().StepAsync(jobId, CancellationToken.None);
        DeviceCloudController controller = f.Controller();
        await controller.GetResult(jobId, CancellationToken.None);

        DeviceCloudJob job = await f.Db.DeviceCloudJobs.SingleAsync();
        job.State.Should().Be("succeeded");
        job.ContentType.Should().Be(type);
        controller.Response.Headers["Content-Disposition"].ToString().Should().Contain(name);
        f.Charges.Settled.Should().ContainSingle().Which.ActualMillis.Should().Be(4_000);
    }

    [Fact]
    public async Task An_empty_provider_picture_is_still_a_missing_result_that_releases_the_hold()
    {
        Fixture f = new();
        f.Picture = [];
        Guid jobId = (await f.Service().StartImageAsync(f.Device, Generate(), CancellationToken.None)).Value!.JobId;

        await f.Processor().StepAsync(jobId, CancellationToken.None);

        (await f.Db.DeviceCloudJobs.SingleAsync()).ErrorCode.Should().Be("CLOUD_RESULT_MISSING");
        f.Charges.Released.Should().ContainSingle();
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-a-catalogued-model")]
    public async Task A_fal_row_with_an_empty_or_aliased_model_is_priced_and_sent_as_the_catalogue_default(string rowModel)
    {
        Fixture f = new();
        f.ImageGeneration = new ResolvedImageProvider(Guid.NewGuid(), "fal", InferenceProviderKind.FalAi, InferenceProviderCapability.ImageGeneration, "https://x", rowModel, "test-not-a-key", 60);
        string expected = ImageJobCapabilities.FalDefaultFor(InferenceProviderCapability.ImageGeneration)!.Id;
        Guid jobId = (await f.Service().StartImageAsync(f.Device, Generate(), CancellationToken.None)).Value!.JobId;

        await f.Processor().StepAsync(jobId, CancellationToken.None);

        f.Charges.Estimates.Should().ContainSingle().Which.ModelCode.Should().Be(expected);
        f.ImageClient.Verify(c => c.GenerateAsync(It.Is<ImageGenerationRequest>(r => r.Model == expected), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task The_job_row_exists_before_the_source_is_stored_so_a_crash_leaves_no_orphan_object()
    {
        Fixture f = new();
        bool rowExistedAtUpload = false;
        f.Storage.Setup(s => s.UploadAsync(
                It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>(), It.IsAny<CancellationToken>(), It.IsAny<string>(), It.IsAny<string?>()))
            .Returns((Guid jobId, Guid _, Stream _, string _, string _, IReadOnlyDictionary<string, string>? _, CancellationToken _, string _, string? _) =>
            {
                rowExistedAtUpload = f.OtherContext().DeviceCloudJobs.Any(j => j.Id == jobId);
                throw new IOException("storage down");
            });

        Func<Task> start = () => f.Service().StartImageAsync(f.Device, Edit(Png()), CancellationToken.None);

        await start.Should().ThrowAsync<IOException>();
        rowExistedAtUpload.Should().BeTrue();
        DeviceCloudJob job = await f.OtherContext().DeviceCloudJobs.SingleAsync();
        job.State.Should().Be("cancelled");
        f.Charges.Released.Should().ContainSingle();
        f.Stored.Should().BeEmpty();
    }

    [Fact]
    public async Task A_queued_edit_whose_source_is_not_stored_yet_is_left_alone_then_failed_after_the_lease()
    {
        Fixture f = new();
        Guid jobId = (await f.Service().StartImageAsync(f.Device, Edit(Png()), CancellationToken.None)).Value!.JobId;
        DeviceCloudJob job = await f.Db.DeviceCloudJobs.SingleAsync();
        job.RequestJson = (DeviceCloudWork.Read(job.RequestJson)! with { SourceKey = null }).ToJson();
        await f.Db.SaveChangesAsync();

        await f.Processor().StepAsync(jobId, CancellationToken.None);
        (await f.Db.DeviceCloudJobs.SingleAsync()).State.Should().Be("queued");
        f.Clock.Advance(TimeSpan.FromMinutes(16));
        await f.Processor().StepAsync(jobId, CancellationToken.None);

        (await f.Db.DeviceCloudJobs.SingleAsync()).ErrorCode.Should().Be("CLOUD_IMAGE_SOURCE_INVALID");
        f.ImageClient.Verify(c => c.EditAsync(It.IsAny<ImageEditRequest>(), It.IsAny<CancellationToken>()), Times.Never);
        f.Charges.Released.Should().ContainSingle();
    }

    [Fact]
    public async Task The_sweep_deletes_the_staged_source_of_a_finished_job_whose_delete_never_ran_and_forgets_the_key()
    {
        Fixture f = new();
        Guid jobId = (await f.Service().StartImageAsync(f.Device, Edit(Png()), CancellationToken.None)).Value!.JobId;
        string sourceKey = f.Stored.Keys.Single();
        await f.Processor().StepAsync(jobId, CancellationToken.None);
        f.Deleted.Clear();
        f.Clock.Advance(TimeSpan.FromMinutes(10));

        (await f.Processor().DeleteStagedSourcesAsync(CancellationToken.None)).Should().Be(1);
        (await f.Processor().DeleteStagedSourcesAsync(CancellationToken.None)).Should().Be(0);

        f.Deleted.Should().Equal(sourceKey);
        DeviceCloudWork.Read((await f.Db.DeviceCloudJobs.SingleAsync()).RequestJson)!.SourceKey.Should().BeNull();
    }

    [Fact]
    public async Task The_moderation_verdict_of_an_estimate_is_reused_by_the_following_start()
    {
        Fixture f = new();
        ImageRequestBody body = new("edit", "Make it night", null, Png());

        await f.Service().EstimateImageAsync(f.Device, body, CancellationToken.None);
        await f.Service().StartImageAsync(f.Device, new ImageStartBody("edit", "Make it night", null, Png(), 4), CancellationToken.None);

        f.Sampler.Verify(x => x.SampleAsync(It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        f.Moderation.Verify(m => m.ModerateAsync(It.IsAny<ModerationInput>(), It.IsAny<ModerationAttribution>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void The_verdict_cache_is_bounded_and_evicts_the_oldest_entries()
    {
        DeviceCloudModerationVerdicts verdicts = new(Microsoft.Extensions.Options.Options.Create(new DeviceCloudOptions { MaxModerationVerdicts = 3 }));

        for (int i = 0; i < 6; i++) verdicts.MarkAllowed("key-" + i);

        verdicts.Count.Should().Be(3);
        verdicts.IsAllowed("key-5").Should().BeTrue();
        verdicts.IsAllowed("key-0").Should().BeFalse();
    }

    [Theory]
    [InlineData("throw")]
    [InlineData("failure")]
    [InlineData("empty")]
    public async Task A_verdict_reached_without_the_picture_being_sampled_is_never_reused_by_the_start(string how)
    {
        Fixture f = new();
        f.Sampler.Setup(x => x.SampleAsync(It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(() => how == "throw"
                ? throw new InvalidOperationException("ffmpeg")
                : Task.FromResult(new ModerationMediaSample([], null, ModerationContentKind.Text, how == "failure" ? "decode failed" : null)));

        await f.Service().EstimateImageAsync(f.Device, new ImageRequestBody("edit", "Make it night", null, Png()), CancellationToken.None);
        await f.Service().StartImageAsync(f.Device, new ImageStartBody("edit", "Make it night", null, Png(), 4), CancellationToken.None);

        f.Sampler.Verify(x => x.SampleAsync(It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
        f.Moderation.Verify(m => m.ModerateAsync(It.IsAny<ModerationInput>(), It.IsAny<ModerationAttribution>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task A_different_prompt_or_picture_is_moderated_again()
    {
        Fixture f = new();

        await f.Service().EstimateImageAsync(f.Device, new ImageRequestBody("edit", "Make it night", null, Png()), CancellationToken.None);
        await f.Service().EstimateImageAsync(f.Device, new ImageRequestBody("edit", "Make it day", null, Png()), CancellationToken.None);
        await f.Service().EstimateImageAsync(f.Device, new ImageRequestBody("edit", "Make it night", null, Png(16)), CancellationToken.None);

        f.Moderation.Verify(m => m.ModerateAsync(It.IsAny<ModerationInput>(), It.IsAny<ModerationAttribution>(), It.IsAny<CancellationToken>()), Times.Exactly(3));
    }

    [Fact]
    public async Task A_flat_priced_job_still_settles_capped()
    {
        Fixture f = new();
        Guid jobId = (await f.Service().StartImageAsync(f.Device, Generate(), CancellationToken.None)).Value!.JobId;

        await f.Processor().StepAsync(jobId, CancellationToken.None);

        f.Charges.UncappedSettles.Should().BeEmpty();
        f.Charges.Settled.Should().ContainSingle();
    }

    [Fact]
    public async Task A_size_priced_job_whose_picture_size_cannot_be_measured_settles_at_the_hold()
    {
        Fixture f = SizePriced();
        f.Picture = PngBytes()[..8];
        MeterAt(f, 500);
        Guid jobId = (await f.Service().StartImageAsync(f.Device, Generate(accept: 4), CancellationToken.None)).Value!.JobId;

        await f.Processor().StepAsync(jobId, CancellationToken.None);

        f.Charges.Settled.Should().ContainSingle().Which.ActualMillis.Should().Be(4_000);
    }

    private sealed class FakeClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public void Advance(TimeSpan by) => _now += by;

        public override DateTimeOffset GetUtcNow() => _now;
    }

    private sealed class Fixture
    {
        public Fixture(FakeNonWorkflowCharges? charges = null)
        {
            Charges = charges ?? new FakeNonWorkflowCharges { AvailableMillis = 10_000 };
            _dbOptions = new DbContextOptionsBuilder<InferenceApiDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
            Db = new InferenceApiDbContext(_dbOptions);
            Device = new DeviceContext(Guid.NewGuid(), "Studio PC", Guid.NewGuid(), Guid.NewGuid());

            Wav = BuildWav();
            Clip = [1, 2, 3, 4, 5];
            Speech = new ResolvedSpeechSynthesisProvider(Guid.NewGuid(), "speech", InferenceProviderKind.OpenAICompatible, "https://x", "tts-1", "k", 60);
            Video = new ResolvedVideoGenerationProvider(Guid.NewGuid(), "video", InferenceProviderKind.FalAi, "https://x", "video-1", "k", 60);

            SpeechClient.Setup(c => c.SynthesizeAsync(It.IsAny<SpeechRequest>(), It.IsAny<CancellationToken>()))
                .Returns(() => Task.FromResult(new SynthesizedSpeech(new MemoryStream(Wav), "audio/wav")));
            VideoClient.Setup(c => c.Describe(It.IsAny<string>())).Returns(new VideoGenerationCapabilities(
                new Dictionary<string, decimal> { ["720p"] = 0.1m, ["1080p"] = 0.2m, ["4K"] = 0.4m, ["2K"] = 0.3m, ["UHD"] = 0.4m, ["768P"] = 0.15m }, 2, 10, ["16:9", "9:16"]));
            VideoClient.Setup(c => c.SubmitAsync(It.IsAny<VideoGenerationRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ExternalJobHandle("remote-1"));
            VideoClient.Setup(c => c.PollAsync(It.IsAny<ExternalJobHandle>(), It.IsAny<CancellationToken>()))
                .Returns(() => Task.FromResult(Poll));
            VideoClient.Setup(c => c.DownloadAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns(() => Task.FromResult<Stream>(new MemoryStream(Clip)));
            Picture = PngBytes();
            Sampler.Setup(x => x.SampleAsync(It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ModerationMediaSample([new byte[] { 9, 9, 9 }], null, ModerationContentKind.Text, null));
            ImageGeneration = new ResolvedImageProvider(Guid.NewGuid(), "image", InferenceProviderKind.OpenAICompatible, InferenceProviderCapability.ImageGeneration, "https://x", "img-1", "test-not-a-key", 60);
            ImageEdit = new ResolvedImageProvider(Guid.NewGuid(), "image-edit", InferenceProviderKind.OpenAICompatible, InferenceProviderCapability.ImageEdit, "https://x", "img-1", "test-not-a-key", 60);
            ImageClient.Setup(c => c.GenerateAsync(It.IsAny<ImageGenerationRequest>(), It.IsAny<CancellationToken>()))
                .Returns(() => Task.FromResult(Generated()));
            ImageClient.Setup(c => c.EditAsync(It.IsAny<ImageEditRequest>(), It.IsAny<CancellationToken>()))
                .Returns(() => Task.FromResult(Generated()));
            ImageFactory.Setup(x => x.Get(It.IsAny<ResolvedImageProvider>())).Returns(ImageClient.Object);
            Providers.Setup(p => p.ResolveImageGenerationAsync(It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
                .Returns(() => Task.FromResult(ImageGeneration));
            Providers.Setup(p => p.ResolveImageEditAsync(It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
                .Returns(() => Task.FromResult(ImageEdit));
            SpeechFactory.Setup(x => x.Get(It.IsAny<ResolvedSpeechSynthesisProvider>())).Returns(SpeechClient.Object);
            VideoFactory.Setup(x => x.Get(It.IsAny<ResolvedVideoGenerationProvider>())).Returns(VideoClient.Object);

            Providers.Setup(p => p.ResolveSpeechSynthesisAsync(It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
                .Returns(() => Task.FromResult(Speech));
            Providers.Setup(p => p.ResolveVideoGenerationAsync(It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
                .Returns(() => Task.FromResult(Video));

            Entitlements.Setup(e => e.GetAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
                .Returns(() => new ValueTask<OrganizationEntitlementSet>(new OrganizationEntitlementSet { Tier = "starter", VideoGenAllowed = VideoAllowed, MaxOutputHeight = MaxOutputHeight }));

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
                    Stored[key] = copy.ToArray();
                    return Task.FromResult(new StoredFileObject(key, "bucket", $"projects/{projectId}/{category}/", null, category, fileName, fileName, null, fileName));
                });
            Storage.Setup(s => s.DownloadAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns((Guid _, string key, CancellationToken _) => Stored.TryGetValue(key, out byte[]? bytes) ? Task.FromResult<Stream>(new MemoryStream(bytes)) : throw new FileNotFoundException(key));
            Storage.Setup(s => s.DeleteAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns((Guid _, string key, CancellationToken _) =>
                {
                    Deleted.Add(key);
                    return Task.CompletedTask;
                });
        }

        private readonly DbContextOptions<InferenceApiDbContext> _dbOptions;

        public InferenceApiDbContext Db { get; }

        public InferenceApiDbContext OtherContext() => new(_dbOptions);

        public async Task<Guid> SeedVoiceAsync(
            string remoteId, ProjectVoiceSource source, bool consented = true, bool revoked = false, Guid? organizationId = null)
        {
            Project project = new() { Id = Guid.NewGuid(), Name = "P", OrganizationId = organizationId ?? Device.OrganizationId };
            ProjectVoice voice = new()
            {
                Id = Guid.NewGuid(),
                ProjectId = project.Id,
                Name = "V",
                Source = source,
                RemoteVoiceId = remoteId,
                ConsentAttestedAt = consented ? Now.UtcDateTime.AddDays(-1) : null,
                ConsentRevokedAt = revoked ? Now.UtcDateTime.AddHours(-1) : null
            };
            Db.Projects.Add(project);
            Db.ProjectVoices.Add(voice);
            await Db.SaveChangesAsync();
            return voice.Id;
        }

        public string? SpokenVoice { get; private set; }

        public void RecordSpokenVoice() =>
            SpeechClient.Setup(c => c.SynthesizeAsync(It.IsAny<SpeechRequest>(), It.IsAny<CancellationToken>()))
                .Returns((SpeechRequest request, CancellationToken _) =>
                {
                    SpokenVoice = request.VoiceId;
                    return Task.FromResult(new SynthesizedSpeech(new MemoryStream(Wav), "audio/wav"));
                });

        public FakeNonWorkflowCharges Charges { get; }

        public DeviceContext Device { get; }

        public FakeClock Clock { get; } = new(Now);

        public byte[] Wav { get; }

        public byte[] Clip { get; }

        public byte[] Picture { get; set; }

        public ResolvedImageProvider? ImageGeneration { get; set; }

        public ResolvedImageProvider? ImageEdit { get; set; }

        public int MaxImageSourceBytes { get; set; } = 12 * 1024 * 1024;

        public DeviceCloudModerationVerdicts Verdicts { get; } = new();

        public Mock<IModerationMediaSampler> Sampler { get; } = new();

        public Mock<IImageClient> ImageClient { get; } = new();

        public Mock<IImageClientFactory> ImageFactory { get; } = new();

        public GeneratedImageSet Generated() => new([new GeneratedImage(Picture, "image/png")]);

        public ResolvedSpeechSynthesisProvider? Speech { get; set; }

        public ResolvedVideoGenerationProvider? Video { get; set; }

        public ExternalJobStatus Poll { get; set; } = new(ExternalJobState.Running, null, null);

        public bool VideoAllowed { get; set; } = true;

        public int MaxOutputHeight { get; set; } = OrganizationEntitlementSet.UnlimitedInt;

        public bool Blocked { get; set; }

        public int MaxStartsPerMinute { get; set; } = 100;

        public int MaxOpenJobsPerDevice { get; set; } = 100;

        public OrganizationRole? PairingUserRole { get; set; } = OrganizationRole.Member;

        public Dictionary<string, byte[]> Stored { get; } = [];

        public List<string> Deleted { get; } = [];

        public Mock<ISpeechSynthesisClient> SpeechClient { get; } = new();

        public Mock<IVideoGenerationClient> VideoClient { get; } = new();

        public Mock<ISpeechSynthesisClientFactory> SpeechFactory { get; } = new();

        public Mock<IVideoGenerationClientFactory> VideoFactory { get; } = new();

        public Mock<IInferenceProviderResolver> Providers { get; } = new();

        public Mock<IOrganizationEntitlements> Entitlements { get; } = new();

        public Mock<IContentModerationGate> Moderation { get; } = new();

        public Mock<IFileStorageService> Storage { get; } = new();

        private DeviceCloudOptions Options => new() { MaxStartsPerMinute = MaxStartsPerMinute, MaxOpenJobsPerDevice = MaxOpenJobsPerDevice, MaxImageSourceBytes = MaxImageSourceBytes };

        private DeviceCloudRateLimiter? _limiter;

        private readonly DeviceCloudJobSignal _signal = new();

        public DeviceCloudService Service(InferenceApiDbContext? db = null)
        {
            _limiter ??= new DeviceCloudRateLimiter(Microsoft.Extensions.Options.Options.Create(Options), Clock);
            return new DeviceCloudService(
                db ?? Db, Providers.Object, VideoFactory.Object, Entitlements.Object, _limiter, _signal,
                Microsoft.Extensions.Options.Options.Create(Options), NullLogger<DeviceCloudService>.Instance, Charges, Moderation.Object, Clock, Storage.Object, Sampler.Object, Verdicts);
        }

        public DeviceCloudJobProcessor Processor(InferenceApiDbContext? db = null) => new(
            db ?? Db, Providers.Object, SpeechFactory.Object, VideoFactory.Object, Storage.Object,
            Microsoft.Extensions.Options.Options.Create(Options), NullLogger<DeviceCloudJobProcessor>.Instance, Charges, Clock, ImageFactory.Object);

        public DeviceCloudController Controller()
        {
            if (PairingUserRole is { } role)
            {
                Db.OrganizationMemberships.Add(new OrganizationMembership { OrganizationId = Device.OrganizationId, UserId = Device.PairingUserId, Role = role });
                Db.SaveChanges();
            }

            DeviceCloudController controller = new(Service(), new DeviceProjectAccess(Db), Storage.Object);
            DefaultHttpContext http = new();
            http.Items[DeviceRequestAuthenticator.ItemKey] = Device;
            controller.ControllerContext = new ControllerContext { HttpContext = http };
            return controller;
        }

        private static byte[] BuildWav()
        {
            byte[] wav = new byte[44 + 32_000];
            "RIFF"u8.CopyTo(wav);
            BitConverter.GetBytes(32_000u).CopyTo(wav, 28);
            return wav;
        }
    }
}
