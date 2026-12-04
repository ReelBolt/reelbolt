using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using AwesomeAssertions;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.Parity;
using ReelBolt.WorkflowEngine.Services.Video.Timeline;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Video.Parity;

public class ParityProducersTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static ShadowTimelineInputs Inputs(IReadOnlyList<ResolvedSfxCue> sfx) =>
        new(null, JsonSerializer.Deserialize<VideoCompileStepConfig>("{}", Web)!, null, null, sfx, null, null, null);

    private static ResolvedSfxCue Cue(string sfx, string anchor, double at, string path = "/tmp/w") => new(sfx, anchor, Guid.NewGuid(), "w", path, at, 0.3, 1, 0.1);

    private static readonly IReadOnlyDictionary<int, IReadOnlyList<SentenceWord>> Words = new Dictionary<int, IReadOnlyList<SentenceWord>>
    {
        [0] = [new(0, 0.5, "Hello"), new(0.55, 1.0, "there"), new(1.05, 1.6, "friend.")],
    };

    [Fact]
    public void Plan_cues_come_from_the_applied_sfx_with_stable_distinct_ids()
    {
        var plan = ParityProducers.PlanFromInputs(Inputs([Cue("x1", "e2", 1.0, "/a.wav"), Cue("x1", "e2", 2.0), Cue("x3", "s1", 2.5)]), ["EnableColorGrade"]);
        plan.PlannedCues!.Select(c => (c.Id, c.OnsetSec)).Should().Equal(("x1@e2", 1.0), ("x1@e2#2", 2.0), ("x3@s1", 2.5));
        plan.PlannedCues![0].SoundPath.Should().Be("/a.wav");
        plan.AcceptedApproximations.Should().Equal("EnableColorGrade");
        ParityProducers.PlanFromInputs(Inputs([])).PlannedCues.Should().BeEmpty("a plan with no cues is a read plan with zero cues");
    }

    [Fact]
    public void Drops_carry_the_family_that_recorded_them_and_null_when_unknown()
    {
        var a = new TimelineActionDrop("k1", TimelineDropReason.NoParity);
        var b = new TimelineActionDrop("k2", TimelineDropReason.NoParity);
        var outcome = new ShadowTimelineOutcome(0, [a, b], 1, [], [new ShadowFamilyDrop("audio", a)]);
        ParityProducers.DropsFromOutcome(outcome).Select(d => (d.Id, d.Family)).Should().Equal(("k1", "audio"), ("k2", null));
    }

    [Fact]
    public void Cut_findings_flag_a_cut_inside_a_word_and_inside_a_sentence_and_pass_clean_cuts()
    {
        ParityProducers.CutFindings([new(0, 0, 1.6)], Words).Should().BeEmpty();
        ParityProducers.CutFindings([new(0, 0.25, 1.6)], Words).Select(f => f.Kind).Should().BeEquivalentTo(["cut_inside_sentence", "cut_mid_word"]);
        var gap = ParityProducers.CutFindings([new(0, 0.52, 1.6)], Words);
        gap.Select(f => f.Kind).Should().Equal("cut_inside_sentence");
        ParityProducers.CutFindings([new(1, 0.25, 1.0)], Words).Should().BeEmpty("a source with no words has no speech to cut");

        // A kind counts as measured only when the producer had the words of every kept span's source.
        ParityProducers.CutQuality([new(0, 0.25, 1.6)], Words).Count("cut_mid_word").Should().Be(1);
        ParityProducers.CutQuality([new(0, 0, 1.6)], Words).Count("cut_mid_word").Should().Be(0);
        var none = ParityProducers.CutQuality([new(1, 0.25, 1.0)], Words);
        none.Count("cut_mid_word").Should().BeNull("no words for source 1, so nothing was measured");
        none.Count("cut_inside_sentence").Should().BeNull();
        ParityProducers.CutQuality([], Words).Count("cut_mid_word").Should().BeNull();
    }

    /// <summary>
    /// A real clip (Wikimedia c04, a person speaking) through the producer path to the report: a fake run (ShadowTimelineInputs with
    /// SFX cues, the shadow outcome) is written out by the producers, the render film's cut quality is measured from the speech runs of the clip's
    /// own audio, and one call measures both films and prints the report. It does NOT run VideoCompile or its agents: the two films are ffmpeg encodes of the real
    /// excerpt (compile = slow preset, render = veryfast), the SFX is a generated tone mixed over the real speech, and the "words" are the speech runs
    /// measured with silencedetect (no ASR in tests). Skips when the clip is not on this machine.
    /// </summary>
    [ParityRealClipFact]
    public async Task A_real_clip_goes_from_two_films_to_the_report()
    {
        string clip = ParityTestMedia.CorpusClip()!;
        string dir = Directory.CreateTempSubdirectory("parity-real-").FullName;
        try
        {
            const double Dur = 6;
            string cue = ParityTestMedia.CueWav(Path.Combine(dir, "cue.wav"));
            string input = $"-ss 5 -t {Dur} -i \"{clip}\"";
            double[] at = [1.5, 3.5];

            // Speech runs of the excerpt, measured on a cue-free copy.
            string plain = ParityTestMedia.Film(Path.Combine(dir, "plain.mp4"), input, cue, [], Dur, vf: "scale=320:180");
            var runs = ParityTestMedia.SpeechRuns(plain, Dur);
            runs.Should().NotBeEmpty("the excerpt has speech");
            File.Delete(plain);
            var words = new Dictionary<int, IReadOnlyList<SentenceWord>> { [0] = [.. runs.Select(r => new SentenceWord(r.Start, r.End, "run."))] };

            async Task ProduceAsync(string edition, IReadOnlyList<double> renderCues, ParityKeptSpan span)
            {
                ParityProducers.WritePlan(dir, edition, ParityProducers.PlanFromInputs(Inputs([Cue("x1", "e2", at[0], cue), Cue("x2", "e5", at[1], cue)])));
                ParityProducers.WriteDrops(dir, edition, ParityProducers.DropsFromOutcome(new ShadowTimelineOutcome(2, [], 1, [], [])));
                ParityTestMedia.Film(Path.Combine(dir, edition + ".compile.mp4"), input, cue, at, Dur, vf: "scale=320:180", x264: "-preset slow -crf 23");
                ParityTestMedia.Film(Path.Combine(dir, edition + ".render.mp4"), input, cue, renderCues, Dur, vf: "scale=320:180", x264: "-preset veryfast -crf 23");
                ParityProducers.WriteQuality(dir, edition, ParityProducers.CutQuality([span], words));
                File.WriteAllText(Path.Combine(dir, edition + ".config.json"), "{}");
            }

            await ProduceAsync("good", at, new ParityKeptSpan(0, runs[0].Start, runs[^1].End));
            await ProduceAsync("bad", [at[0]], new ParityKeptSpan(0, (runs[0].Start + runs[0].End) / 2, runs[^1].End));

            var all = await ParityCorpusRunner.MeasureAndReportAsync(dir, ParityCheckMeasurer.CreateDefault());
            var good = all.Single(r => r.Input.Edition == "good");
            good.Report.Checks.Where(c => !c.Passed).Should().BeEmpty(string.Join("; ", good.Report.Checks.Select(c => $"{c.Name}={c.Measured}")));
            good.Report.Checks.Where(c => !c.Calibrated).Select(c => c.Name).Should().BeEquivalentTo(["ssim", "psnr", "cue_onsets"]);

            var bad = all.Single(r => r.Input.Edition == "bad");
            bad.Report.Checks.Where(c => !c.Passed).Select(c => c.Name).Should().Contain(["cue_onsets", "cut_inside_sentence", "cut_mid_word"]);
            File.ReadAllText(Path.Combine(dir, "bad.report.md")).Should().Contain("| fail |");
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}
