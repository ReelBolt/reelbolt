using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Billing;
using ReelBolt.Inference.Api.Services.Storage;
using ReelBolt.Inference.Api.Services.Uploads;
using ReelBolt.Shared.Auth;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Inference;
using ReelBolt.Shared.IntegrationEvents;
using ReelBolt.Shared.Tenancy;
using ReelBolt.WorkflowEngine.Tests.Billing;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Uploads;

/// <summary>
/// Automatic analysis of an uploaded media file: the free kinds are requested when the project and the operator switch
/// are on, and the metered transcript is priced and held before it starts, never started when the workspace cannot pay,
/// and recorded as a visible refusal otherwise.
/// </summary>
public sealed class UploadAutoAnalysisTests
{
    private static readonly Guid OrganizationId = Guid.Parse("11111111-0000-0000-0000-0000000000a1");

    private sealed class FixedOptions(bool enabled) : IOptionsMonitor<UploadAnalysisOptions>
    {
        public UploadAnalysisOptions CurrentValue { get; } = new() { Enabled = enabled };
        public UploadAnalysisOptions Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<UploadAnalysisOptions, string?> listener) => null;
    }

    private sealed class Uploader(Guid userId, bool emailVerified, bool authenticated = true) : ICurrentUser
    {
        public Guid UserId { get; } = userId;
        public string Email { get; } = "uploader@example.com";
        public bool IsAuthenticated { get; } = authenticated;
        public Guid? OrganizationId => UploadAutoAnalysisTests.OrganizationId;
        public OrganizationRole? OrgRole { get; } = OrganizationRole.Member;
        public bool IsPlatformAdmin { get; } = false;
        public bool EmailVerified { get; } = emailVerified;
    }

    private sealed class ScopeTenant : ITenantContext
    {
        public Guid? OrganizationId { get; private set; }
        public bool IsSystem { get; private set; }

        public IDisposable BeginSystemScope()
        {
            Guid? organization = OrganizationId;
            IsSystem = true;
            OrganizationId = null;
            return new Restore(this, organization);
        }

        public IDisposable BeginOrganizationScope(Guid organizationId)
        {
            OrganizationId = organizationId;
            IsSystem = false;
            return new Restore(this, organizationId);
        }

        private sealed class Restore(ScopeTenant tenant, Guid? organization) : IDisposable
        {
            public void Dispose()
            {
                tenant.OrganizationId = organization;
                tenant.IsSystem = false;
            }
        }
    }

    private sealed class Harness : IDisposable
    {
        private readonly DbContextOptions<InferenceApiDbContext> _options;
        private readonly string? _sqlitePath;

        public Harness(bool projectOn = true, bool withTenant = false, bool sqlite = false)
        {
            if (withTenant) Tenant = new ScopeTenant();
            if (sqlite)
            {
                _sqlitePath = Path.Combine(Path.GetTempPath(), $"n28-analysis-{Guid.NewGuid():N}.db");
                _options = new DbContextOptionsBuilder<InferenceApiDbContext>()
                    .UseSqlite($"Data Source={_sqlitePath};Default Timeout=30;Foreign Keys=False").Options;
                using InferenceApiDbContext created = new(_options);
                created.Database.EnsureCreated();
            }
            else
            {
                _options = new DbContextOptionsBuilder<InferenceApiDbContext>()
                    .UseInMemoryDatabase($"auto-analysis-{Guid.NewGuid()}").Options;
            }

            Db = new InferenceApiDbContext(_options, Tenant);
            Project = new Project
            {
                Id = Guid.NewGuid(),
                Name = "upload",
                OwnerId = Guid.NewGuid(),
                OrganizationId = OrganizationId,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
                AnalyzeOnUpload = projectOn
            };
            Db.Projects.Add(Project);
            Db.SaveChanges();

            Publisher
                .Setup(p => p.Publish(It.IsAny<MediaAnalysisRequested>(), It.IsAny<CancellationToken>()))
                .Callback<MediaAnalysisRequested, CancellationToken>((message, _) =>
                {
                    HoldsAtPublish.Add(Charges.Holds.Count);
                    Published.Add(message);
                })
                .Returns(Task.CompletedTask);
            Publisher
                .Setup(p => p.Publish(It.IsAny<MediaDerivativesRequested>(), It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);
        }

        public InferenceApiDbContext Db { get; }

        public ScopeTenant? Tenant { get; }

        public Project Project { get; }

        public Mock<IPublishEndpoint> Publisher { get; } = new();

        public FakeNonWorkflowCharges Charges { get; set; } = new() { AvailableMillis = 10_000, EstimateMillis = 1_000 };

        public List<MediaAnalysisRequested> Published { get; } = [];

        public List<int> HoldsAtPublish { get; } = [];

        public IWorkflowCostEstimator Estimator(bool billing = true)
        {
            Mock<IWorkflowCostEstimator> estimator = new();
            estimator.SetupGet(e => e.BillingEnabled).Returns(billing);
            return estimator.Object;
        }

        public bool HasTranscriptionProvider { get; set; } = true;

        public bool RequiresOwnProviders { get; set; }

        public IInferenceProviderResolver Providers()
        {
            Mock<IInferenceProviderResolver> providers = new();
            providers.SetupGet(p => p.RequiresOwnProviders).Returns(RequiresOwnProviders);
            providers.Setup(p => p.ResolveTranscriptionAsync(It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(HasTranscriptionProvider
                    ? new ResolvedTranscriptionProvider(
                        Guid.NewGuid(), "asr", InferenceProviderKind.OpenAICompatible, "http://x", "whisper-1", "k", 60)
                    : null);
            return providers.Object;
        }

        public UploadAnalysisSetting Setting(bool globalEnabled = true, InferenceApiDbContext? db = null) =>
            new(db ?? Db, new FixedOptions(globalEnabled));

        public UploadTranscriptDecision Decision(InferenceApiDbContext? db = null, bool billing = true) => new(
            db ?? Db,
            Setting(db: db),
            Publisher.Object,
            billing ? Providers() : null,
            billing ? Estimator() : null,
            billing ? Charges : null,
            NullLogger<UploadTranscriptDecision>.Instance);

        public DeferredUploadTranscriptService Deferrals(
            InferenceApiDbContext? db = null, TimeSpan? deadline = null, bool billing = true) => new(
            new FixedScopeFactory(db ?? Db, Tenant ?? new ScopeTenant(), Decision(db, billing)),
            NullLogger<DeferredUploadTranscriptService>.Instance)
            {
                Deadline = deadline ?? TimeSpan.FromMinutes(10)
            };

        public UploadAutoAnalysis Analysis(
            bool globalEnabled = true, bool billing = true, bool emailVerified = true, bool authenticated = true) => new(
            Db, Setting(globalEnabled), Publisher.Object,
            billing ? Decision() : null,
            new Uploader(Project.OwnerId, emailVerified, authenticated),
            NullLogger<UploadAutoAnalysis>.Instance);

        public ProjectFile AddFile(string mimeType, bool withProbe = true, double durationSec = 90)
        {
            ProjectFile file = new()
            {
                Id = Guid.NewGuid(),
                ProjectId = Project.Id,
                OriginalFileName = "upload.mp4",
                MimeType = mimeType,
                StorageKey = $"projects/{Project.Id:D}/userFiles/upload.mp4",
                StorageBucket = "b",
                SizeBytes = 10,
                UploadedAt = DateTime.UtcNow,
                SummaryStatus = SummaryStatus.Done,
                CsamStatus = CsamScanStatus.Clean
            };
            Db.ProjectFiles.Add(file);
            if (withProbe)
            {
                Db.MediaDerivatives.Add(new MediaDerivative
                {
                    Id = Guid.NewGuid(),
                    ProjectId = Project.Id,
                    SourceProjectFileId = file.Id,
                    SourceKind = MediaSourceKind.ProjectFile,
                    SourceStorageKey = file.StorageKey,
                    CacheKey = Guid.NewGuid().ToString("N"),
                    Kind = MediaDerivativeKind.Thumbnail,
                    StorageKey = "x",
                    StorageBucket = "b",
                    SourceProbeJson = new MediaSourceProbe(
                        durationSec, 30, 1, 1920, 1080, "h264", "aac", "mp4", 2, 48000, null, true).ToJson()
                });
            }

            Db.SaveChanges();
            return file;
        }

        public void AddProbe(ProjectFile file, double durationSec = 90)
        {
            Db.MediaDerivatives.Add(new MediaDerivative
            {
                Id = Guid.NewGuid(),
                ProjectId = Project.Id,
                SourceProjectFileId = file.Id,
                SourceKind = MediaSourceKind.ProjectFile,
                SourceStorageKey = file.StorageKey,
                CacheKey = Guid.NewGuid().ToString("N"),
                Kind = MediaDerivativeKind.Thumbnail,
                StorageKey = "x",
                StorageBucket = "b",
                SourceProbeJson = new MediaSourceProbe(
                    durationSec, 30, 1, 1920, 1080, "h264", "aac", "mp4", 2, 48000, null, true).ToJson()
            });
            Db.SaveChanges();
        }

        public InferenceApiDbContext NewDb() => new(_options, Tenant);

        public void Dispose()
        {
            Db.Dispose();
            if (_sqlitePath is not null)
            {
                Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
                File.Delete(_sqlitePath);
            }
        }
    }

    private sealed class FixedProvider(
        InferenceApiDbContext db, ITenantContext? tenant, UploadTranscriptDecision decision) : IServiceProvider
    {
        public object? GetService(Type serviceType) =>
            serviceType == typeof(UploadTranscriptDecision) ? decision
            : serviceType == typeof(ITenantContext) ? tenant
            : serviceType == typeof(InferenceApiDbContext) ? db
            : null;
    }

    private sealed class FixedScope(
        InferenceApiDbContext db, ITenantContext? tenant, UploadTranscriptDecision decision) : IServiceScope
    {
        public IServiceProvider ServiceProvider { get; } = new FixedProvider(db, tenant, decision);
        public void Dispose()
        {
        }
    }

    private sealed class FixedScopeFactory(
        InferenceApiDbContext db, ITenantContext? tenant, UploadTranscriptDecision decision) : IServiceScopeFactory
    {
        public IServiceScope CreateScope() => new FixedScope(db, tenant, decision);
    }

    [Fact]
    public async Task An_upload_with_both_switches_on_requests_the_free_kinds_without_asking()
    {
        using Harness h = new();
        ProjectFile file = h.AddFile("video/mp4");

        await h.Analysis(billing: false).RunAsync(file, Guid.NewGuid(), CancellationToken.None);

        MediaAnalysisRequested request = h.Published.Should().ContainSingle().Subject;
        request.SourceProjectFileId.Should().Be(file.Id);
        request.Kinds.Should().BeEquivalentTo(new[]
        {
            MediaAnalysisKinds.Silence, MediaAnalysisKinds.Shots, MediaAnalysisKinds.Motion,
            MediaAnalysisKinds.Events, MediaAnalysisKinds.Beats
        });
        request.Kinds.Should().NotContain(MediaAnalysisKinds.Transcript);
        request.HeldSeconds.Should().BeNull();
        h.Charges.Holds.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task A_switch_that_is_off_means_no_analysis_request(bool projectOn, bool globalOn)
    {
        using Harness h = new(projectOn);
        ProjectFile file = h.AddFile("video/mp4");

        await h.Analysis(globalEnabled: globalOn, billing: false).RunAsync(file, Guid.NewGuid(), CancellationToken.None);

        h.Published.Should().BeEmpty();
        h.Db.MediaAnalysisRequests.Should().BeEmpty();
    }

    [Fact]
    public async Task The_transcript_is_priced_and_held_before_it_is_requested()
    {
        using Harness h = new();
        ProjectFile file = h.AddFile("video/mp4");

        await h.Analysis().RunAsync(file, Guid.NewGuid(), CancellationToken.None);

        h.Published.Should().HaveCount(2);
        h.Published.Where(m => !m.Kinds.Contains(MediaAnalysisKinds.Transcript)).Should().ContainSingle()
            .Which.Kinds.Should().BeEquivalentTo(UploadAutoAnalysis.VideoFreeKinds);
        MediaAnalysisRequested request = h.Published.Should()
            .ContainSingle(m => m.Kinds.Contains(MediaAnalysisKinds.Transcript)).Subject;
        request.HeldSeconds.Should().Be(90);
        h.Charges.Estimates.Should().ContainSingle().Which.Unit.Should().Be(UsageKind.AsrAudioSeconds);
        h.Charges.Estimates[0].Quantity.Should().Be(90m);
        h.Charges.Holds.Should().ContainSingle().Which.EstimateMillis.Should().Be(1_000);
        h.HoldsAtPublish.Last().Should().Be(1, "the credits are held before the transcript run is published");
    }

    [Fact]
    public async Task An_unverified_uploader_gets_the_free_kinds_but_no_transcript()
    {
        using Harness h = new();
        ProjectFile file = h.AddFile("video/mp4");

        await h.Analysis(emailVerified: false).RunAsync(file, Guid.NewGuid(), CancellationToken.None);

        MediaAnalysisRequested request = h.Published.Should().ContainSingle().Subject;
        request.Kinds.Should().BeEquivalentTo(UploadAutoAnalysis.VideoFreeKinds);
        request.Kinds.Should().NotContain(MediaAnalysisKinds.Transcript);
        request.HeldSeconds.Should().BeNull();
        h.Charges.Estimates.Should().BeEmpty("an unverified uploader is never priced");
        h.Charges.Holds.Should().BeEmpty();

        MediaAnalysisRequest refusal = h.Db.MediaAnalysisRequests.Should()
            .ContainSingle(r => r.Kind == MediaAnalysisKinds.Transcript).Subject;
        refusal.State.Should().Be(MediaAnalysisStates.Failed);
        refusal.Reason.Should().Be(UploadTranscriptDecision.UnverifiedReason);
    }

    [Fact]
    public async Task An_unauthenticated_caller_gets_no_transcript_even_when_the_claim_says_verified()
    {
        using Harness h = new();
        ProjectFile file = h.AddFile("video/mp4");

        await h.Analysis(authenticated: false, emailVerified: true).RunAsync(file, Guid.NewGuid(), CancellationToken.None);

        h.Published.Should().ContainSingle().Which.Kinds.Should().BeEquivalentTo(UploadAutoAnalysis.VideoFreeKinds);
        h.Charges.Estimates.Should().BeEmpty();
        h.Db.MediaAnalysisRequests.Should().ContainSingle(r => r.Kind == MediaAnalysisKinds.Transcript)
            .Which.Reason.Should().Be(UploadTranscriptDecision.UnverifiedReason);
    }

    [Fact]
    public async Task An_unaffordable_transcript_is_priced_but_not_started_and_the_refusal_is_visible()
    {
        using Harness h = new();
        h.Charges = new FakeNonWorkflowCharges { AvailableMillis = 100, EstimateMillis = 1_000 };
        ProjectFile file = h.AddFile("video/mp4");

        await h.Analysis().RunAsync(file, Guid.NewGuid(), CancellationToken.None);

        MediaAnalysisRequested request = h.Published.Should().ContainSingle().Subject;
        request.Kinds.Should().NotContain(MediaAnalysisKinds.Transcript);
        request.Kinds.Should().BeEquivalentTo(UploadAutoAnalysis.VideoFreeKinds);
        request.HeldSeconds.Should().BeNull();
        h.Charges.Estimates.Should().ContainSingle().Which.Unit.Should().Be(UsageKind.AsrAudioSeconds);
        h.Charges.Holds.Should().BeEmpty();

        MediaAnalysisRequest refusal = h.Db.MediaAnalysisRequests.Should().ContainSingle(r => r.Kind == MediaAnalysisKinds.Transcript).Subject;
        refusal.State.Should().Be(MediaAnalysisStates.Failed);
        refusal.Reason.Should().Be(UploadTranscriptDecision.UnaffordableReason);
    }

    [Fact]
    public async Task An_unpriced_transcript_is_refused_visibly_and_never_starts()
    {
        using Harness h = new();
        h.HasTranscriptionProvider = false;
        ProjectFile file = h.AddFile("video/mp4");

        await h.Analysis().RunAsync(file, Guid.NewGuid(), CancellationToken.None);

        h.Published.Should().ContainSingle().Which.Kinds.Should().BeEquivalentTo(UploadAutoAnalysis.VideoFreeKinds);
        h.Charges.Holds.Should().BeEmpty();

        MediaAnalysisRequest refusal = h.Db.MediaAnalysisRequests.Should()
            .ContainSingle(r => r.Kind == MediaAnalysisKinds.Transcript).Subject;
        refusal.State.Should().Be(MediaAnalysisStates.Failed);
        refusal.Reason.Should().Be(UploadTranscriptDecision.UnpricedReason);
    }

    [Fact]
    public async Task A_blocked_org_with_no_own_transcription_provider_is_refused_by_name_and_nothing_is_held()
    {
        using Harness h = new();
        h.HasTranscriptionProvider = false;
        h.RequiresOwnProviders = true;
        ProjectFile file = h.AddFile("video/mp4", withProbe: false);
        DeferredUploadTranscriptService deferrals = h.Deferrals();
        await h.Analysis().RunAsync(file, Guid.NewGuid(), CancellationToken.None);
        h.AddProbe(file);

        await deferrals.ProcessOnceAsync();

        h.Charges.Holds.Should().BeEmpty();
        h.Charges.Estimates.Should().BeEmpty();
        MediaAnalysisRequest refusal = h.Db.MediaAnalysisRequests.Should()
            .ContainSingle(r => r.Kind == MediaAnalysisKinds.Transcript).Subject;
        refusal.State.Should().Be(MediaAnalysisStates.Failed);
        refusal.Reason.Should().Be(UploadTranscriptDecision.NoTranscriptionProviderReason);
        refusal.Reason.Should().Contain("NO_TRANSCRIPTION_PROVIDER");
    }

    [Fact]
    public async Task The_free_kinds_start_immediately_and_the_transcript_waits_for_the_stored_length_then_runs_once()
    {
        using Harness h = new();
        ProjectFile file = h.AddFile("video/mp4", withProbe: false);
        DeferredUploadTranscriptService deferrals = h.Deferrals();

        await h.Analysis().RunAsync(file, Guid.NewGuid(), CancellationToken.None);

        h.Published.Should().ContainSingle().Which.Kinds.Should().BeEquivalentTo(UploadAutoAnalysis.VideoFreeKinds);
        h.Db.MediaAnalysisRequests.Should().ContainSingle(r =>
            r.Kind == MediaAnalysisKinds.Transcript && r.State == MediaAnalysisStates.Pending);

        await deferrals.ProcessOnceAsync();
        h.Published.Should().ContainSingle("the length is still unknown, so nothing is priced");
        h.Charges.Estimates.Should().BeEmpty();

        h.AddProbe(file);
        await deferrals.ProcessOnceAsync();

        h.Published.Should().HaveCount(2);
        h.Published.Should().ContainSingle(m => m.Kinds.Contains(MediaAnalysisKinds.Transcript))
            .Which.HeldSeconds.Should().Be(90);
        h.Charges.Estimates.Should().ContainSingle().Which.Unit.Should().Be(UsageKind.AsrAudioSeconds);
        h.Db.MediaAnalysisRequests.Should().NotContain(r => r.State == MediaAnalysisStates.Pending);

        await deferrals.ProcessOnceAsync();
        h.Published.Should().HaveCount(2, "the deferred transcript is decided exactly once");
    }

    [Fact]
    public async Task A_pending_transcript_survives_a_restart_and_is_still_decided_once()
    {
        using Harness h = new();
        ProjectFile file = h.AddFile("video/mp4", withProbe: false);

        await h.Analysis().RunAsync(file, Guid.NewGuid(), CancellationToken.None);
        h.Db.MediaAnalysisRequests.Should().ContainSingle(r =>
            r.Kind == MediaAnalysisKinds.Transcript && r.State == MediaAnalysisStates.Pending);

        h.AddProbe(file);
        DeferredUploadTranscriptService restarted = h.Deferrals();
        await restarted.ProcessOnceAsync();

        h.Published.Should().HaveCount(2);
        h.Published.Should().ContainSingle(m => m.Kinds.Contains(MediaAnalysisKinds.Transcript));
        h.Charges.Holds.Should().ContainSingle();

        DeferredUploadTranscriptService again = h.Deferrals();
        await again.ProcessOnceAsync();
        h.Published.Should().HaveCount(2, "a second service instance does not decide it again");
    }

    [Fact]
    public async Task The_deferred_sweep_finds_the_file_without_an_active_tenant_scope()
    {
        using Harness h = new(withTenant: true);
        ProjectFile file = h.AddFile("video/mp4", withProbe: false);
        using (h.Tenant!.BeginSystemScope())
            await h.Analysis().RunAsync(file, Guid.NewGuid(), CancellationToken.None);

        h.Db.MediaAnalysisRequests.Should().ContainSingle(r => r.State == MediaAnalysisStates.Pending);
        h.AddProbe(file);
        await h.Deferrals().ProcessOnceAsync();

        h.Published.Should().HaveCount(2);
        h.Published.Should().ContainSingle(m => m.Kinds.Contains(MediaAnalysisKinds.Transcript));
        h.Db.MediaAnalysisRequests.Should().NotContain(r => r.State == MediaAnalysisStates.Pending);
    }

    [Fact]
    public async Task A_project_transferred_before_the_sweep_is_charged_to_its_new_organization()
    {
        using Harness h = new();
        ProjectFile file = h.AddFile("video/mp4", withProbe: false);
        await h.Analysis().RunAsync(file, Guid.NewGuid(), CancellationToken.None);

        Guid newOrganization = Guid.NewGuid();
        h.Project.OrganizationId = newOrganization;
        h.Db.SaveChanges();
        h.AddProbe(file);
        await h.Deferrals().ProcessOnceAsync();

        h.Charges.Holds.Should().ContainSingle().Which.Org.Should().Be(newOrganization);
        h.Db.MediaAnalysisRequests.Should().ContainSingle(r => r.Kind == MediaAnalysisKinds.Transcript)
            .Which.OrganizationId.Should().Be(newOrganization);
    }

    [Fact]
    public async Task Two_replicas_claim_one_pending_transcript_and_only_one_holds_and_publishes()
    {
        using Harness h = new(sqlite: true);
        ProjectFile file = h.AddFile("video/mp4", withProbe: false);
        await h.Analysis().RunAsync(file, Guid.NewGuid(), CancellationToken.None);
        h.AddProbe(file);

        using InferenceApiDbContext first = h.NewDb();
        using InferenceApiDbContext second = h.NewDb();
        await Task.WhenAll(
            h.Deferrals(first).ProcessOnceAsync(),
            h.Deferrals(second).ProcessOnceAsync());

        h.Charges.Holds.Should().ContainSingle("the atomic claim lets only one replica take the hold");
        h.Published.Should().HaveCount(2);
        h.Published.Should().ContainSingle(m => m.Kinds.Contains(MediaAnalysisKinds.Transcript));
        using InferenceApiDbContext check = h.NewDb();
        check.MediaAnalysisRequests.Should().NotContain(r =>
            r.State == MediaAnalysisStates.Pending || r.State == MediaAnalysisStates.Claimed);
    }

    [Fact]
    public async Task A_claimant_whose_lease_was_taken_over_mid_decision_writes_nothing()
    {
        using Harness h = new();
        ProjectFile file = h.AddFile("video/mp4", withProbe: false);
        await h.Analysis().RunAsync(file, Guid.NewGuid(), CancellationToken.None);

        MediaAnalysisRequest pending = h.Db.MediaAnalysisRequests.Should()
            .ContainSingle(r => r.Kind == MediaAnalysisKinds.Transcript).Subject;
        DateTime staleToken = DateTime.UtcNow.AddMinutes(-1);
        pending.State = MediaAnalysisStates.Claimed;
        pending.UpdatedAt = staleToken;
        h.Db.SaveChanges();
        MediaAnalysisRequest staleCopy = new()
        {
            Id = pending.Id,
            RequestId = pending.RequestId,
            ProjectId = pending.ProjectId,
            OrganizationId = pending.OrganizationId,
            MediaRef = pending.MediaRef,
            Kind = pending.Kind,
            State = MediaAnalysisStates.Claimed,
            UpdatedAt = staleToken,
            CreatedAt = pending.CreatedAt
        };

        pending.UpdatedAt = DateTime.UtcNow;
        h.Db.SaveChanges();

        UploadTranscriptOutcome outcome = await h.Decision()
            .ProcessClaimedAsync(staleCopy, TimeSpan.FromMinutes(10), DateTime.UtcNow, CancellationToken.None);

        outcome.Should().Be(UploadTranscriptOutcome.Abandoned);
        h.Charges.Holds.Should().BeEmpty("a lost lease never takes credits");
        h.Published.Should().ContainSingle("only the free kinds were published");
        h.Db.MediaAnalysisRequests.Should().ContainSingle(r => r.State == MediaAnalysisStates.Claimed);
    }

    [Fact]
    public async Task Two_decisions_for_the_same_file_buy_one_transcript_and_one_charge()
    {
        using Harness h = new(sqlite: true);
        ProjectFile file = h.AddFile("video/mp4", withProbe: false);
        await h.Analysis().RunAsync(file, Guid.NewGuid(), CancellationToken.None);
        h.Db.MediaAnalysisRequests.Add(new MediaAnalysisRequest
        {
            Id = Guid.NewGuid(),
            RequestId = Guid.NewGuid(),
            ProjectId = h.Project.Id,
            OrganizationId = OrganizationId,
            MediaRef = $"file:{file.Id}",
            Kind = MediaAnalysisKinds.Transcript,
            Language = string.Empty,
            State = MediaAnalysisStates.Pending,
            Reason = UploadTranscriptDecision.PendingReason,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        });
        h.Db.SaveChanges();
        h.AddProbe(file);

        using InferenceApiDbContext first = h.NewDb();
        using InferenceApiDbContext second = h.NewDb();
        await Task.WhenAll(
            h.Deferrals(first).ProcessOnceAsync(),
            h.Deferrals(second).ProcessOnceAsync());

        h.Charges.Holds.Should().ContainSingle("one file buys one transcript");
        h.Published.Should().HaveCount(2);
        h.Published.Should().ContainSingle(m => m.Kinds.Contains(MediaAnalysisKinds.Transcript));
    }

    [Fact]
    public async Task A_pending_transcript_whose_billing_is_off_at_the_sweep_becomes_a_visible_failure()
    {
        using Harness h = new();
        ProjectFile file = h.AddFile("video/mp4", withProbe: false);
        await h.Analysis().RunAsync(file, Guid.NewGuid(), CancellationToken.None);

        await h.Deferrals(billing: false).ProcessOnceAsync();

        MediaAnalysisRequest refused = h.Db.MediaAnalysisRequests.Should()
            .ContainSingle(r => r.Kind == MediaAnalysisKinds.Transcript).Subject;
        refused.State.Should().Be(MediaAnalysisStates.Failed);
        refused.Reason.Should().Be(UploadTranscriptDecision.BillingOffReason);
        h.Published.Should().ContainSingle("only the free kinds were ever published");
    }

    [Fact]
    public async Task A_deferred_transcript_that_never_gets_a_length_is_refused_visibly()
    {
        using Harness h = new();
        ProjectFile file = h.AddFile("video/mp4", withProbe: false);
        DeferredUploadTranscriptService deferrals = h.Deferrals(deadline: TimeSpan.Zero);

        await h.Analysis().RunAsync(file, Guid.NewGuid(), CancellationToken.None);
        await deferrals.ProcessOnceAsync();

        h.Db.MediaAnalysisRequests.Should().NotContain(r => r.State == MediaAnalysisStates.Pending);
        MediaAnalysisRequest refusal = h.Db.MediaAnalysisRequests.Should()
            .ContainSingle(r => r.Kind == MediaAnalysisKinds.Transcript).Subject;
        refusal.State.Should().Be(MediaAnalysisStates.Failed);
        refusal.Reason.Should().Be(UploadTranscriptDecision.NotMeasuredReason);
    }

    [Fact]
    public async Task An_audio_upload_asks_only_for_the_kinds_that_do_not_need_a_picture()
    {
        using Harness h = new();
        ProjectFile file = h.AddFile("audio/wav");

        await h.Analysis(billing: false).RunAsync(file, Guid.NewGuid(), CancellationToken.None);

        h.Published.Should().ContainSingle().Which.Kinds
            .Should().BeEquivalentTo(new[] { MediaAnalysisKinds.Silence, MediaAnalysisKinds.Beats });
    }

    [Fact]
    public async Task The_shared_upload_path_asks_for_the_analysis_after_the_derivatives()
    {
        using Harness h = new();
        ProjectFile file = h.AddFile("video/mp4");
        Mock<IFileStorageService> storage = new();
        storage.Setup(s => s.GetObjectETagAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("etag-1");
        ProjectFileAddedEffects effects = new(
            h.Publisher.Object,
            new ReelBolt.Inference.Api.Services.Background.ChannelBackgroundTaskQueue<ReelBolt.Inference.Api.Services.Background.FileSummarizationTask>(10),
            storage.Object,
            uploadAnalysis: h.Setting(),
            autoAnalysis: h.Analysis(billing: false));

        await effects.RunAsync(file, Guid.NewGuid(), CancellationToken.None);

        h.Published.Should().ContainSingle().Which.Kinds.Should().Contain(MediaAnalysisKinds.Silence);
    }

    [Fact]
    public async Task Re_adding_a_file_does_not_request_the_kinds_that_are_already_running()
    {
        using Harness h = new();
        ProjectFile file = h.AddFile("video/mp4");
        DateTime now = DateTime.UtcNow;
        h.Db.MediaAnalysisRequests.Add(new MediaAnalysisRequest
        {
            Id = Guid.NewGuid(),
            RequestId = Guid.NewGuid(),
            ProjectId = h.Project.Id,
            OrganizationId = OrganizationId,
            MediaRef = $"file:{file.Id}",
            Kind = MediaAnalysisKinds.Silence,
            State = MediaAnalysisStates.Running,
            CreatedAt = now,
            UpdatedAt = now
        });
        h.Db.SaveChanges();

        await h.Analysis(billing: false).RunAsync(file, Guid.NewGuid(), CancellationToken.None);

        h.Published.Should().ContainSingle().Which.Kinds.Should().NotContain(MediaAnalysisKinds.Silence);
    }
}
