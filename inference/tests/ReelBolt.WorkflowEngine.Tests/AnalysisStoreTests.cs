using System;
using System.Linq;
using ReelBolt.Shared.Analysis;
using ReelBolt.Shared.Data.Models;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

public class AnalysisStoreTests
{
    private static readonly string Digest = new('a', 64);
    private static readonly string Ref = "file:" + Guid.NewGuid();

    [Fact]
    public void Key_is_digest_led_so_any_token_reaches_the_same_entry()
    {
        string a = new AnalysisAddress("file:" + Guid.NewGuid(), Digest).KeyFor("shots");
        string b = new AnalysisAddress("step_result:" + Guid.NewGuid(), Digest).KeyFor("shots");
        Assert.Equal(a, b);
        Assert.Equal($"analysis/{Digest}/shots", a);
        Assert.Equal($"analysis/{Digest}/transcript.sv", new AnalysisAddress(Ref, Digest).KeyFor("Transcript", "SV"));
        Assert.Equal($"analysis/{Digest}/transcript", new AnalysisAddress(Ref, Digest).KeyFor("transcript", "detect"));
    }

    [Fact]
    public void Invalid_address_has_no_key()
    {
        Assert.False(new AnalysisAddress("nope", Digest).IsValid);
        Assert.False(new AnalysisAddress(Ref, "ABC").IsValid);
        Assert.Throws<InvalidOperationException>(() => new AnalysisAddress(Ref, "x").KeyFor("shots"));
    }

    [Fact]
    public void Alias_depends_on_bytes_only_and_resolves_when_unambiguous()
    {
        Assert.Equal("src-aaaaaaaa", new AnalysisAddress(Ref, Digest).Alias);
        Assert.Null(AnalysisAlias.ForDigest("short"));
        string other = new('b', 64);
        Assert.Equal(other, AnalysisAlias.Resolve("src-bbbbbbbb", [Digest, other]));
        Assert.Null(AnalysisAlias.Resolve("src-aaaaaaaa", [Digest, "aaaaaaaa" + new string('c', 56)]));
        Assert.Equal(64, AnalysisAlias.DigestOf([1, 2, 3]).Length);
    }

    [Fact]
    public void New_kinds_are_appended_to_the_closed_set_and_free()
    {
        Assert.Equal(["silence", "shots", "motion", "transcript", "beats", "events", "shot_look", "subtitle_track", "shot_captions"], MediaAnalysisKinds.All);
        Assert.False(MediaAnalysisKinds.IsMetered(AnalysisStoreKinds.ShotLook));
        Assert.False(MediaAnalysisKinds.IsMetered(AnalysisStoreKinds.SubtitleTrack));
        Assert.True(MediaAnalysisKinds.IsMetered(AnalysisStoreKinds.ShotCaptions));
        Assert.False(AnalysisStoreKinds.MayAutoStart(AnalysisStoreKinds.ShotCaptions));
        Assert.True(AnalysisStoreKinds.MayAutoStart(AnalysisStoreKinds.ShotLook));
        Assert.True(AnalysisStoreKinds.MayAutoStart(MediaAnalysisKinds.Shots));
        Assert.False(AnalysisStoreKinds.MayAutoStart(MediaAnalysisKinds.Transcript));
        Assert.False(AnalysisStoreKinds.MayAutoStart("bogus"));
    }

    [Fact]
    public void Plan_start_never_starts_the_metered_transcript_without_consent()
    {
        var (start, ask) = AnalysisStoreKinds.PlanStart(["shot_look", "transcript", "shot_captions", "bogus", "subtitle_track", "shot_look"], consent: false);
        Assert.Equal(["shot_look", "subtitle_track"], start);
        Assert.Equal(["transcript", "shot_captions"], ask);
        var (start2, ask2) = AnalysisStoreKinds.PlanStart(["transcript", "shots"], consent: true);
        Assert.Equal(["transcript", "shots"], start2);
        Assert.Empty(ask2);
    }

    [Fact]
    public void No_analysis_answer_carries_an_optional_plain_message()
    {
        Assert.Equal("""{"ok":false,"reason":"no_analysis","kinds":["events"],"message":"None yet."}""", NoAnalysisAnswer.Json(["events"], "None yet."));
    }

    [Fact]
    public void No_analysis_answer_names_the_source_by_its_one_alias_and_the_host_body_keeps_the_tools_message()
    {
        string digest = new('a', 64);
        Assert.Equal("""{"ok":false,"reason":"no_analysis","kinds":["beats"],"source":"src-aaaaaaaa"}""", NoAnalysisAnswer.Json(["beats"], sourceDigest: digest));
        Assert.DoesNotContain("source", NoAnalysisAnswer.Json(["beats"], sourceDigest: "not a digest"));

        Assert.True(NoAnalysisAnswer.TryParse(NoAnalysisAnswer.Json(["shot_look"], "Analyse the colours first."), out var kinds, out string? message));
        Assert.Equal("Analyse the colours first.", message);
        string body = System.Text.Json.JsonSerializer.Serialize(NoAnalysisAnswer.HostBody(kinds, message));
        Assert.Contains("Analyse the colours first. You were not charged.", body);
        Assert.Contains("\"needsConsent\":[]", body);
        Assert.Contains("\"needsConsent\":[\"shot_captions\"]", System.Text.Json.JsonSerializer.Serialize(NoAnalysisAnswer.HostBody(["shot_captions"])));
    }

    [Fact]
    public void The_review_grounding_kinds_are_all_free()
    {
        foreach (string agent in new[] { "grade", "review" })
            Assert.All(ReelBolt.Inference.Api.Controllers.EditTimelinesController.GroundingKindsFor(agent), k => Assert.True(AnalysisStoreKinds.MayAutoStart(k)));
    }

    [Fact]
    public void No_analysis_answer_round_trips_and_maps_to_host_body()
    {
        string json = NoAnalysisAnswer.Json(["shots", "shots", "bogus", "shot_captions"]);
        Assert.Equal("""{"ok":false,"reason":"no_analysis","kinds":["shots","shot_captions"],"needsConsent":["shot_captions"]}""", json);
        Assert.True(NoAnalysisAnswer.TryParse(json, out var kinds));
        Assert.Equal(["shots", "shot_captions"], kinds);
        Assert.False(NoAnalysisAnswer.TryParse("""{"ok":true}""", out _));
        Assert.False(NoAnalysisAnswer.TryParse("not json", out _));
        Assert.Contains("PROPOSAL_NEEDS_ANALYSIS", System.Text.Json.JsonSerializer.Serialize(NoAnalysisAnswer.HostBody(kinds)));
    }

    [Fact]
    public void Gate_refuses_held_output_and_content_that_may_predate_the_marker()
    {
        DateTime marker = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        Assert.False(AnalysisStoreGate.MayServe(true, null, marker));
        Assert.True(AnalysisStoreGate.MayServe(false, null, null));
        Assert.False(AnalysisStoreGate.MayServe(false, marker, marker.AddMinutes(1)));
        Assert.False(AnalysisStoreGate.MayServe(false, marker, (DateTime?)null));
        Assert.True(AnalysisStoreGate.MayServe(false, marker, marker.AddHours(1)));
    }
}
