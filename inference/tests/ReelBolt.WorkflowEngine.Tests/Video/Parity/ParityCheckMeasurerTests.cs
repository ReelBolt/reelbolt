using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using AwesomeAssertions;
using ReelBolt.WorkflowEngine.Services.Video.Parity;
using Xunit;
using static ReelBolt.WorkflowEngine.Tests.Video.Parity.ParityTestMedia;

namespace ReelBolt.WorkflowEngine.Tests.Video.Parity;

public class ParityCheckMeasurerTests
{
    [Fact]
    public void Parsers_read_ffmpeg_summaries_and_cap_infinite_psnr()
    {
        ParityCheckMeasurer.ParseSsim("[Parsed_ssim_3 @ 0x1] SSIM Y:0.99 (20) U:1 (30) V:1 (30) All:0.987654 (19.1)").Should().BeApproximately(0.987654, 1e-9);
        ParityCheckMeasurer.ParsePsnr("[Parsed_psnr_3 @ 0x1] PSNR y:40 u:41 v:41 average:inf min:inf max:inf").Should().Be(ParityCheckMeasurer.PsnrCapDb);
        ParityCheckMeasurer.ParsePsnr("PSNR y:30 average:35.25 min:1").Should().Be(35.25);
        ParityCheckMeasurer.ParseFrameCount("frame=   10\nframe=  150 fps=0").Should().Be(150);
        ParityCheckMeasurer.ParseSsim("nothing").Should().BeNull();
    }

    [Fact]
    public void Argv_puts_the_format_whitelist_before_each_input()
    {
        var a = ParityCheckMeasurer.CompareArgs("/x/a.mp4", "/x/b.mp4", "ssim", 5);
        a.Count(x => x == "-format_whitelist").Should().Be(2);
        a.Where((x, i) => x == "-i" && a[i - 2] == "-format_whitelist").Should().HaveCount(2);
        var p = ParityCheckMeasurer.PcmArgs("/x/a.mp4", 1, 2, "/x/o.raw");
        p.Where((x, i) => x == "-i" && p[i - 2] == "-format_whitelist").Should().HaveCount(1);
    }

    [Fact]
    public void Correlation_finds_the_template_where_it_sits_and_scores_low_without_it()
    {
        var rng = new Random(7);
        float[] template = Enumerable.Range(0, 800).Select(i => (float)Math.Sin(i * 0.3)).ToArray();
        float[] speech = Enumerable.Range(0, 8000).Select(i => (float)(0.5 * Math.Sin(i * 0.05) + 0.05 * (rng.NextDouble() - 0.5))).ToArray();
        float[] mixed = (float[])speech.Clone();
        for (int i = 0; i < template.Length; i++)
        {
            mixed[3000 + i] += template[i];
        }
        var hit = ParityCheckMeasurer.Correlate(mixed, template)!.Value;
        hit.Lag.Should().BeInRange(2995, 3005);
        hit.Correlation.Should().BeGreaterThanOrEqualTo(ParityCheckMeasurer.CueMinCorrelation);
        ParityCheckMeasurer.Correlate(speech, template)!.Value.Correlation.Should().BeLessThan(ParityCheckMeasurer.CueMinCorrelation, "speech alone is not the cue");
        ParityCheckMeasurer.Correlate(new float[10], template).Should().BeNull();
    }

    // One edition: compile and render films mixed from the same speech stand-in; the render's cues, gain and picture vary.
    private static async Task<(ParityCheckInput Input, EditionReport Report)> RunAsync(
        string dir, string edition, string cueWav, IReadOnlyList<double> renderCues, double gain = 0, string vf = "null", double dur = 3,
        IReadOnlyList<double>? planned = null, string drops = "[]", ParityQualityReport? quality = null, string config = "{}", bool measuredOnly = false)
    {
        double[] plan = (planned ?? [1.0, 2.0]).ToArray();
        Film(Path.Combine(dir, edition + ".compile.mp4"), Testsrc3s, cueWav, plan, 3, SpeechTone);
        Film(Path.Combine(dir, edition + ".render.mp4"), Testsrc3s.Replace("d=3", $"d={dur.ToString(System.Globalization.CultureInfo.InvariantCulture)}"), cueWav, renderCues, dur, SpeechTone.Replace("duration=3", $"duration={dur.ToString(System.Globalization.CultureInfo.InvariantCulture)}"), gain, vf);
        ParityProducers.WritePlan(dir, edition, new CheckRunPlan([.. plan.Select((t, i) => new CheckPlannedCue($"sfx{i + 1}", t, cueWav))], []));
        File.WriteAllText(Path.Combine(dir, edition + ".drops.json"), drops);
        ParityProducers.WriteQuality(dir, edition, quality ?? new ParityQualityReport([ParityProducers.CutInsideSentence, ParityProducers.CutMidWord], []));
        File.WriteAllText(Path.Combine(dir, edition + ".config.json"), config);
        var all = await ParityCorpusRunner.MeasureAndReportAsync(dir, ParityCheckMeasurer.CreateDefault());
        File.Delete(Path.Combine(dir, edition + ".compile.mp4"));
        File.Delete(Path.Combine(dir, edition + ".render.mp4"));
        return all.Single(r => r.Input.Edition == edition);
    }

    private static string[] Failed(EditionReport v) => v.Checks.Where(c => !c.Passed).Select(c => c.Name).ToArray();

    [ParityFfmpegFact]
    public async Task One_pass_and_one_fail_per_check_group_in_one_report_call()
    {
        string dir = Directory.CreateTempSubdirectory("parity-report-e2e-").FullName;
        try
        {
            string cue = CueWav(Path.Combine(dir, "cue.wav"));

            var ok = await RunAsync(dir, "ok", cue, [1.0, 2.0]);
            Failed(ok.Report).Should().BeEmpty(string.Join("; ", ok.Report.Checks.Select(c => $"{c.Name}={c.Measured}")));
            ok.Input.Picture!.SampledFrames.Should().BeGreaterThanOrEqualTo(ParityCheck.MinSampledFrames);
            File.Exists(Path.Combine(dir, "ok.report.json")).Should().BeTrue();
            File.ReadAllText(Path.Combine(dir, "ok.report.md")).Should().Contain("(uncalibrated)");
            ParityCheck.Evaluate(ok.Input).Checks.Where(c => !c.Calibrated).Select(c => c.Name).Should().BeEquivalentTo(["ssim", "psnr", "cue_onsets"]);

            // Picture group.
            Failed((await RunAsync(dir, "graded", cue, [1.0, 2.0], vf: "eq=brightness=0.25:saturation=0.2")).Report).Should().Contain("ssim").And.Contain("psnr");
            Failed((await RunAsync(dir, "short", cue, [1.0, 2.0], dur: 3 - 0.04)).Report).Should().Contain("frame_count");

            // Sound group: a late cue, a cue the render dropped under the same loud speech, and a louder film.
            Failed((await RunAsync(dir, "late", cue, [1.2, 2.2])).Report).Should().Equal("cue_onsets");
            var dropped = await RunAsync(dir, "dropped", cue, [1.0]);
            Failed(dropped.Report).Should().Contain("cue_onsets", "a dropped cue is a sound defect; the loudness shift may flag too");
            dropped.Input.Sound!.RenderCues.Should().ContainSingle("the speech alone is not taken for the cue");
            Failed((await RunAsync(dir, "loud", cue, [1.0, 2.0], gain: 6)).Report).Should().Contain("integrated_loudness");

            // Coverage group.
            Failed((await RunAsync(dir, "drop", cue, [1.0, 2.0], drops: """[{"id":"k1","reason":"no_parity","family":"audio"}]""")).Report).Should().Equal("no_parity_drops");
            Failed((await RunAsync(dir, "insert", cue, [1.0, 2.0], config: """{"enableInserts":true}""")).Report).Should().BeEmpty("an insert config is carried by the timeline now");
            Failed((await RunAsync(dir, "open", cue, [1.0, 2.0], config: """{"audioCodec":"copy"}""")).Report).Should().BeEmpty("a carried setting is no longer open");

            // Quality group: a measured cut_mid_word, and a report that did not measure the kinds at all.
            var findings = new ParityQualityReport([ParityProducers.CutInsideSentence, ParityProducers.CutMidWord],
                [new("cut_mid_word", "high", 1, 1, null, null, "x")]);
            Failed((await RunAsync(dir, "word", cue, [1.0, 2.0], quality: findings)).Report).Should().Equal("cut_mid_word");
            var unmeasured = await RunAsync(dir, "stale", cue, [1.0, 2.0], quality: new ParityQualityReport([], []));
            Failed(unmeasured.Report).Should().BeEquivalentTo(["cut_inside_sentence", "cut_mid_word"]);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    /// <summary>The dev tool: tools/parity-corpus/run.sh --report &lt;dir&gt; measures every edition pair in the directory and writes its report.</summary>
    [ParityOperatorFact("PARITY_REPORT_DIR")]
    public async Task Operator_run_over_PARITY_REPORT_DIR_writes_the_reports()
    {
        var results = await ParityCorpusRunner.MeasureAndReportAsync(Environment.GetEnvironmentVariable("PARITY_REPORT_DIR")!, ParityCheckMeasurer.CreateDefault());
        results.Should().NotBeEmpty();
        foreach (var r in results)
        {
            Console.WriteLine(ParityCheck.ToMarkdown(r.Report));
        }
    }
}
