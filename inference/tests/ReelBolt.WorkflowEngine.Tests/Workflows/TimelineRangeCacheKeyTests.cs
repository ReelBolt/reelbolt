using System;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.WorkflowEngine.Execution.Caching;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Workflows;

public sealed class TimelineRangeCacheKeyTests
{
    private static readonly Guid Timeline = Guid.Parse("22222222-2222-4222-8222-222222222222");

    private static string Config(int? revision = 3, long? inFrame = 10, long? outFrame = 40)
    {
        string rev = revision is { } r ? $",\"timelineRevision\":{r}" : "";
        string range = inFrame is { } i && outFrame is { } o ? $",\"timelineInFrame\":{i},\"timelineOutFrame\":{o}" : "";
        return $"{{\"sources\":[{{\"kind\":\"TimelineRange\",\"timelineId\":\"{Timeline}\"{rev}{range}}}]}}";
    }

    private static StepCacheKeyInputs Inputs(string config, string? component) => new()
    {
        ProjectId = Guid.Parse("11111111-1111-4111-8111-111111111111"),
        StepType = StepType.VideoAnalyze,
        AgentType = AgentType.VideoTransform,
        AgentDefinitionId = Guid.Parse("33333333-3333-4333-8333-333333333333"),
        AgentInputContextMode = AgentInputContextMode.PreviousStepOnly,
        MaxIterations = 1,
        ProjectFileFingerprint = "fp",
        VideoAnalyzeConfigJson = config,
        TimelineRangeSources = component
    };

    private static string? Component(string config) =>
        TimelineRangeCacheSources.Component(TimelineRangeCacheSources.Read(config), _ => 9);

    private static string Key(string config) => new StepCacheKeyBuilder().Build(Inputs(config, Component(config)));

    [Fact]
    public void The_key_covers_timeline_revision_and_range()
    {
        string baseline = Key(Config());

        Key(Config()).Should().Be(baseline);
        Key(Config(revision: 4)).Should().NotBe(baseline);
        Key(Config(inFrame: 11)).Should().NotBe(baseline);
        Key(Config(outFrame: 41)).Should().NotBe(baseline);
        Key(Config(inFrame: null, outFrame: null)).Should().NotBe(baseline);
    }

    [Fact]
    public void The_timeline_range_component_alone_changes_the_key_of_one_config()
    {
        string config = Config();
        StepCacheKeyBuilder builder = new();

        string none = builder.Build(Inputs(config, null));
        string one = builder.Build(Inputs(config, "a"));
        string other = builder.Build(Inputs(config, "b"));

        one.Should().NotBe(none);
        other.Should().NotBe(one);
    }

    [Fact]
    public void An_unpinned_source_changes_the_key_when_only_the_current_revision_changes()
    {
        string config = Config(revision: null);
        StepCacheKeyBuilder builder = new();

        string at9 = builder.Build(Inputs(config, TimelineRangeCacheSources.Component(TimelineRangeCacheSources.Read(config), _ => 9)));
        string at10 = builder.Build(Inputs(config, TimelineRangeCacheSources.Component(TimelineRangeCacheSources.Read(config), _ => 10)));

        at10.Should().NotBe(at9);
    }

    [Fact]
    public void An_unpinned_source_is_keyed_by_the_current_revision()
    {
        Component(Config(revision: null)).Should().Contain("@9[");
    }

    [Fact]
    public void A_config_without_a_timeline_source_adds_nothing()
    {
        const string plain = "{\"sources\":[{\"kind\":\"ProjectFile\"}]}";

        TimelineRangeCacheSources.Read(plain).Should().BeEmpty();
        Component(plain).Should().BeNull();
        new StepCacheKeyBuilder().Build(Inputs(plain, null)).Should().Be(new StepCacheKeyBuilder().Build(Inputs(plain, null)));
        DeterministicStepRevisions.For(StepType.VideoAnalyze, plain).Should().Be(DeterministicStepRevisions.For(StepType.VideoAnalyze));
    }

    [Fact]
    public void The_revision_tag_is_appended_only_for_a_timeline_source()
    {
        DeterministicStepRevisions.For(StepType.VideoAnalyze, Config()).Should().EndWith("+timeline-range-1")
            .And.StartWith(DeterministicStepRevisions.For(StepType.VideoAnalyze));
        DeterministicStepRevisions.For(StepType.VideoCompile, Config()).Should().NotContain("timeline-range");
    }

    [Fact]
    public void A_null_component_is_not_hashed_so_other_keys_are_unchanged()
    {
        StepCacheKeyInputs with = Inputs("{}", null);

        new StepCacheKeyBuilder().Build(with).Should().NotBe(new StepCacheKeyBuilder().Build(with with { TimelineRangeSources = "x" }));
    }
}
