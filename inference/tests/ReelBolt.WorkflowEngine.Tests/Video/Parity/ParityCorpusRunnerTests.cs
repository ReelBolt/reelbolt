using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using AwesomeAssertions;
using ReelBolt.WorkflowEngine.Services.Video.Parity;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Video.Parity;

public class ParityCorpusRunnerTests
{
    private const string Compile = """{"durationSec":30,"frameRate":30,"loudness":{"integratedLufs":-16,"truePeakDbtp":-2,"rangeLu":8,"silences":[],"durationSec":30,"hasAudioTrack":true,"normalised":true},"frozenRuns":[],"frameContrastSpread":7,"cutTimesSec":[5,12.5]}""";

    [Fact]
    public void Fixture_pair_produces_a_parity_file()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            File.WriteAllText(Path.Combine(dir, "a.compile.json"), Compile);
            File.WriteAllText(Path.Combine(dir, "a.shadow.json"), Compile.Replace("12.5", "12.52"));
            var reports = ParityCorpusRunner.Run(dir, Path.Combine(dir, "out"));
            reports.Should().ContainSingle().Which.Facts.Should().OnlyContain(f => f.Verdict == ParityVerdict.Faithful);
            File.Exists(Path.Combine(dir, "out", "a.parity.md")).Should().BeTrue();
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Missing_shadow_file_fails_loudly()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            File.WriteAllText(Path.Combine(dir, "a.compile.json"), Compile);
            var act = () => ParityCorpusRunner.Run(dir);
            act.Should().Throw<FileNotFoundException>();
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void A_pair_missing_durationSec_is_refused_not_graded()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            File.WriteAllText(Path.Combine(dir, "a.compile.json"), """{"loudness":null}""");
            File.WriteAllText(Path.Combine(dir, "a.shadow.json"), Compile);
            var act = () => ParityCorpusRunner.Run(dir);
            act.Should().Throw<InvalidDataException>();
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void A_features_file_gives_listed_features_capped_evidence_and_leaves_the_rest_missing()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            File.WriteAllText(Path.Combine(dir, "a.compile.json"), Compile);
            File.WriteAllText(Path.Combine(dir, "a.shadow.json"), Compile);
            File.WriteAllText(Path.Combine(dir, "a.features.txt"), "# exercised\nMusicDucking\n");
            var report = ParityCorpusRunner.Run(dir).Single();
            report.Features.Single(f => f.Feature == "MusicDucking").Verdict.Should().Be(ParityVerdict.Approximate);
            report.Features.Single(f => f.Feature == "CaptionStyle").Verdict.Should().Be(ParityVerdict.Missing);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Theory]
    [InlineData("../escape")]
    [InlineData("a/b")]
    [InlineData("")]
    [InlineData(".hidden")]
    public async Task A_run_id_that_is_not_a_plain_name_is_refused(string runId)
    {
        var act = () => ParityCorpusRunner.RunVideosAsync(runId, "a.mp4", "b.mp4", Path.GetTempPath());
        await act.Should().ThrowAsync<ArgumentException>();
    }

    [ParityOperatorFact("PARITY_FACTS_DIR", "PARITY_OUT_DIR")]
    public void Operator_run_over_PARITY_FACTS_DIR_writes_reports()
    {
        ParityCorpusRunner.Run(Environment.GetEnvironmentVariable("PARITY_FACTS_DIR")!, Environment.GetEnvironmentVariable("PARITY_OUT_DIR")!)
            .Should().NotBeEmpty();
    }
}

/// <summary>An operator-only test: skipped, with the reason shown, unless the named environment variables are set.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class ParityOperatorFactAttribute : FactAttribute
{
    public ParityOperatorFactAttribute(params string[] requiredEnv)
    {
        string? missing = requiredEnv.FirstOrDefault(v => string.IsNullOrEmpty(Environment.GetEnvironmentVariable(v)));
        if (missing is not null)
        {
            Skip = $"operator run only: {missing} is not set (tools/parity-corpus/run.sh sets it).";
        }
    }
}
