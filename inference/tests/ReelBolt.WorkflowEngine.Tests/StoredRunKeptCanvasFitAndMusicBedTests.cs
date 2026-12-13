using System;
using System.Collections.Generic;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.Timeline;
using ReelBolt.WorkflowEngine.Services.Video.Timeline.Anchors;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

public class StoredRunKeptCanvasFitAndMusicBedTests
{
    private static readonly Guid SourceFile = Guid.Parse("5a0d2e55-0000-4000-8000-000000000001");
    private static readonly Guid BedFile = Guid.Parse("5a0d2e55-0000-4000-8000-000000000002");

    private static FootageAnchors Anchors() => new(ReelCompileFixture.ShotsArtifact(5, 5) with
    {
        Sources = [new VideoAnalysisSourceInfo(0, "k", new VideoAnalysisMedia(20, 30, 1, 1920, 1080, "h264", "aac"), ProjectFileId: SourceFile)]
    });

    private static AnchorCanvasFit Fit() => new(
        720, 1280, 24, 1, 44100, "blur", true,
        new Dictionary<int, AnchorSourceFit> { [0] = new AnchorSourceFit(1920, 1080, 720, 1280, true, 0.5, 0.5, false) });

    private static AnchorMusicBed Bed(Guid? file, double? duration) =>
        new("bed", -18, -26, 0.3, 1, 1, 12, false, 0, [], false, file, duration);

    [Fact]
    public void A_stored_run_starts_its_refold_on_the_canvas_the_compile_fitted()
    {
        FootageAnchors stored = Anchors();

        FootageAnchorsPart.ApplyKept(stored, null, canvasFit: Fit());

        stored.CanvasFit.Should().BeEquivalentTo(Fit());
        stored.Settings.Width.Should().Be(720);
        stored.Settings.Height.Should().Be(1280);
        stored.Settings.Rate.Should().Be(new Rational(24, 1));
        stored.Settings.SampleRate.Should().Be(44100);
    }

    [Fact]
    public void A_stored_run_without_a_kept_canvas_fit_leaves_the_anchors_without_one()
    {
        FootageAnchors stored = Anchors();

        FootageAnchorsPart.ApplyKept(stored, null);

        stored.CanvasFit.Should().BeNull();
    }

    [Fact]
    public void A_stored_run_rebuilds_the_music_beds_project_file_and_length_the_compile_mixed()
    {
        FootageAnchors stored = Anchors();

        FootageAnchorsPart.ApplyKept(stored, null, sound: new AnchorSoundMix([], Bed(BedFile, 31.5)));

        AnchorAsset? bed = stored.Asset("bed");
        bed.Should().NotBeNull("the fold lays the bed from the file the compile mixed");
        bed!.Ref.Should().Be(new AssetRef(AssetRefKind.ProjectFile, BedFile));
        bed.DurationSec.Should().Be(31.5);
    }

    [Fact]
    public void A_stored_run_whose_bed_names_no_file_registers_no_bed_asset()
    {
        FootageAnchors stored = Anchors();

        FootageAnchorsPart.ApplyKept(stored, null, sound: new AnchorSoundMix([], Bed(null, null)));

        stored.Asset("bed").Should().BeNull();
    }
}
