#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using ReelBolt.Inference.Api.Controllers;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Auth;
using ReelBolt.Inference.Api.Services.Editing;
using ReelBolt.Shared.Auth;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.IntegrationEvents;
using ReelBolt.Shared.Tenancy;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>The published snapping catalogue: namespaced ids, source→output through the cut, filters, and honest states.</summary>
public class TimelineAnchorCatalogueTests
{
    [Fact]
    public async Task Each_analysed_kind_becomes_namespaced_anchors_and_a_marker_comes_from_the_document()
    {
        using Harness h = await Harness.CreateAsync();
        h.SeedEvents();
        h.SeedShots((10, 12), (12, 15));
        h.SeedSilence((0.5, 1.2));
        h.SeedBeats(beatsPerBar: 4, firstDownbeat: 0, beatTimes: [1, 2, 3, 4]);
        h.SeedTranscript(("Hello", 0.1, 0.5), ("world.", 2.0, 2.5));
        await h.Db.SaveChangesAsync();

        EditTimeline document = h.Document(
            [h.Clip(recordIn: 0, recordOut: 900, sourceIn: 0)],
            [new Marker(Guid.NewGuid(), 150, "Chapter one", null, null, null)]);

        TimelineAnchorsResponse response = await TimelineAnchorCatalogue.ForTimelineAsync(
            h.Db, h.ProjectId, document, new TimelineAnchorQuery(), default);

        response.Anchors.Select(a => a.Id).Should().Contain(new[]
        {
            h.Id("event", "e1"), h.Id("shot", "s1"), h.Id("shot", "s2"), h.Id("silence", "g1"),
            h.Id("beat", "1"), h.Id("beat", "2"), h.Id("beat", "3"), h.Id("beat", "4"),
            h.Id("downbeat", "1"), h.Id("word", "w1"), h.Id("word", "w2")
        });
        response.Anchors.Should().NotContain(a => a.Kind == TimelineAnchorKinds.Speech);
        h.Report(response, h.MediaRef).Kinds["speech"].State.Should().Be(TimelineAnchorStates.NotAnalysed);
        h.Report(response, h.MediaRef).Kinds["speech"].Hint.Should().Contain("artifact");
        string markerId = response.Anchors.Single(a => a.Kind == TimelineAnchorKinds.Marker).Id;
        markerId.Should().StartWith("marker:");
        response.Anchors.Single(a => a.Id == h.Id("event", "e1")).Label.Should().NotBeNullOrWhiteSpace();
        h.Key.Should().HaveLength(16);
        h.Report(response, h.MediaRef).Kinds["event"].State.Should().Be(TimelineAnchorStates.Ready);
        h.Report(response, h.MediaRef).Kinds["shot"].State.Should().Be(TimelineAnchorStates.Ready);
    }

    [Fact]
    public async Task A_kind_nobody_ran_is_not_analysed_with_what_to_do_and_a_ready_empty_kind_is_empty()
    {
        using Harness h = await Harness.CreateAsync();
        h.SeedShots();
        await h.Db.SaveChangesAsync();

        TimelineAnchorsResponse response = await TimelineAnchorCatalogue.ForTimelineAsync(
            h.Db, h.ProjectId, h.Document(h.Clip(recordIn: 0, recordOut: 900, sourceIn: 0)),
            new TimelineAnchorQuery(), default);

        response.Anchors.Should().NotContain(a => a.Kind == TimelineAnchorKinds.Shot, "nobody found a shot");
        TimelineAnchorKindState shots = h.Report(response, h.MediaRef).Kinds["shot"];
        shots.State.Should().Be(TimelineAnchorStates.Ready);
        TimelineAnchorKindState events = h.Report(response, h.MediaRef).Kinds["event"];
        events.State.Should().Be(TimelineAnchorStates.NotAnalysed);
        events.Hint.Should().Contain("/analysis");
        h.Report(response, h.MediaRef).Kinds["gap"].State.Should().Be(TimelineAnchorStates.NotAnalysed);
        h.Report(response, h.MediaRef).Kinds["section"].State.Should().Be(TimelineAnchorStates.NotAnalysed);
    }

    [Fact]
    public async Task An_older_events_version_is_withheld_and_a_degraded_current_one_is_marked_but_served()
    {
        using Harness h = await Harness.CreateAsync();
        h.SeedEvents(version: "an-older-detector");
        await h.Db.SaveChangesAsync();

        TimelineAnchorsResponse old = await TimelineAnchorCatalogue.ForTimelineAsync(
            h.Db, h.ProjectId, h.Document(h.Clip(recordIn: 0, recordOut: 900, sourceIn: 0)), new TimelineAnchorQuery(), default);
        old.Anchors.Should().NotContain(a => a.Kind == TimelineAnchorKinds.Event);
        h.Report(old, h.MediaRef).Kinds["event"].State.Should().Be(TimelineAnchorStates.Degraded);

        using Harness degraded = await Harness.CreateAsync();
        degraded.SeedEvents(degraded: true);
        await degraded.Db.SaveChangesAsync();
        TimelineAnchorsResponse partial = await TimelineAnchorCatalogue.ForTimelineAsync(
            degraded.Db, degraded.ProjectId,
            degraded.Document(degraded.Clip(recordIn: 0, recordOut: 900, sourceIn: 0)), new TimelineAnchorQuery(), default);
        partial.Anchors.Should().ContainSingle(a => a.Kind == TimelineAnchorKinds.Event).Which.Degraded.Should().BeTrue();
        degraded.Report(partial, degraded.MediaRef).Kinds["event"].State.Should().Be(TimelineAnchorStates.Degraded);
    }

    [Fact]
    public async Task A_trimmed_clip_maps_the_source_window_through_the_cut()
    {
        using Harness h = await Harness.CreateAsync();
        h.SeedShots((12, 14));
        await h.Db.SaveChangesAsync();

        EditTimeline document = h.Document(h.Clip(recordIn: 0, recordOut: 150, sourceIn: 300));
        TimelineAnchorsResponse response = await TimelineAnchorCatalogue.ForTimelineAsync(
            h.Db, h.ProjectId, document, new TimelineAnchorQuery(), default);

        TimelineAnchor shot = response.Anchors.Single(a => a.Id == h.Id("shot", "s1"));
        shot.Source.StartSec.Should().Be(12);
        shot.Output.Should().NotBeNull();
        shot.Output!.StartSec.Should().BeApproximately(2, 1e-6);
        shot.Output.EndSec.Should().BeApproximately(4, 1e-6);
        shot.Placements.Should().HaveCount(1);
    }

    [Fact]
    public async Task Playback_rate_and_reverse_change_the_mapping()
    {
        using Harness h = await Harness.CreateAsync();
        h.SeedShots((2, 4));
        await h.Db.SaveChangesAsync();

        EditTimeline fast = h.Document(h.Clip(recordIn: 0, recordOut: 120, sourceIn: 0, rate: 2));
        TimelineAnchor doubled = (await TimelineAnchorCatalogue.ForTimelineAsync(
            h.Db, h.ProjectId, fast, new TimelineAnchorQuery(), default)).Anchors.Single(a => a.Id == h.Id("shot", "s1"));
        doubled.Output!.StartSec.Should().BeApproximately(1, 1e-6);
        doubled.Output.EndSec.Should().BeApproximately(2, 1e-6);

        EditTimeline backward = h.Document(h.Clip(recordIn: 0, recordOut: 120, sourceIn: 0, reverse: true));
        TimelineAnchor reversed = (await TimelineAnchorCatalogue.ForTimelineAsync(
            h.Db, h.ProjectId, backward, new TimelineAnchorQuery(), default)).Anchors.Single(a => a.Id == h.Id("shot", "s1"));
        reversed.Output!.StartSec.Should().BeApproximately(0, 1e-6);
        reversed.Output.EndSec.Should().BeApproximately(2, 1e-6);
    }

    [Fact]
    public async Task Every_enabled_clip_playing_the_source_contributes_a_placement_and_a_cut_away_anchor_is_unplaced()
    {
        using Harness h = await Harness.CreateAsync();
        h.SeedShots((2, 3), (100, 101));
        await h.Db.SaveChangesAsync();

        EditTimeline document = h.Document(
            h.Clip(recordIn: 0, recordOut: 150, sourceIn: 0),
            h.Clip(recordIn: 300, recordOut: 450, sourceIn: 0));
        TimelineAnchorsResponse response = await TimelineAnchorCatalogue.ForTimelineAsync(
            h.Db, h.ProjectId, document, new TimelineAnchorQuery(), default);

        TimelineAnchor played = response.Anchors.Single(a => a.Id == h.Id("shot", "s1"));
        played.Placements.Should().HaveCount(2);
        played.Output.Should().Be(played.Placements![0]);

        TimelineAnchor cutAway = response.Anchors.Single(a => a.Id == h.Id("shot", "s2"));
        cutAway.Output.Should().BeNull("no clip plays 100 s of the source");
        cutAway.Placements.Should().BeEmpty();
    }

    [Fact]
    public async Task A_disabled_clip_contributes_no_placement()
    {
        using Harness h = await Harness.CreateAsync();
        h.SeedShots((2, 3));
        await h.Db.SaveChangesAsync();

        EditTimeline document = h.Document(h.Clip(recordIn: 0, recordOut: 150, sourceIn: 0, enabled: false));
        TimelineAnchor shot = (await TimelineAnchorCatalogue.ForTimelineAsync(
            h.Db, h.ProjectId, document, new TimelineAnchorQuery(), default)).Anchors.Single(a => a.Id == h.Id("shot", "s1"));
        shot.Output.Should().BeNull();
    }

    [Fact]
    public async Task Kind_confidence_label_and_source_or_output_window_all_filter()
    {
        using Harness h = await Harness.CreateAsync();
        h.SeedEvents(events: [("appear", 1, 1, 0.9), ("appear", 20, 20, 0.2)]);
        h.SeedShots((10, 12));
        await h.Db.SaveChangesAsync();
        EditTimeline document = h.Document(h.Clip(recordIn: 0, recordOut: 900, sourceIn: 0));

        async Task<List<TimelineAnchor>> Query(TimelineAnchorQuery q) =>
            (await TimelineAnchorCatalogue.ForTimelineAsync(h.Db, h.ProjectId, document, q, default)).Anchors.ToList();

        (await Query(new TimelineAnchorQuery(Kinds: [TimelineAnchorKinds.Shot]))).Should().OnlyContain(a => a.Kind == "shot");
        (await Query(new TimelineAnchorQuery(MinConfidence: 0.5))).Should().OnlyContain(a => a.Kind != TimelineAnchorKinds.Event || a.Confidence >= 0.5);
        (await Query(new TimelineAnchorQuery(Q: "shot 1"))).Should().ContainSingle(a => a.Id == h.Id("shot", "s1"));
        (await Query(new TimelineAnchorQuery(FromSec: 10, ToSec: 12, Clock: TimelineAnchorQuery.SourceClock)))
            .Should().Contain(a => a.Id == h.Id("shot", "s1"));
        (await Query(new TimelineAnchorQuery(FromSec: 5, ToSec: 6, Clock: TimelineAnchorQuery.OutputClock)))
            .Should().BeEmpty("nothing plays in the first six seconds of the output");
        (await Query(new TimelineAnchorQuery(FromSec: 10, ToSec: 12, Clock: TimelineAnchorQuery.OutputClock)))
            .Should().Contain(a => a.Id == h.Id("shot", "s1"));
    }

    [Fact]
    public async Task Pagination_is_stable_and_each_page_is_disjoint()
    {
        using Harness h = await Harness.CreateAsync();
        h.SeedShots((0, 1), (2, 3), (4, 5), (6, 7), (8, 9));
        await h.Db.SaveChangesAsync();
        EditTimeline document = h.Document(h.Clip(recordIn: 0, recordOut: 900, sourceIn: 0));

        List<string> seen = [];
        string? cursor = null;
        int pages = 0;
        do
        {
            TimelineAnchorsResponse page = await TimelineAnchorCatalogue.ForTimelineAsync(
                h.Db, h.ProjectId, document, new TimelineAnchorQuery(Cursor: cursor, Limit: 2), default);
            seen.AddRange(page.Anchors.Select(a => a.Id));
            cursor = page.NextCursor;
            pages++;
        } while (cursor is not null && pages < 10);

        pages.Should().Be(3);
        seen.Should().BeEquivalentTo(new[] { h.Id("shot", "s1"), h.Id("shot", "s2"), h.Id("shot", "s3"), h.Id("shot", "s4"), h.Id("shot", "s5") });
        seen.Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task A_foreign_project_is_absent_and_no_answer_carries_a_storage_key()
    {
        using Harness h = await Harness.CreateAsync();
        h.SeedShots((1, 2));
        await h.Db.SaveChangesAsync();
        h.Db.EditTimelines.Add(new EditTimelineEntity
        {
            Id = h.TimelineId,
            ProjectId = h.ProjectId,
            Name = "T",
            DocumentJson = JsonSerializer.Serialize(h.Document(h.Clip(recordIn: 0, recordOut: 900, sourceIn: 0)), EditTimelineJson.Options)
        });
        await h.Db.SaveChangesAsync();

        EditTimelineAnchorsController stranger = h.Controller(Guid.NewGuid());
        (await stranger.Timeline(h.ProjectId, h.TimelineId, null, null, null, null, null, null, null, null, default))
            .Should().BeOfType<NotFoundResult>();
        (await stranger.Media(h.ProjectId, h.MediaRef, null, null, null, null, null, null, null, null, default))
            .Should().BeOfType<NotFoundResult>();

        OkObjectResult ok = (await h.Controller().Timeline(h.ProjectId, h.TimelineId,
            null, null, null, null, null, null, null, null, default)).Should().BeOfType<OkObjectResult>().Subject;
        string json = JsonSerializer.Serialize(ok.Value, MediaAnalysisJson.Options);
        json.Should().NotContain(h.File.StorageKey);
        json.Should().NotContain(h.File.StorageBucket);
        json.Should().NotContain("storageKey");
    }

    [Fact]
    public async Task A_quarantined_or_held_source_yields_no_anchors_on_either_route()
    {
        using Harness quarantined = await Harness.CreateAsync();
        quarantined.File.CsamStatus = CsamScanStatus.Quarantined;
        quarantined.SeedShots((1, 2));
        await quarantined.Db.SaveChangesAsync();

        TimelineAnchorsResponse timeline = await TimelineAnchorCatalogue.ForTimelineAsync(
            quarantined.Db, quarantined.ProjectId,
            quarantined.Document(quarantined.Clip(recordIn: 0, recordOut: 900, sourceIn: 0)), new TimelineAnchorQuery(), default);
        timeline.Anchors.Should().BeEmpty();
        (await quarantined.Controller().Media(quarantined.ProjectId, quarantined.MediaRef,
            null, null, null, null, null, null, null, null, default)).Should().BeOfType<NotFoundResult>();

        using Harness held = await Harness.CreateAsync();
        held.Project.CsamOutputHoldAt = DateTime.UtcNow;
        held.File.OutputProducedAt = DateTime.UtcNow.AddDays(-1);
        held.File.UploadedAt = DateTime.UtcNow.AddDays(-1);
        held.SeedShots((1, 2));
        await held.Db.SaveChangesAsync();

        TimelineAnchorsResponse heldTimeline = await TimelineAnchorCatalogue.ForTimelineAsync(
            held.Db, held.ProjectId,
            held.Document(held.Clip(recordIn: 0, recordOut: 900, sourceIn: 0)), new TimelineAnchorQuery(), default);
        heldTimeline.Anchors.Should().BeEmpty();
        ObjectResult unavailable = (await held.Controller().Media(held.ProjectId, held.MediaRef,
            null, null, null, null, null, null, null, null, default)).Should().BeOfType<ObjectResult>().Subject;
        unavailable.StatusCode.Should().Be(404);
    }

    [Fact]
    public async Task The_media_route_is_source_only()
    {
        using Harness h = await Harness.CreateAsync();
        h.SeedShots((1, 2));
        await h.Db.SaveChangesAsync();

        OkObjectResult ok = (await h.Controller().Media(h.ProjectId, h.MediaRef,
            null, null, null, null, null, null, null, null, default)).Should().BeOfType<OkObjectResult>().Subject;
        TimelineAnchorsResponse response = (TimelineAnchorsResponse)ok.Value!;
        response.Anchors.Should().OnlyContain(a => a.Id == h.Id("shot", "s1"));
        response.Anchors.Single().Output.Should().BeNull();
        response.Media.Single().Kinds["marker"].State.Should().Be(TimelineAnchorStates.NotAnalysed);
    }

    [Fact]
    public async Task Adding_a_second_media_does_not_change_the_first_medias_anchor_ids()
    {
        using Harness h = await Harness.CreateAsync();
        h.SeedShots((1, 2));
        await h.Db.SaveChangesAsync();

        EditTimeline one = h.Document(h.Clip(recordIn: 0, recordOut: 900, sourceIn: 0));
        string[] before = (await TimelineAnchorCatalogue.ForTimelineAsync(h.Db, h.ProjectId, one, new TimelineAnchorQuery(), default))
            .Anchors.Where(a => a.Source.MediaRef == h.MediaRef).Select(a => a.Id).ToArray();
        before.Should().ContainSingle().Which.Should().Be(h.Id("shot", "s1"));

        ProjectFile second = h.AddFile();
        await h.Db.SaveChangesAsync();
        string secondDigest = Guid.NewGuid().ToString("N");
        string secondKey = h.KeyOf(secondDigest);
        h.SeedShotsFor(second, secondDigest, (5, 6));
        await h.Db.SaveChangesAsync();

        EditTimeline two = h.Document(
            h.Clip(recordIn: 0, recordOut: 900, sourceIn: 0),
            h.ClipFor(second, recordIn: 1200, recordOut: 1400, sourceIn: 0));
        TimelineAnchorsResponse after = await TimelineAnchorCatalogue.ForTimelineAsync(
            h.Db, h.ProjectId, two, new TimelineAnchorQuery(), default);

        after.Anchors.Where(a => a.Source.MediaRef == h.MediaRef).Select(a => a.Id).ToArray()
            .Should().BeEquivalentTo(before);
        after.Anchors.Should().Contain(a => a.Id == $"shot:{secondKey}:s1");
    }

    [Fact]
    public async Task An_unknown_kind_clock_limit_or_cursor_is_a_bad_request()
    {
        using Harness h = await Harness.CreateAsync();
        h.Db.EditTimelines.Add(new EditTimelineEntity
        {
            Id = h.TimelineId,
            ProjectId = h.ProjectId,
            Name = "T",
            DocumentJson = JsonSerializer.Serialize(h.Document(h.Clip(recordIn: 0, recordOut: 900, sourceIn: 0)), EditTimelineJson.Options)
        });
        await h.Db.SaveChangesAsync();

        EditTimelineAnchorsController controller = h.Controller();
        (await controller.Timeline(h.ProjectId, h.TimelineId, ["scenes"], null, null, null, null, null, null, null, default))
            .Should().BeOfType<BadRequestObjectResult>();
        (await controller.Timeline(h.ProjectId, h.TimelineId, ["renderEvent"], null, null, null, null, null, null, null, default))
            .Should().BeOfType<BadRequestObjectResult>();
        (await controller.Timeline(h.ProjectId, h.TimelineId, null, null, null, "wall", null, null, null, null, default))
            .Should().BeOfType<BadRequestObjectResult>();
        (await controller.Timeline(h.ProjectId, h.TimelineId, null, null, null, null, null, null, null, 0, default))
            .Should().BeOfType<BadRequestObjectResult>();
        (await controller.Timeline(h.ProjectId, h.TimelineId, null, null, null, null, null, null, "nope", null, default))
            .Should().BeOfType<BadRequestObjectResult>();
    }

    [Fact]
    public async Task Media_played_inside_a_compound_clip_gets_an_output_window()
    {
        using Harness h = await Harness.CreateAsync();
        h.SeedShots((2, 3));
        await h.Db.SaveChangesAsync();

        Guid sequenceId = Guid.NewGuid();
        MediaClip inner = h.Clip(recordIn: 0, recordOut: 150, sourceIn: 0);
        EditSequence sequence = new(sequenceId, "Inner",
            [new Track(Guid.NewGuid(), TrackKind.Video, "inner", null, 60, false, true, false, false, null, [inner])]);
        CompoundClip compound = new(Guid.NewGuid(), "Compound", RecordIn: 300, RecordOut: 450, SequenceId: sequenceId);

        TimelineAnchorsResponse response = await TimelineAnchorCatalogue.ForTimelineAsync(
            h.Db, h.ProjectId,
            h.DocumentWith([new Track(Guid.NewGuid(), TrackKind.Video, "V1", null, 60, false, true, false, false, null, [compound])], [sequence]),
            new TimelineAnchorQuery(), default);

        TimelineAnchor shot = response.Anchors.Single(a => a.Id == h.Id("shot", "s1"));
        shot.Output.Should().NotBeNull("the compound plays the source from 10 s of the output");
        shot.Output!.StartSec.Should().BeApproximately(12, 1e-6);
        shot.Output.EndSec.Should().BeApproximately(13, 1e-6);
        response.Media.Should().Contain(m => m.MediaRef == h.MediaRef);
    }

    [Fact]
    public async Task Media_played_inside_a_multicam_clip_gets_a_window_per_angle_run()
    {
        using Harness h = await Harness.CreateAsync();
        h.SeedShots((2, 3));
        ProjectFile second = h.AddFile();
        await h.Db.SaveChangesAsync();
        string secondDigest = Guid.NewGuid().ToString("N");
        h.SeedShotsFor(second, secondDigest, (5, 6));
        await h.Db.SaveChangesAsync();

        Guid angleA = Guid.NewGuid();
        Guid angleB = Guid.NewGuid();
        MulticamClip multicam = new(
            Guid.NewGuid(), "Multicam", 0, 300,
            [
                new MulticamAngle(angleA, "A", new AssetRef(AssetRefKind.ProjectFile, ProjectFileId: h.File.Id)),
                new MulticamAngle(angleB, "B", new AssetRef(AssetRefKind.ProjectFile, ProjectFileId: second.Id))
            ],
            angleA,
            [new MulticamCut(150, angleB)]);

        TimelineAnchorsResponse response = await TimelineAnchorCatalogue.ForTimelineAsync(
            h.Db, h.ProjectId,
            h.DocumentWith([new Track(Guid.NewGuid(), TrackKind.Video, "V1", null, 60, false, true, false, false, null, [multicam])]),
            new TimelineAnchorQuery(), default);

        TimelineAnchor first = response.Anchors.Single(a => a.Id == h.Id("shot", "s1"));
        first.Output.Should().NotBeNull("the first angle plays from the start of the output");
        first.Output!.StartSec.Should().BeApproximately(2, 1e-6);
        first.Output.EndSec.Should().BeApproximately(3, 1e-6);

        TimelineAnchor secondAngle = response.Anchors.Single(a => a.Id == $"shot:{h.KeyOf(secondDigest)}:s1");
        secondAngle.Output.Should().NotBeNull("the second angle plays after the cut");
        secondAngle.Output!.StartSec.Should().BeApproximately(5, 1e-6);
        secondAngle.Output.EndSec.Should().BeApproximately(6, 1e-6);
    }

    [Fact]
    public async Task Kind_states_use_the_engine_wire_words_and_a_running_row_is_working()
    {
        using Harness h = await Harness.CreateAsync();
        h.SeedShots((1, 2));
        h.SeedRequest(MediaAnalysisKinds.Beats, MediaAnalysisStates.Running);
        await h.Db.SaveChangesAsync();

        TimelineAnchorsResponse response = await TimelineAnchorCatalogue.ForTimelineAsync(
            h.Db, h.ProjectId, h.Document(h.Clip(recordIn: 0, recordOut: 900, sourceIn: 0)),
            new TimelineAnchorQuery(), default);

        string[] wire =
        [
            "notAnalysed", "degraded", "ready", "working", "failed", "refused", "forbidden", "notFound", "unavailable"
        ];
        IReadOnlyDictionary<string, TimelineAnchorKindState> kinds = h.Report(response, h.MediaRef).Kinds;
        kinds.Values.Select(k => k.State).Should().OnlyContain(state => wire.Contains(state));
        kinds["beat"].State.Should().Be(TimelineAnchorStates.Working);
        kinds["downbeat"].State.Should().Be(TimelineAnchorStates.Working);
        kinds["event"].State.Should().Be(TimelineAnchorStates.NotAnalysed);
        TimelineAnchorStates.NotAnalysed.Should().Be("notAnalysed");
        TimelineAnchorStates.Working.Should().Be("working");
    }

    [Fact]
    public async Task An_unplaced_anchor_writes_output_null()
    {
        using Harness h = await Harness.CreateAsync();
        h.SeedShots((100, 101));
        await h.Db.SaveChangesAsync();

        TimelineAnchor shot = (await TimelineAnchorCatalogue.ForTimelineAsync(
            h.Db, h.ProjectId, h.Document(h.Clip(recordIn: 0, recordOut: 150, sourceIn: 0)),
            new TimelineAnchorQuery(), default)).Anchors.Single(a => a.Id == h.Id("shot", "s1"));

        shot.Output.Should().BeNull();
        string json = JsonSerializer.Serialize(shot, MediaAnalysisJson.Options);
        json.Should().Contain("\"output\":null");
    }

    [Fact]
    public async Task The_media_key_ignores_a_result_from_another_organization()
    {
        using Harness h = await Harness.CreateAsync();
        Guid ownResult = Guid.NewGuid();
        h.Db.MediaAnalysisResults.Add(new MediaAnalysisResult
        {
            Id = ownResult,
            OrganizationId = h.Project.OrganizationId,
            Digest = "short",
            Kind = MediaAnalysisKinds.Shots,
            Language = string.Empty,
            ResultJson = JsonSerializer.Serialize(new AnalysisShotsResult([new AnalysisRange(1, 2)], false), MediaAnalysisJson.Options),
            SummaryJson = "{}",
            CreatedAt = DateTime.UtcNow
        });
        h.Db.MediaAnalysisRequests.Add(new MediaAnalysisRequest
        {
            Id = Guid.NewGuid(),
            RequestId = Guid.NewGuid(),
            ProjectId = h.ProjectId,
            OrganizationId = h.Project.OrganizationId,
            MediaRef = h.MediaRef,
            Kind = MediaAnalysisKinds.Shots,
            Language = string.Empty,
            State = MediaAnalysisStates.Ready,
            ResultId = ownResult,
            CreatedAt = DateTime.UtcNow.AddMinutes(-1),
            UpdatedAt = DateTime.UtcNow.AddMinutes(-1)
        });

        Guid foreignResult = Guid.NewGuid();
        h.Db.MediaAnalysisResults.Add(new MediaAnalysisResult
        {
            Id = foreignResult,
            OrganizationId = Guid.NewGuid(),
            Digest = new string('f', 64),
            Kind = MediaAnalysisKinds.Motion,
            Language = string.Empty,
            ResultJson = "{}",
            SummaryJson = "{}",
            CreatedAt = DateTime.UtcNow
        });
        h.Db.MediaAnalysisRequests.Add(new MediaAnalysisRequest
        {
            Id = Guid.NewGuid(),
            RequestId = Guid.NewGuid(),
            ProjectId = h.ProjectId,
            OrganizationId = h.Project.OrganizationId,
            MediaRef = h.MediaRef,
            Kind = MediaAnalysisKinds.Motion,
            Language = string.Empty,
            State = MediaAnalysisStates.Ready,
            ResultId = foreignResult,
            CreatedAt = DateTime.UtcNow.AddMinutes(-1),
            UpdatedAt = DateTime.UtcNow.AddMinutes(-1)
        });
        await h.Db.SaveChangesAsync();

        TimelineAnchorsResponse response = await TimelineAnchorCatalogue.ForTimelineAsync(
            h.Db, h.ProjectId, h.Document(h.Clip(recordIn: 0, recordOut: 150, sourceIn: 0)),
            new TimelineAnchorQuery(), default);

        string expected = Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(h.MediaRef)))
            [..TimelineAnchorCatalogue.MediaKeyHexLength].ToLowerInvariant();
        response.Anchors.Single(a => a.Kind == TimelineAnchorKinds.Shot).Id
            .Should().Be($"shot:{expected}:s1", "the foreign digest must not name the media");
    }

    [Fact]
    public async Task The_media_report_is_capped_per_request()
    {
        using Harness h = await Harness.CreateAsync();
        List<MediaClip> clips = [];
        List<(ProjectFile File, string Digest)> files = [];
        int count = TimelineAnchorCatalogue.MaxMediaPerRequest + 1;
        for (int i = 0; i < count; i++)
        {
            ProjectFile file = i == 0 ? h.File : h.AddFile();
            string digest = Guid.NewGuid().ToString("N");
            h.SeedShotsFor(file, digest, (1, 2));
            files.Add((file, digest));
            clips.Add(h.ClipFor(file, recordIn: i * 300, recordOut: i * 300 + 150, sourceIn: 0));
        }

        await h.Db.SaveChangesAsync();

        TimelineAnchorsResponse response = await TimelineAnchorCatalogue.ForTimelineAsync(
            h.Db, h.ProjectId, h.Document([.. clips]), new TimelineAnchorQuery(), default);

        response.Media.Should().HaveCount(TimelineAnchorCatalogue.MaxMediaPerRequest);
        (ProjectFile Dropped, string DroppedDigest) = files[^1];
        response.Media.Should().NotContain(m => m.MediaRef == $"file:{Dropped.Id}");
        response.Anchors.Should().NotContain(a => a.Id == $"shot:{h.KeyOf(DroppedDigest)}:s1");
        response.Anchors.Should().Contain(a => a.Id == $"shot:{h.KeyOf(files[0].Digest)}:s1");
    }

    private sealed class Harness : IDisposable
    {
        public required InferenceApiDbContext Db { get; init; }
        public required Project Project { get; init; }
        public required ProjectFile File { get; init; }
        public Guid ProjectId => Project.Id;
        public Guid OwnerId => Project.OwnerId;
        public string MediaRef => $"file:{File.Id}";
        public string Digest { get; } = Guid.NewGuid().ToString("N");
        public string Key => KeyOf(Digest);
        public string KeyOf(string digest) => digest[..TimelineAnchorCatalogue.MediaKeyHexLength];
        public string Id(string kind, string localId) => $"{kind}:{Key}:{localId}";
        public Guid TimelineId { get; } = Guid.NewGuid();

        public static async Task<Harness> CreateAsync()
        {
            DbContextOptions<InferenceApiDbContext> options = new DbContextOptionsBuilder<InferenceApiDbContext>()
                .UseInMemoryDatabase($"anchors-{Guid.NewGuid()}")
                .Options;
            InferenceApiDbContext db = new(options);
            Guid ownerId = Guid.NewGuid();
            Project project = new()
            {
                Id = Guid.NewGuid(),
                Name = "P",
                OwnerId = ownerId,
                OrganizationId = TestTenancy.OrgOf(ownerId),
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };
            ProjectFile file = new()
            {
                Id = Guid.NewGuid(),
                ProjectId = project.Id,
                OriginalFileName = "talk.mp4",
                MimeType = "video/mp4",
                StorageKey = $"projects/{project.Id}/userFiles/talk.mp4",
                StorageBucket = "bucket-secret",
                SizeBytes = 10,
                CsamStatus = CsamScanStatus.Clean
            };
            db.Projects.Add(project);
            db.ProjectFiles.Add(file);
            await db.SaveChangesAsync();
            return new Harness { Db = db, Project = project, File = file };
        }

        public MediaClip Clip(
            long recordIn, long recordOut, long sourceIn,
            double rate = 1, bool reverse = false, bool enabled = true, bool trackEnabled = true)
        {
            MediaClip clip = new(
                Guid.NewGuid(), "clip", recordIn, recordOut,
                new AssetRef(AssetRefKind.ProjectFile, ProjectFileId: File.Id),
                sourceIn, rate, enabled, Reverse: reverse);
            return clip;
        }

        public MediaClip ClipFor(ProjectFile file, long recordIn, long recordOut, long sourceIn) => new(
            Guid.NewGuid(), "clip", recordIn, recordOut,
            new AssetRef(AssetRefKind.ProjectFile, ProjectFileId: file.Id), sourceIn);

        public EditTimeline Document(params MediaClip[] clips) => Document(clips, []);

        public EditTimeline DocumentWith(IReadOnlyList<Track> tracks, IReadOnlyList<EditSequence>? sequences = null) => new(
            Guid.NewGuid(), ProjectId, "T",
            new EditTimelineSettings(1920, 1080, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0),
            tracks,
            [],
            sequences: sequences);

        public void SeedRequest(string kind, string state, DateTime? updatedAt = null) =>
            Db.MediaAnalysisRequests.Add(new MediaAnalysisRequest
            {
                Id = Guid.NewGuid(),
                RequestId = Guid.NewGuid(),
                ProjectId = ProjectId,
                OrganizationId = Project.OrganizationId,
                MediaRef = MediaRef,
                Kind = kind,
                Language = string.Empty,
                State = state,
                CreatedAt = DateTime.UtcNow.AddMinutes(-1),
                UpdatedAt = updatedAt ?? DateTime.UtcNow
            });

        public EditTimeline Document(IReadOnlyList<MediaClip> clips, IReadOnlyList<Marker> markers) => new(
            Guid.NewGuid(), ProjectId, "T",
            new EditTimelineSettings(1920, 1080, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0),
            [
                new Track(Guid.NewGuid(), TrackKind.Video, "V1", null, 60, false, true, false, false, null, clips)
            ],
            markers);

        public void SeedEvents(string version = MediaAnalysisJson.EventsVersion, bool degraded = false, (string Type, int Frame, double Time, double Confidence)[]? events = null)
        {
            List<AnalysisEvent> list = (events ?? [("appear", 30, 1, 0.9)])
                .Select((e, i) => new AnalysisEvent($"e{i + 1}", e.Type, e.Frame, e.Time, 0.5, null, e.Confidence))
                .ToList();
            string json = JsonSerializer.Serialize(
                new AnalysisEventsResult(30, 300, list, 0, false, version, degraded), MediaAnalysisJson.Options);
            string summary = JsonSerializer.Serialize(new { version, degraded, count = list.Count }, MediaAnalysisJson.Options);
            AddResult(MediaAnalysisKinds.Events, json, summary);
        }

        public void SeedShots(params (double Start, double End)[] shots) => AddResult(
            MediaAnalysisKinds.Shots,
            JsonSerializer.Serialize(new AnalysisShotsResult(
                shots.Select(s => new AnalysisRange(s.Start, s.End)).ToList(), false), MediaAnalysisJson.Options));

        public void SeedSilence(params (double Start, double End)[] ranges) => AddResult(
            MediaAnalysisKinds.Silence,
            JsonSerializer.Serialize(new AnalysisSilenceResult(
                90, ranges.Select(r => new AnalysisRange(r.Start, r.End)).ToList(), false), MediaAnalysisJson.Options));

        public void SeedBeats(int beatsPerBar, int firstDownbeat, double[] beatTimes) => AddResult(
            MediaAnalysisKinds.Beats,
            JsonSerializer.Serialize(new AnalysisBeatsResult(
                120, 0.5, 0, 0, beatsPerBar, beatTimes, firstDownbeat, 90, 90, null, null, 0.8, true, "steady", 0, 0, false),
                MediaAnalysisJson.Options));

        public void SeedTranscript(params (string Text, double Start, double End)[] words) => AddResult(
            MediaAnalysisKinds.Transcript,
            JsonSerializer.Serialize(new AnalysisTranscriptResult("en",
                words.Select(w => new AnalysisWord(w.Text, w.Start, w.End, false)).ToList(), false), MediaAnalysisJson.Options));

        public ProjectFile AddFile()
        {
            ProjectFile file = new()
            {
                Id = Guid.NewGuid(),
                ProjectId = ProjectId,
                OriginalFileName = "second.mp4",
                MimeType = "video/mp4",
                StorageKey = $"projects/{ProjectId}/userFiles/second.mp4",
                StorageBucket = "bucket-secret",
                SizeBytes = 10,
                CsamStatus = CsamScanStatus.Clean
            };
            Db.ProjectFiles.Add(file);
            return file;
        }

        public void SeedShotsFor(ProjectFile file, string digest, params (double Start, double End)[] shots) => AddResult(
            MediaAnalysisKinds.Shots,
            JsonSerializer.Serialize(new AnalysisShotsResult(
                shots.Select(x => new AnalysisRange(x.Start, x.End)).ToList(), false), MediaAnalysisJson.Options),
            mediaRef: $"file:{file.Id}", digest: digest);

        private void AddResult(string kind, string resultJson, string? summaryJson = null, string? mediaRef = null, string? digest = null)
        {
            Guid resultId = Guid.NewGuid();
            string token = mediaRef ?? MediaRef;
            Db.MediaAnalysisResults.Add(new MediaAnalysisResult
            {
                Id = resultId,
                OrganizationId = Project.OrganizationId,
                Digest = digest ?? Digest,
                Kind = kind,
                Language = string.Empty,
                ResultJson = resultJson,
                SummaryJson = summaryJson ?? "{}",
                CreatedAt = DateTime.UtcNow
            });
            Db.MediaAnalysisRequests.Add(new MediaAnalysisRequest
            {
                Id = Guid.NewGuid(),
                RequestId = Guid.NewGuid(),
                ProjectId = ProjectId,
                OrganizationId = Project.OrganizationId,
                MediaRef = token,
                Kind = kind,
                Language = string.Empty,
                State = MediaAnalysisStates.Ready,
                ResultId = resultId,
                CreatedAt = DateTime.UtcNow.AddMinutes(-1),
                UpdatedAt = DateTime.UtcNow.AddMinutes(-1)
            });
        }

        public TimelineAnchorMediaReport Report(TimelineAnchorsResponse response, string mediaRef) =>
            response.Media.Single(m => m.MediaRef == mediaRef);

        public EditTimelineAnchorsController Controller(Guid? userId = null)
        {
            Guid user = userId ?? OwnerId;
            Mock<ICurrentUser> current = new();
            current.SetupGet(u => u.UserId).Returns(user);
            current.SetupGet(u => u.IsAuthenticated).Returns(true);
            current.SetupGet(u => u.OrganizationId).Returns(TestTenancy.OrgOf(user));
            current.SetupGet(u => u.OrgRole).Returns(OrganizationRole.Member);
            return new EditTimelineAnchorsController(Db, TestTenancy.Access(Db, current.Object));
        }

        public void Dispose() => Db.Dispose();
    }
}
