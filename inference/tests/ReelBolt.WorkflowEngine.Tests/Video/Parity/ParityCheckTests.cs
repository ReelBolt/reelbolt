using System;
using System.IO;
using System.Linq;
using System.Reflection;
using AwesomeAssertions;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Services.Video.Parity;
using ReelBolt.WorkflowEngine.Services.Video.Quality;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Video.Parity;

public class ParityCheckTests
{
    private static LoudnessFacts Loud(double lufs, double tp) => new(lufs, tp, 8, [], 30, true, true);

    private static ParityCheckInput Good(Func<ParityCheckInput, ParityCheckInput>? tweak = null)
    {
        var input = new ParityCheckInput(
            "video-sound-effects",
            new CheckPicture(30, 0.99, 42, 900, 900, 30.0, 30.0, 30),
            new CheckSound(Loud(-16, -2), Loud(-16.3, -2.2), 2, [new("a", 1.0), new("b", 4.5)], [new("a", 1.02), new("b", 4.5)]),
            [],
            0,
            0,
            [],
            []);
        return tweak?.Invoke(input) ?? input;
    }

    [Fact]
    public void A_clean_edition_passes_every_check()
    {
        var v = ParityCheck.Evaluate(Good());
        v.AllWithinBounds.Should().BeTrue();
        v.Checks.Select(c => c.Name).Should().BeEquivalentTo(
            ["sampled_frames", "ssim", "psnr", "frame_count", "duration", "integrated_loudness", "true_peak", "cue_onsets", "no_parity_drops", "open_members", "cut_inside_sentence", "cut_mid_word"]);
    }

    [Theory]
    [InlineData("sampled_frames")]
    [InlineData("open_members")]
    [InlineData("ssim")]
    [InlineData("psnr")]
    [InlineData("frame_count")]
    [InlineData("duration")]
    [InlineData("integrated_loudness")]
    [InlineData("true_peak")]
    [InlineData("cue_onsets")]
    [InlineData("no_parity_drops")]
    [InlineData("cut_inside_sentence")]
    [InlineData("cut_mid_word")]
    public void Each_check_alone_fails_the_edition(string check)
    {
        var bad = check switch
        {
            "sampled_frames" => Good(i => i with { Picture = i.Picture! with { SampledFrames = 1 } }),
            "open_members" => Good(i => i with { ConfigMembersSet = ["NotAnInventoryMember"] }),
            "ssim" => Good(i => i with { Picture = i.Picture! with { MeanSsim = 0.9 } }),
            "psnr" => Good(i => i with { Picture = i.Picture! with { MeanPsnrDb = 30 } }),
            "frame_count" => Good(i => i with { Picture = i.Picture! with { RenderFrameCount = 899 } }),
            "duration" => Good(i => i with { Picture = i.Picture! with { RenderDurationSec = 30.05 } }),
            "integrated_loudness" => Good(i => i with { Sound = i.Sound! with { Render = Loud(-15, -2) } }),
            "true_peak" => Good(i => i with { Sound = i.Sound! with { Render = Loud(-16, -1) } }),
            "cue_onsets" => Good(i => i with { Sound = i.Sound! with { RenderCues = [new("a", 1.0), new("b", 4.6)] } }),
            "no_parity_drops" => Good(i => i with { NoParityDrops = ["grade"] }),
            "cut_inside_sentence" => Good(i => i with { CutInsideSentence = 1 }),
            _ => Good(i => i with { CutMidWord = 2 }),
        };
        var v = ParityCheck.Evaluate(bad);
        v.AllWithinBounds.Should().BeFalse();
        v.Checks.Where(c => !c.Passed).Select(c => c.Name).Should().Equal(check);
    }

    [Fact]
    public void Bounds_are_inclusive_where_the_rule_says_within()
    {
        var edge = Good(i => i with { Sound = new CheckSound(Loud(-16, -2), Loud(-16.5, -2.5), 1, [new("a", 1.0)], [new("a", 1.0 + 1.0 / 30)]) });
        ParityCheck.Evaluate(edge).AllWithinBounds.Should().BeTrue();
    }

    [Fact]
    public void Unmeasured_input_fails_and_says_so()
    {
        var v = ParityCheck.Evaluate(new ParityCheckInput("e", null, null, null, null, null));
        v.AllWithinBounds.Should().BeFalse();
        v.Checks.Should().OnlyContain(c => !c.Passed && c.Measured.Contains("not measured"));
    }

    [Fact]
    public void Bounds_no_corpus_data_supports_print_uncalibrated_each_under_its_own_name_with_a_basis()
    {
        var report = ParityCheck.Evaluate(Good());
        report.Checks.Where(c => !c.Calibrated).Select(c => c.Name).Should().BeEquivalentTo(["ssim", "psnr", "cue_onsets"]);
        report.Checks.Should().OnlyContain(c => !string.IsNullOrEmpty(c.Basis));
        string md = ParityCheck.ToMarkdown(report);
        md.Should().Contain("(uncalibrated)").And.Contain("Uncalibrated bounds: ssim, psnr, cue_onsets");
        md.Split('\n').Single(l => l.StartsWith("| picture | ssim")).Should().Contain("uncalibrated").And.Contain("no corpus pair measured yet");
        md.Split('\n').Single(l => l.StartsWith("| sound | integrated_loudness")).Should().NotContain("uncalibrated");
        ParityCheck.ToJson(report).Should().Contain("\"calibrated\": false").And.Contain("\"basis\"");
    }

    [Fact]
    public void A_failing_check_prints_fail_with_measured_against_bound_and_no_decision_is_made()
    {
        var report = ParityCheck.Evaluate(Good(i => i with { CutMidWord = 2 }));
        report.AllWithinBounds.Should().BeFalse();
        var line = ParityCheck.ToMarkdown(report).Split('\n').Single(l => l.StartsWith("| quality | cut_mid_word"));
        line.Should().Contain("| fail | 2 | 0 |");
    }





    [Fact]
    public void Empty_cue_lists_fail_when_the_plan_has_cues_and_pass_when_it_has_none()
    {
        ParityCheck.Evaluate(Good(i => i with { Sound = i.Sound! with { ExpectedCueCount = 2, CompileCues = [], RenderCues = [] } }))
            .Checks.Single(c => c.Name == "cue_onsets").Passed.Should().BeFalse();
        ParityCheck.Evaluate(Good(i => i with { Sound = i.Sound! with { ExpectedCueCount = 0, CompileCues = [], RenderCues = [] } }))
            .Checks.Single(c => c.Name == "cue_onsets").Passed.Should().BeTrue();
        ParityCheck.Evaluate(Good(i => i with { Sound = i.Sound! with { ExpectedCueCount = null } }))
            .Checks.Single(c => c.Name == "cue_onsets").Passed.Should().BeFalse();
        ParityCheck.Evaluate(Good(i => i with { Sound = i.Sound! with { RenderCues = [new("a", 1.0), new("zzz", 4.5)] } }))
            .Checks.Single(c => c.Name == "cue_onsets").Passed.Should().BeFalse("cues are paired by id");
    }

    [Fact]
    public void An_open_member_passes_only_as_a_declared_approximation_the_edition_accepts_by_name()
    {
        bool Passes(ParityCheckInput i) => ParityCheck.Evaluate(i).Checks.Single(c => c.Name == "open_members").Passed;
        Passes(Good(i => i with { ConfigMembersSet = ["NotAnInventoryMember"] })).Should().BeFalse("an unknown member is never carried");
        Passes(Good(i => i with { ConfigMembersSet = ["MusicGainDb", "Crf"] })).Should().BeTrue("parity and notCarried members never block");
        Passes(Good(i => i with { ConfigMembersSet = [] })).Should().BeTrue("zero open members is the normal state");
        Passes(Good(i => i with { ConfigMembersSet = null })).Should().BeFalse("an unread config is never unset");

        foreach (ParityInventoryEntry entry in VideoCompileParityInventory.Entries.Values.Where(e => e.Status == ParityStatus.Open))
        {
            Passes(Good(i => i with { ConfigMembersSet = [entry.Member] })).Should().BeFalse(entry.Member + ": an open member blocks");
            VideoCompileParityInventory.LabelOf(entry.Member).Should().NotBe(entry.Member, "an open member carries a customer-facing label");
            if (entry.Approximation is not null)
                Passes(Good(i => i with { ConfigMembersSet = [entry.Member], AcceptedApproximations = [entry.Member] })).Should().BeTrue(entry.Member + ": accepted as a declared approximation");
        }

        VideoCompileParityInventory.Entries["MediaOverlayPlan"].Status.Should().Be(ParityStatus.Parity, "a picture or video over the film is placed as the compile places it");
        VideoCompileParityInventory.Entries["OverlayBoxColor"].Status.Should().Be(ParityStatus.Parity, "a drawn graphic renders as the compile draws it");
    }

    [Fact]
    public void Config_members_set_are_read_from_the_config()
    {
        var def = System.Text.Json.JsonSerializer.Deserialize<VideoCompileStepConfig>("{}", new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!;
        VideoCompileParityInventory.MembersSet(def).Should().BeEmpty();
        VideoCompileParityInventory.MembersSet(def with { EnableInserts = true }).Should().Contain("EnableInserts");
    }





    [Fact]
    public void Every_compile_config_member_has_an_inventory_entry_and_none_is_stale()
    {
        string[] members = typeof(VideoCompileStepConfig).GetProperties(BindingFlags.Public | BindingFlags.Instance).Select(p => p.Name).ToArray();
        string[] keys = VideoCompileParityInventory.Entries.Keys.ToArray();
        members.Except(keys).Should().BeEmpty("a new VideoCompileStepConfig member must be marked parity, notCarried or open in VideoCompileParityInventory");
        keys.Except(members).Should().BeEmpty("stale inventory entries");
    }

    [Fact]
    public void Not_carried_entries_give_a_reason_and_declared_approximations_are_listed()
    {
        var e = VideoCompileParityInventory.Entries;
        e.Values.Where(x => x.Status == ParityStatus.NotCarried).Should().OnlyContain(x => x.Reason.Length > 10);
        foreach (string m in new[] { "ColorGradePlan", "EnableColorGrade", "CensorLabels", "CensorStyle" })
        {
            e[m].Status.Should().Be(ParityStatus.Parity, m);
        }
        foreach (ParityInventoryEntry entry in e.Values.Where(x => x.Approximation is not null))
            entry.Approximation.Should().MatchRegex(@"[0-9]", entry.Member + " states a measured bound");

        e.Values.Where(x => x.Approximation is not null).Should().NotBeEmpty("the fit's known differences are declared approximations");
        foreach (string member in new[] { "OutputFit", "CanvasFill" })
        {
            e[member].Status.Should().Be(ParityStatus.Parity, member);
            e[member].Approximation.Should().NotBeNullOrWhiteSpace(member).And.MatchRegex(@"[0-9]", member + " states a measured bound");
        }

        e["MuteSourceAudio"].Approximation.Should().BeNull("the muted source sound is exact");
    }
}
