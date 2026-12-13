#nullable enable
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Tests.Video.Parity;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

public partial class RunTimelinePlannerTests
{
    [X264Fact]
    public async Task Plan_to_render_different_seam_kinds_in_one_program_overlap_the_blends_and_keep_the_picture_order()
    {
        // Given four kept spans joined by a fade, a dip and a cut
        using MultiSourceFilmMedia.Work work = new();
        string source = MultiSourceFilmMedia.BlockFilm(work.File("source.mp4"), 4, 1.5);
        VideoAnalysisArtifact artifact = MultiSourceArtifact([("s0", 0.0, 1.2), ("s1", 1.5, 2.7), ("s2", 3.0, 4.2), ("s3", 4.5, 5.7)], 6);

        // When the plan is rendered with real ffmpeg
        MultiSourceFilm film = await MultiSourcePlanAndRenderAsync(
            work, artifact, MultiSourceDecision(("s0", ""), ("s1", "Fade"), ("s2", "DipToBlack"), ("s3", "Cut")),
            new Dictionary<Guid, string> { [MultiSourceFilmFile] = source },
            cfg => cfg with { PrePaddingMs = 0, PostPaddingMs = 0, TransitionPolicy = VideoTransitionPolicy.Editor });

        // Then the blends shorten the film and the blocks keep order
        MultiSourceAssertRendered(film);
        double length = MultiSourceFilmMedia.Length(film.Path!);
        length.Should().BeLessThan(4.7, "the crossfade and the dip overlap, so the film is shorter than the four spans");
        length.Should().BeGreaterThan(4.0);
        MultiSourceFilmMedia.NearestBlock(4, MultiSourceFilmMedia.FrameMean(film.Path!, 0.3)).Should().Be(0, "the film opens on the first span");
        MultiSourceFilmMedia.NearestBlock(4, MultiSourceFilmMedia.FrameMean(film.Path!, length - 0.3)).Should().Be(3, "the film closes on the last span");
    }
}
