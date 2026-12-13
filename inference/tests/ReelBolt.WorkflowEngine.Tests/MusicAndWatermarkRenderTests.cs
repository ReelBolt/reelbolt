#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Tenancy;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Services.Storage;
using ReelBolt.WorkflowEngine.Services.Video;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

public class MusicAndWatermarkRenderTests
{
    private static readonly Guid PolicyOrgId = Guid.Parse("b8b0b8b0-0000-4000-8000-00000000b8b0");

    private static OrganizationEntitlementSet TrialPlan() => new()
    {
        Tier = "trial",
        MaxOutputHeight = OutputPolicyFilterBuilder.DefaultMaxHeight,
        Watermark = true
    };

    private static string AudioGraph(PlanToRenderRun run) =>
        string.Join("\n", FamilyRenderFixture.Graphs(run).Where(g => g.Contains("[aout]", StringComparison.Ordinal)));

    private static string VideoGraphs(PlanToRenderRun run) =>
        string.Join("\n", FamilyRenderFixture.Graphs(run).Where(g => g.Contains("[vout]", StringComparison.Ordinal)));

    private static async Task<PlanToRenderRun> RenderedAsync(FamilyRenderFixture fixture, string decision)
    {
        PlanToRenderRun run = await fixture.RunAsync(decision);
        run.Plan.Status.Should().Be(StepStatus.Completed, run.Plan.Output + run.Diagnostics + string.Join("\n", fixture.PlannerLog));
        run.Render!.Status.Should().Be(StepStatus.Completed, run.Render.ErrorDetails ?? run.Render.Output);
        return run;
    }

    private static FamilyRenderFixture WithConfiguredMusic(Func<RunTimelineStepConfig, RunTimelineStepConfig>? also = null)
    {
        Guid musicId = Guid.NewGuid();
        FamilyRenderFixture fixture = new(ReelCompileFixture.SingleSourceArtifact(10.0))
        {
            Config = c => (also ?? (x => x))(c with { PrePaddingMs = 0, PostPaddingMs = 0, EnableMusic = true, MusicTrackProjectFileId = musicId })
        };
        string musicKey = $"projects/{fixture.ProjectId:D}/userFiles/music.mp3";
        fixture.ProjectFiles.Add(new ProjectWorkspaceFile(musicId, fixture.ProjectId, "music.mp3", null, "userFiles", musicKey, "audio/mpeg", 4096, DateTime.UtcNow, null));
        return fixture;
    }

    private static string WatermarkRaster()
    {
        string asset = Path.Combine(Path.GetTempPath(), $"reelbolt-wm-{Guid.NewGuid():N}.png");
        File.WriteAllBytes(asset, [0x89, 0x50, 0x4E, 0x47]);
        return asset;
    }

    [Fact]
    public async Task A_trial_plan_composites_the_watermark_on_the_capped_frame_from_its_own_input()
    {
        // Given a trial organization and a present raster
        string asset = WatermarkRaster();
        try
        {
            using FamilyRenderFixture fixture = new(ReelCompileFixture.SingleSourceArtifact(10.0))
            {
                OrganizationId = PolicyOrgId,
                Entitlements = TrialPlan(),
                WatermarkAssetPath = asset
            };

            // When a 1080p keep is planned and rendered
            PlanToRenderRun run = await RenderedAsync(fixture, ReelCompileFixture.DecisionJson("s0"));

            // Then the mark is an input of the render
            run.FfmpegCalls.SelectMany(a => a).Should().Contain(asset);

            // And it is 15% of the capped width, bottom-right
            string graph = VideoGraphs(run);
            graph.Should().Contain("format=rgba,scale=192:-1:flags=bilinear[wm]");
            graph.Should().Contain("[wm]overlay=x='main_w-overlay_w-24':y='main_h-overlay_h-24'");
        }
        finally
        {
            File.Delete(asset);
        }
    }

    [Fact]
    public async Task A_plan_without_the_watermark_never_reads_the_configured_raster()
    {
        // Given a paid organization and a configured raster
        string asset = WatermarkRaster();
        try
        {
            using FamilyRenderFixture fixture = new(ReelCompileFixture.SingleSourceArtifact(10.0))
            {
                OrganizationId = PolicyOrgId,
                Entitlements = new OrganizationEntitlementSet { Tier = "pro" },
                WatermarkAssetPath = asset
            };

            // When it is planned and rendered
            PlanToRenderRun run = await RenderedAsync(fixture, ReelCompileFixture.DecisionJson("s0"));

            // Then no call reads the mark and nothing is capped
            run.FfmpegCalls.SelectMany(a => a).Should().NotContain(asset);
            VideoGraphs(run).Should().NotContain("[wm]").And.NotContain("min(ih,");
        }
        finally
        {
            File.Delete(asset);
        }
    }

    [Fact]
    public async Task Music_named_only_by_the_config_is_applied_and_mixed_into_the_render()
    {
        // Given music named only by the step config
        using FamilyRenderFixture fixture = WithConfiguredMusic();

        // When it is planned and rendered
        PlanToRenderRun run = await RenderedAsync(fixture, ReelCompileFixture.DecisionJson("s0"));

        // Then the plan says the config's track applied
        JsonElement music = run.PlanOutput.GetProperty("music");
        music.GetProperty("applied").GetBoolean().Should().BeTrue();
        music.GetProperty("source").GetString().Should().Be("config");

        // And the render mixes the track under the source
        string audio = AudioGraph(run);
        audio.Should().MatchRegex(@"\[[1-9][0-9]*:a\]", "the music track is an input of the render's mix");
        audio.Should().Contain("[0:a]", "the source's own sound still plays");
        audio.Should().Contain("amix");
    }

    [Fact]
    public async Task Music_that_is_the_whole_soundtrack_plays_through_the_peak_limiter()
    {
        // Given configured music over a muted source
        using FamilyRenderFixture fixture = WithConfiguredMusic(c => c with { MuteSourceAudio = true });

        // When it is planned and rendered
        PlanToRenderRun run = await RenderedAsync(fixture, ReelCompileFixture.DecisionJson("s0"));

        // Then the plan reports the sole soundtrack level
        JsonElement music = run.PlanOutput.GetProperty("music");
        music.GetProperty("applied").GetBoolean().Should().BeTrue();
        music.GetProperty("bedBasis").GetString().Should().Be("sole_soundtrack");

        // And the render plays only the music, limited
        string audio = AudioGraph(run);
        IReadOnlyList<string> mix = run.FfmpegCalls.Single(a => a.Contains("-filter_complex") && a[a.ToList().IndexOf("-filter_complex") + 1].Contains("[aout]", StringComparison.Ordinal));
        mix.Count(a => a == "-i").Should().Be(1, "the clip's own sound is muted, so the music is the only input of the mix");
        mix.Should().NotContain(a => a.Contains("asset-000", StringComparison.Ordinal));
        audio.Should().Contain("[0:a]", "the music is that input");
        audio.Should().Contain(MusicMixFilterBuilder.SoleSoundtrackLimiter, "nothing else stands between a loud master and clipping");
    }
}
