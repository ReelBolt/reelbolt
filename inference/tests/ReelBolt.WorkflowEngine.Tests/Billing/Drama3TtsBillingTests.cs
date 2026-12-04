#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using Microsoft.Data.Sqlite;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using ReelBolt.Inference.Api.Services.Billing;
using ReelBolt.Inference.Api.Services.ChangeRequests;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Inference;
using ReelBolt.Shared.Metering;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.ChangeRequests;
using ReelBolt.WorkflowEngine.Data;
using ReelBolt.WorkflowEngine.Services.Billing;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Billing;

/// <summary>
/// Drama 3 (Fish Audio) is billed by the UTF-8 length of the input text at the durable $50.00 per
/// 1,000,000-byte list price. The vendor's launch promotion is deliberately not modelled.
/// </summary>
public sealed class Drama3TtsBillingTests
{
    private const string DramaModel = "drama-3";
    private static readonly DateTime Past = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly Guid OrgId = Guid.NewGuid();

    private sealed class FixedSource(ModelPriceSnapshot snapshot) : IModelPriceSource
    {
        public Task<ModelPriceSnapshot> LoadAsync(CancellationToken ct) => Task.FromResult(snapshot);
    }

    private sealed class FakeSpeech : ISpeechSynthesisClient
    {
        public Task<SynthesizedSpeech> SynthesizeAsync(SpeechRequest request, CancellationToken ct) =>
            Task.FromResult(new SynthesizedSpeech(new MemoryStream(), "audio/wav"));
    }

    private sealed class CapturingSink : IUsageEventSink
    {
        public List<UsageEvent> Events { get; } = [];

        public Task WriteAsync(IReadOnlyList<UsageEvent> events, CancellationToken ct)
        {
            Events.AddRange(events);
            return Task.CompletedTask;
        }
    }

    private static SuggestedPrice DramaSuggestion() =>
        PriceBook.SuggestFor(InferenceProviderKind.FishAudio, InferenceProviderCapability.SpeechSynthesis, DramaModel)
            .Should().ContainSingle().Subject;

    private static (ModelPriceService Prices, Guid CapabilityId, ResolvedSpeechSynthesisProvider Provider) Wire()
    {
        SuggestedPrice suggestion = DramaSuggestion();
        Guid capabilityId = Guid.NewGuid();
        Guid providerId = Guid.NewGuid();
        ModelPriceSnapshot snapshot = new(
            [new PricedCapability(capabilityId, providerId, null, InferenceProviderKind.FishAudio,
                InferenceProviderCapability.SpeechSynthesis, DramaModel)],
            [PriceBook.ToRow(capabilityId, suggestion, Past)],
            []);
        ModelPriceService prices = new(new FixedSource(snapshot));
        ResolvedSpeechSynthesisProvider provider = new(
            capabilityId, "fish", InferenceProviderKind.FishAudio, "https://api.fish.audio", DramaModel, "k", 60,
            AccountId: providerId);
        return (prices, capabilityId, provider);
    }

    private static async Task<UsageEvent> SettleAsync(string text)
    {
        (ModelPriceService prices, _, ResolvedSpeechSynthesisProvider provider) = Wire();
        CapturingSink sink = new();
        UsageRecorder recorder = new(prices, sink, NullLogger<UsageRecorder>.Instance);

        using (UsageScope.Begin(OrgId, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), UsageSource.Workflow))
            await new MeteringSpeechSynthesisClient(new FakeSpeech(), provider, recorder)
                .SynthesizeAsync(new SpeechRequest(text, null, null), CancellationToken.None);

        await recorder.StartAsync(CancellationToken.None);
        await recorder.StopAsync(CancellationToken.None);
        return sink.Events.Should().ContainSingle().Subject;
    }

    [Fact]
    public void The_catalogue_prices_drama_3_at_fifty_dollars_per_million_utf8_bytes()
    {
        SuggestedPrice suggestion = DramaSuggestion();

        suggestion.Unit.Should().Be(UsageKind.TtsInputBytes);
        suggestion.Variant.Should().BeNull();
        suggestion.CostUsdPerUnit.Should().Be(50m / 1_000_000m);
    }

    [Fact]
    public async Task A_synthesis_settles_at_fifty_dollars_per_million_utf8_bytes()
    {
        UsageEvent row = await SettleAsync("hello");

        row.Kind.Should().Be(UsageKind.TtsInputBytes);
        row.Quantity.Should().Be(5m);
        row.CostUsd.Should().Be(5m * 50m / 1_000_000m);
        row.CreditsMillis.Should().Be(50L, "five bytes at $50/M is $0.00025, which is 10 millicredits a byte");
        row.ModelName.Should().Be(DramaModel);
    }

    [Theory]
    [InlineData("héllo", 6)]
    [InlineData("你好", 6)]
    [InlineData("héllo 你好", 13)]
    public async Task Accented_and_cjk_text_settle_by_utf8_length(string text, int expectedBytes)
    {
        Encoding.UTF8.GetByteCount(text).Should().Be(expectedBytes);

        UsageEvent row = await SettleAsync(text);

        row.Quantity.Should().Be(expectedBytes);
        row.CostUsd.Should().Be(expectedBytes * 50m / 1_000_000m);
        row.CreditsMillis.Should().Be(expectedBytes * 10L);
    }

    private static async Task<long> SettleAllAsync(
        ModelPriceService prices, ResolvedSpeechSynthesisProvider provider, params string[] texts)
    {
        CapturingSink sink = new();
        UsageRecorder recorder = new(prices, sink, NullLogger<UsageRecorder>.Instance);
        using (UsageScope.Begin(OrgId, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), UsageSource.Workflow))
        {
            ISpeechSynthesisClient client = new MeteringSpeechSynthesisClient(new FakeSpeech(), provider, recorder);
            foreach (string text in texts)
            {
                await client.SynthesizeAsync(new SpeechRequest(text, null, null), CancellationToken.None);
            }
        }

        await recorder.StartAsync(CancellationToken.None);
        await recorder.StopAsync(CancellationToken.None);
        return sink.Events.Sum(e => e.CreditsMillis);
    }

    private sealed class EngineFactory(SqliteConnection connection) : IDbContextFactory<WorkflowEngineDbContext>
    {
        public WorkflowEngineDbContext CreateDbContext() =>
            new(new DbContextOptionsBuilder<WorkflowEngineDbContext>().UseSqlite(connection).Options);

        public Task<WorkflowEngineDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(CreateDbContext());
    }

    private static (SqliteConnection Connection, EngineFactory Factory) NewEngine()
    {
        SqliteConnection connection = new("Data Source=:memory:");
        connection.Open();
        using (WorkflowEngineDbContext db = new(
                   new DbContextOptionsBuilder<WorkflowEngineDbContext>().UseSqlite(connection).Options))
        {
            db.Database.EnsureCreated();
            db.Database.ExecuteSqlRaw(
                """
                CREATE TABLE IF NOT EXISTS "project_pronunciation_entries" (
                    "id" TEXT NOT NULL CONSTRAINT "pk_project_pronunciation_entries" PRIMARY KEY,
                    "project_id" TEXT NOT NULL,
                    "term" TEXT NOT NULL,
                    "spelling" TEXT NOT NULL,
                    "case_sensitive" INTEGER NOT NULL,
                    "created_at" TEXT NOT NULL,
                    "updated_at" TEXT NOT NULL
                );
                """);
        }

        return (connection, new EngineFactory(connection));
    }

    private static string InlineConfig(params string[] lines) =>
        InlineConfigWithOverrides(null, lines);

    private static string InlineConfigWithOverrides(
        IReadOnlyList<PronunciationOverride>? pronunciationOverrides, params string[] lines) => JsonSerializer.Serialize(
        new VoiceoverStepConfig(
            new VoiceoverSource(VoiceoverSourceKind.Inline, [.. lines.Select((text, index) => new VoiceoverLine(text, index))]),
            PronunciationOverrides: pronunciationOverrides),
        VoiceoverStepConfig.JsonOptions);

    private static async Task<long?> VoiceoverHoldAsync(
        EngineFactory factory, ModelPriceService prices, ResolvedSpeechSynthesisProvider provider,
        string config, Guid projectId, string? overridesJson = null)
    {
        Mock<IInferenceProviderResolver> resolver = new();
        resolver.Setup(r => r.ResolveSpeechSynthesisAsync(It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(provider);
        UsageHistoryCreditHoldEstimator estimator = new(
            factory,
            Options.Create(new StepCreditEstimateOptions()),
            NullLogger<UsageHistoryCreditHoldEstimator>.Instance,
            videoProviders: resolver.Object,
            prices: prices);
        return await estimator.TryVoiceoverHoldMillisAsync(config, projectId, overridesJson);
    }

    [Fact]
    public async Task A_multiline_accented_inline_voiceover_holds_exactly_what_it_settles()
    {
        (ModelPriceService prices, _, ResolvedSpeechSynthesisProvider provider) = Wire();
        (SqliteConnection connection, EngineFactory factory) = NewEngine();
        using (connection)
        {
            long? hold = await VoiceoverHoldAsync(factory, prices, provider, InlineConfig("héllo", "你好"), Guid.NewGuid());
            long settled = await SettleAllAsync(prices, provider, "héllo", "你好");

            hold.Should().Be(settled);
            hold.Should().Be(120L, "two six-byte lines at 10 millicredits a byte");
            hold.Should().NotBe(StepUsageProfiles.SeedFallbackMillis(UsageKind.TtsInputBytes, 1_200m),
                "the profile plan is not the exact figure");
        }
    }

    [Fact]
    public async Task A_project_glossary_that_lengthens_a_line_is_in_the_hold()
    {
        (ModelPriceService prices, _, ResolvedSpeechSynthesisProvider provider) = Wire();
        (SqliteConnection connection, EngineFactory factory) = NewEngine();
        Guid projectId = Guid.NewGuid();
        using (connection)
        {
            await using (WorkflowEngineDbContext db = factory.CreateDbContext())
            {
                db.ProjectPronunciationEntries.Add(new ProjectPronunciationEntry
                {
                    Id = Guid.NewGuid(),
                    ProjectId = projectId,
                    Term = "cafe",
                    Spelling = "cafeteria",
                    CaseSensitive = false,
                    CreatedAt = Past,
                    UpdatedAt = Past
                });
                await db.SaveChangesAsync();
            }

            long? hold = await VoiceoverHoldAsync(factory, prices, provider, InlineConfig("cafe", "你好"), projectId);

            string spoken = PronunciationRespeller.Apply("cafe", [new GlossaryEntry("cafe", "cafeteria", false)]).Text;
            spoken.Should().Be("cafeteria");
            long settled = await SettleAllAsync(prices, provider, spoken, "你好");

            hold.Should().Be(settled);
            hold.Should().Be(150L, "cafeteria (9 bytes) + 你好 (6 bytes) at 10 millicredits a byte");
        }
    }

    [Fact]
    public async Task A_change_request_line_respelling_is_in_the_hold()
    {
        (ModelPriceService prices, _, ResolvedSpeechSynthesisProvider provider) = Wire();
        (SqliteConnection connection, EngineFactory factory) = NewEngine();
        using (connection)
        {
            const string overrides =
                """{"vo0":{"pronunciation":[{"term":"cafe","spelling":"cafeteria"}]}}""";

            long? hold = await VoiceoverHoldAsync(
                factory, prices, provider, InlineConfig("cafe", "你好"), Guid.NewGuid(), overrides);
            long settled = await SettleAllAsync(prices, provider, "cafeteria", "你好");

            hold.Should().Be(settled);
            hold.Should().Be(150L, "the vo0 respelling lengthens the spoken line to 9 bytes");
        }
    }

    [Fact]
    public async Task A_whole_step_star_respelling_is_in_the_hold()
    {
        (ModelPriceService prices, _, ResolvedSpeechSynthesisProvider provider) = Wire();
        (SqliteConnection connection, EngineFactory factory) = NewEngine();
        using (connection)
        {
            const string overrides =
                """{"*":{"pronunciation":[{"term":"cafe","spelling":"cafeteria"}]}}""";

            long? hold = await VoiceoverHoldAsync(
                factory, prices, provider, InlineConfig("cafe", "你好"), Guid.NewGuid(), overrides);
            long settled = await SettleAllAsync(prices, provider, "cafeteria", "你好");

            hold.Should().Be(settled);
            hold.Should().Be(150L, "the star override reaches the line that contains the term");
        }
    }

    [Fact]
    public async Task A_change_request_text_override_is_in_the_hold()
    {
        (ModelPriceService prices, _, ResolvedSpeechSynthesisProvider provider) = Wire();
        (SqliteConnection connection, EngineFactory factory) = NewEngine();
        using (connection)
        {
            const string overrides = """{"vo0":{"text":"cafe with a much longer ending"}}""";
            const string longer = "cafe with a much longer ending";

            long? hold = await VoiceoverHoldAsync(
                factory, prices, provider, InlineConfig("cafe", "你好"), Guid.NewGuid(), overrides);
            long settled = await SettleAllAsync(prices, provider, longer, "你好");

            hold.Should().Be(settled);
            hold.Should().Be((Encoding.UTF8.GetByteCount(longer) + Encoding.UTF8.GetByteCount("你好")) * 10L);
        }
    }

    [Fact]
    public async Task A_whole_step_star_text_override_is_in_the_hold()
    {
        (ModelPriceService prices, _, ResolvedSpeechSynthesisProvider provider) = Wire();
        (SqliteConnection connection, EngineFactory factory) = NewEngine();
        using (connection)
        {
            const string overrides = """{"*":{"text":"cafeteria"}}""";

            long? hold = await VoiceoverHoldAsync(
                factory, prices, provider, InlineConfig("cafe", "你好"), Guid.NewGuid(), overrides);
            long settled = await SettleAllAsync(prices, provider, "cafeteria", "cafeteria");

            hold.Should().Be(settled);
            hold.Should().Be(180L, "the star text replaces every line with nine bytes");
        }
    }

    [Fact]
    public async Task A_step_override_covers_the_project_glossary_term()
    {
        (ModelPriceService prices, _, ResolvedSpeechSynthesisProvider provider) = Wire();
        (SqliteConnection connection, EngineFactory factory) = NewEngine();
        Guid projectId = Guid.NewGuid();
        using (connection)
        {
            await using (WorkflowEngineDbContext db = factory.CreateDbContext())
            {
                db.ProjectPronunciationEntries.Add(new ProjectPronunciationEntry
                {
                    Id = Guid.NewGuid(),
                    ProjectId = projectId,
                    Term = "cafe",
                    Spelling = "cafeteria",
                    CaseSensitive = false,
                    CreatedAt = Past,
                    UpdatedAt = Past
                });
                await db.SaveChangesAsync();
            }

            string config = InlineConfigWithOverrides(
                [new PronunciationOverride("cafe", "cafe", false)], "cafe", "你好");
            long? hold = await VoiceoverHoldAsync(factory, prices, provider, config, projectId);
            long settled = await SettleAllAsync(prices, provider, "cafe", "你好");

            hold.Should().Be(settled);
            hold.Should().Be(100L, "the step override removes the longer project respelling");
        }
    }

    [Fact]
    public async Task The_exact_price_shown_equals_the_settled_figure()
    {
        (ModelPriceService prices, _, ResolvedSpeechSynthesisProvider provider) = Wire();
        const string text = "Héllo 你好";
        long bytes = Encoding.UTF8.GetByteCount(text);

        Mock<IInferenceProviderResolver> resolver = new();
        resolver.Setup(r => r.ResolveSpeechSynthesisAsync(It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(provider);
        WorkflowStep step = new()
        {
            StepType = StepType.Voiceover,
            VoiceoverConfigJson = """{"source":{"kind":"ScriptScenes","scriptwriterStepOrder":2}}"""
        };
        string output = "{\"view\":{\"lines\":[{\"id\":\"vo0\",\"status\":\"ok\",\"durationSec\":2,\"text\":\"" + text + "\"}]}}";

        StepChangeExactPrice? exact = await StepChangeExactPriceCalculator.TryComputeAsync(
            step, new ChangeRequestPayload(null, ["vo0"], null), output, resolver.Object, prices, CancellationToken.None);

        UsageEvent settled = await SettleAsync(text);
        exact!.Millis.Should().Be(settled.CreditsMillis);
        exact.Millis.Should().Be(bytes * 10L);
    }
}
