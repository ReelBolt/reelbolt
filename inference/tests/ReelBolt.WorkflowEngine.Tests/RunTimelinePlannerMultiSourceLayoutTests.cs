#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Tests.Video.Parity;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

public partial class RunTimelinePlannerTests
{
    private const double MultiSourceChannelLimitDb = 1.0;

    [X264Theory]
    [InlineData("surround", 6, "")]
    [InlineData("surround", 6, "Fade")]
    [InlineData("mono", 1, "Fade")]
    [InlineData("mono", 1, "DipToBlack")]
    public async Task Plan_to_render_a_film_cut_from_two_spans_delivers_the_layout_and_levels_the_compile_delivers(string kind, int channels, string seamWord)
    {
        // Given a source of one layout with two kept spans
        using MultiSourceFilmMedia.Work work = new();
        string source = MultiSourceFilmMedia.SingleColourFilm(work.File("source.mp4"), kind, 6);
        VideoAnalysisArtifact artifact = MultiSourceArtifact([("s0", 0.0, 1.2), ("s1", 1.5, 2.7)], 6, audioChannels: channels);

        // When the plan is rendered with real ffmpeg
        MultiSourceFilm film = await MultiSourcePlanAndRenderAsync(
            work, artifact, MultiSourceDecision(("s0", ""), ("s1", seamWord)), new Dictionary<Guid, string> { [MultiSourceFilmFile] = source },
            cfg => cfg with
            {
                PrePaddingMs = 0,
                PostPaddingMs = 0,
                TransitionPolicy = seamWord.Length == 0 ? cfg.TransitionPolicy : VideoTransitionPolicy.Editor
            });

        // Then the delivered stream has the channels and the levels the compile delivers on the same input
        MultiSourceAssertRendered(film);
        System.Text.Json.JsonElement reference = CompileReference.Of($"film|{kind}|{channels}|{seamWord}");
        (int deliveredChannels, _) = MultiSourceFilmMedia.AudioLayout(film.Path!);
        int compiledChannels = reference.GetProperty("channels").GetInt32();
        deliveredChannels.Should().Be(compiledChannels, $"{kind}: the delivered film has the compile's channels");
        List<string> lines = [];
        double worst = 0;
        foreach (System.Text.Json.JsonElement window in reference.GetProperty("windows").EnumerateArray())
        {
            int channel = window.GetProperty("channel").GetInt32();
            double from = window.GetProperty("from").GetDouble();
            double to = window.GetProperty("to").GetDouble();
            double compileLevel = window.GetProperty("level").GetDouble();
            double level = MultiSourceFilmMedia.ChannelLevel(film.Path!, channel, from, to);
            worst = Math.Max(worst, Math.Abs(level - compileLevel));
            lines.Add($"c{channel} [{from:0.00},{to:0.00}] compile {compileLevel:0.0} film {level:0.0}");
        }

        worst.Should().BeLessThan(MultiSourceChannelLimitDb, string.Join("; ", lines));
    }
}
