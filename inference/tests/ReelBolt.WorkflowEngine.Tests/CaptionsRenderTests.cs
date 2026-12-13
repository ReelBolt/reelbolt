#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Execution;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

public class CaptionsRenderTests
{
    private static readonly (string Text, double S, double E)[] Words =
    [
        ("deploys", 0.0, 0.4), ("go", 0.4, 0.6), ("from", 0.6, 0.8), ("forty", 0.8, 1.2),
        ("minutes", 1.2, 1.7), ("to", 1.7, 1.9), ("four", 1.9, 2.4)
    ];

    private static readonly VideoAnalysisSegment[] TranscriptSegments =
    [
        new("t0", "s0", 1.0, 3.0, "Welcome to the product tour."),
        new("t1", "s0", 4.0, 6.0, "Today we look at deploys.")
    ];

    internal static string VoiceoverJson(bool withWords) => JsonSerializer.Serialize(new
    {
        view = new
        {
            lines = new object[]
            {
                new
                {
                    id = "vo0",
                    startSec = 2.0,
                    durationSec = 3.0,
                    status = "ok",
                    voiceId = "library-voice",
                    voiceProject = "library",
                    storageKey = $"projects/{RunTimelineReelFeatureTests.ProjectId}/agentFiles/voiceover/lines/abc.wav",
                    text = "deploys go from forty minutes to four",
                    words = withWords ? Words.Select(w => new { text = w.Text, startSec = w.S, endSec = w.E }).ToArray() : null
                }
            }
        },
        meta = new { }
    }, new JsonSerializerOptions(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull });

    private static FamilyRenderFixture Narrated(Func<RunTimelineStepConfig, RunTimelineStepConfig> configure, bool withWords = true, IReadOnlyList<VideoAnalysisSegment>? segments = null)
    {
        VideoAnalysisArtifact artifact = ReelCompileFixture.SingleSourceArtifact(10.0) with { Segments = segments ?? [] };
        return new FamilyRenderFixture(artifact)
        {
            Voiceover = VoiceoverJson(withWords),
            Config = c => configure(c with { PrePaddingMs = 0, PostPaddingMs = 0, EnableVoiceover = true, VoiceoverStepOrder = 3 })
        };
    }

    private static FamilyRenderFixture Transcribed(Func<RunTimelineStepConfig, RunTimelineStepConfig> configure, string? translation = null, string? staleTranslation = null, bool withSegments = true)
    {
        VideoAnalysisArtifact artifact = ReelCompileFixture.SingleSourceArtifact(10.0) with { Segments = withSegments ? TranscriptSegments : [] };
        FamilyRenderFixture fixture = new(artifact)
        {
            Config = c => configure(c with { PrePaddingMs = 0, PostPaddingMs = 0, EnableCaptions = true, CaptionSource = CaptionSource.Transcript })
        };
        if (staleTranslation is not null) fixture.ExtraHistory.Add(new StepOutputHistoryEntry(5, "Translate", staleTranslation));
        if (translation is not null) fixture.ExtraHistory.Add(new StepOutputHistoryEntry(5, "Translate", translation));
        return fixture;
    }

    private static async Task<PlanToRenderRun> RenderAsync(FamilyRenderFixture fixture)
    {
        PlanToRenderRun run = await fixture.RunAsync(ReelCompileFixture.DecisionJson("s0"));
        run.Plan.Status.Should().Be(StepStatus.Completed, run.Plan.Output + run.Diagnostics + string.Join("\n", fixture.PlannerLog));
        run.Render!.Status.Should().Be(StepStatus.Completed, run.Render.ErrorDetails ?? run.Render.Output);
        return run;
    }

    private static string AllGraphs(PlanToRenderRun run) => string.Join("\n", FamilyRenderFixture.Graphs(run));

    private static IReadOnlyList<Caption> CaptionItems(PlanToRenderRun run) =>
        [.. run.Document!.Tracks.SelectMany(t => t.Items).OfType<Caption>().OrderBy(c => c.RecordIn)];

    private static IReadOnlyDictionary<string, string> CueFiles(PlanToRenderRun run) =>
        Regex.Matches(AllGraphs(run), @"textfile='([^']+)'").Select(m => m.Groups[1].Value).Distinct()
            .Where(run.TextFiles.ContainsKey).ToDictionary(Path.GetFileName, p => run.TextFiles[p])!;

    [Fact]
    public async Task EnableCaptions_false_leaves_the_voiceover_graph_and_summary_shape_untouched()
    {
        // Given a narrated film with captions off
        using FamilyRenderFixture fixture = Narrated(c => c);

        // When it is planned and rendered
        PlanToRenderRun run = await RenderAsync(fixture);

        // Then no caption is drawn, the plan carries no captions or pickups key and the voiceover mix is still there
        string graphs = AllGraphs(run);
        graphs.Should().NotContain("drawtext").And.NotContain("[vcap]").And.NotContain("ass=filename");
        run.PlanOutput.TryGetProperty("captions", out _).Should().BeFalse("the key's ABSENCE is the contract");
        run.PlanOutput.TryGetProperty("pickups", out _).Should().BeFalse();
        run.PlanOutput.GetProperty("voiceover").TryGetProperty("dialogue", out _).Should().BeFalse("OverMusic gates nothing");
        CaptionItems(run).Should().BeEmpty();
    }

    [Fact]
    public async Task Subtitle_captions_are_burned_from_the_spoken_text_through_textfile_paths_and_timed_from_the_words()
    {
        // Given spoken words and subtitle captions at 22 characters a cue
        using FamilyRenderFixture fixture = Narrated(c => c with { EnableCaptions = true, CaptionMaxCharsPerCue = 22 });

        // When it is planned and rendered
        PlanToRenderRun run = await RenderAsync(fixture);

        // Then two cues are applied, drawn through textfile paths, never as text in the filter string, from the first word to the last of each chunk
        JsonElement captions = run.PlanOutput.GetProperty("captions");
        captions.GetProperty("applied").GetBoolean().Should().BeTrue();
        captions.GetProperty("style").GetString().Should().Be("Subtitle");
        captions.GetProperty("cueCount").GetInt32().Should().Be(2);
        string graphs = AllGraphs(run);
        graphs.Should().Contain("drawtext=").And.Contain("textfile=").And.Contain("expansion=none");
        graphs.Should().NotContain("deploys").And.NotContain("forty", "text never enters the filter string");
        IReadOnlyList<Caption> items = CaptionItems(run);
        items.Should().HaveCount(2);
        (items[0].RecordIn, items[0].RecordOut).Should().Be((60L, 96L));
        (items[1].RecordIn, items[1].RecordOut).Should().Be((96L, 132L));
        CueFiles(run).Values.Should().BeEquivalentTo("deploys go from forty", "minutes to four");
        JsonElement voiceover = run.PlanOutput.GetProperty("voiceover");
        voiceover.GetProperty("wer").GetProperty("applicable").GetBoolean().Should().BeTrue();
        voiceover.GetProperty("wer").GetProperty("maxWer").GetDouble().Should().Be(0);
    }

    [Fact]
    public async Task Karaoke_captions_sit_at_the_top_in_the_styles_automatic_font_timed_by_the_measured_words()
    {
        // Given karaoke captions at the top with the bundled fonts present
        string fontsDir = AssSubtitleBuilderTests.RepoFontsDir();
        using FamilyRenderFixture fixture = Narrated(c => c with { EnableCaptions = true, CaptionStyle = CaptionStyle.Karaoke, CaptionMaxCharsPerCue = 22, CaptionPosition = CaptionPosition.Top });
        fixture.CaptionFontsDir = fontsDir;

        // When it is planned and rendered
        PlanToRenderRun run = await RenderAsync(fixture);

        // Then the kept look is the style's own, at the top, in its automatic font and drawn over the cue windows without the text in the filter string
        JsonElement captions = run.PlanOutput.GetProperty("captions");
        captions.GetProperty("applied").GetBoolean().Should().BeTrue();
        captions.GetProperty("font").GetString().Should().Be("Montserrat");
        captions.GetProperty("position").GetString().Should().Be("Top");
        captions.TryGetProperty("fontFallback", out _).Should().BeFalse();
        string graphs = AllGraphs(run);
        graphs.Should().Contain("drawtext=").And.NotContain("deploys", "text never enters the filter string");
        graphs.Should().Contain(Path.Combine(fontsDir, "Montserrat"));
        IReadOnlyList<Caption> items = CaptionItems(run);
        items.Should().HaveCount(7, "the compile draws one cue per spoken word, each holding until the next word begins");
        items[0].RecordIn.Should().Be(60L);
        items[^1].RecordOut.Should().Be(132L);
        items.Zip(items.Skip(1)).Should().OnlyContain(pair => pair.First.RecordOut == pair.Second.RecordIn);
        items.Select(i => i.RecordOut).Should().Contain(96L);
        items.Select(i => i.Text).Distinct().Should().BeEquivalentTo("deploys go from forty", "minutes to four");
        items.Select(i => i.Highlight).Should().Equal(
            "deploys", "deploys go", "deploys go from", "deploys go from forty", "minutes", "minutes to", "minutes to four");
    }

    [Fact]
    public async Task A_missing_fonts_directory_falls_back_to_DejaVu_and_says_so()
    {
        // Given punch captions and no fonts directory
        using FamilyRenderFixture fixture = Narrated(c => c with { EnableCaptions = true, CaptionStyle = CaptionStyle.Punch });

        // When it is planned and rendered
        PlanToRenderRun run = await RenderAsync(fixture);

        // Then the plan names the fallback font and the style's automatic position, and the render draws with a font that exists
        JsonElement captions = run.PlanOutput.GetProperty("captions");
        captions.GetProperty("font").GetString().Should().Be("DejaVu Sans");
        captions.GetProperty("position").GetString().Should().Be("Center", "Punch's automatic position, resolved");
        captions.GetProperty("fontFallback").GetString().Should().Be("font_not_installed");
        AllGraphs(run).Should().Contain("drawtext=").And.NotContain("fontsdir=");
    }

    [Fact]
    public async Task A_caption_colour_outside_the_allowlist_never_reaches_the_drawtext_filter_string()
    {
        // Given caption colours that try to add filter options
        using FamilyRenderFixture fixture = Narrated(c => c with
        {
            EnableCaptions = true,
            CaptionFontColor = "white:fontfile=/etc/passwd",
            CaptionBoxColor = "black@0.6,drawtext=text=x"
        });

        // When it is planned and rendered
        PlanToRenderRun run = await RenderAsync(fixture);

        // Then both fall back to the default, the plan names the fallbacks and the filter string carries neither injection
        run.PlanOutput.GetProperty("captions").GetProperty("colorFallbacks").EnumerateArray().Select(e => e.GetString())
            .Should().Equal("captionFontColor", "captionBoxColor");
        string graphs = AllGraphs(run);
        graphs.Should().NotContain("/etc/passwd").And.NotContain("text=x");
        graphs.Should().Contain("fontcolor=white").And.Contain("color=black@0.6");
    }

    [Fact]
    public async Task Karaoke_without_word_alignment_degrades_to_no_captions_with_a_reason_and_an_unchanged_graph()
    {
        // Given karaoke captions and a voiceover without word alignment
        using FamilyRenderFixture fixture = Narrated(c => c with { EnableCaptions = true, CaptionStyle = CaptionStyle.Karaoke }, withWords: false);

        // When it is planned and rendered
        PlanToRenderRun run = await RenderAsync(fixture);

        // Then no caption is placed, the plan says why and the render draws nothing
        JsonElement captions = run.PlanOutput.GetProperty("captions");
        captions.GetProperty("applied").GetBoolean().Should().BeFalse();
        captions.GetProperty("reason").GetString().Should().Be("no_word_alignment");
        captions.GetProperty("dropped").EnumerateArray().Should().ContainSingle()
            .Which.GetProperty("reason").GetString().Should().Be("no_word_alignment");
        AllGraphs(run).Should().NotContain("drawtext").And.NotContain("[vcap]");
        CaptionItems(run).Should().BeEmpty();
        run.PlanOutput.GetProperty("voiceover").GetProperty("wer").GetProperty("applicable").GetBoolean().Should().BeFalse();
        run.PlanOutput.GetProperty("voiceover").GetProperty("wer").GetProperty("reason").GetString().Should().Be("no_word_alignment");
    }

    [Fact]
    public async Task ReplaceDialogue_gates_the_dialogue_cut_before_the_mix_and_reports_the_windows()
    {
        // Given a voiceover that replaces the dialogue under its line, with no ramp
        using FamilyRenderFixture fixture = Narrated(c => c with { VoiceoverMode = VoiceoverMode.ReplaceDialogue, VoiceoverDuckRampMs = 0 }, withWords: false);

        // When it is planned and rendered
        PlanToRenderRun run = await RenderAsync(fixture);

        // Then the plan reports the mode and the one mute window and the audio graph silences the dialogue over 2 to 5 seconds
        JsonElement dialogue = run.PlanOutput.GetProperty("voiceover").GetProperty("dialogue");
        dialogue.GetProperty("mode").GetString().Should().Be("ReplaceDialogue");
        dialogue.GetProperty("muteWindows").EnumerateArray().Should().ContainSingle();
        string graph = AllGraphs(run);
        int gate = graph.IndexOf("[a0]anull,volume='st(0", StringComparison.Ordinal);
        gate.Should().BeGreaterThan(-1, "the dialogue cut carries the gate");
        gate.Should().BeLessThan(graph.IndexOf("amix=", StringComparison.Ordinal));
        graph.Substring(gate, graph.IndexOf("[bus1]", gate, StringComparison.Ordinal) - gate).Should().Contain("lt(t,2)").And.Contain("lt(t,5)").And.Contain("-60");
    }

    [Fact]
    public async Task Transcript_captions_need_no_voiceover_and_write_SRT_and_VTT_from_the_same_cues()
    {
        // Given transcript captions and no voiceover
        using FamilyRenderFixture fixture = Transcribed(c => c with { CaptionStyle = CaptionStyle.Subtitle });

        // When it is planned and rendered
        PlanToRenderRun run = await RenderAsync(fixture);

        // Then the cues are burned although EnableVoiceover is off and the sidecar files carry the same two cues
        AllGraphs(run).Should().Contain("drawtext=");
        JsonElement captions = run.PlanOutput.GetProperty("captions");
        captions.GetProperty("applied").GetBoolean().Should().BeTrue();
        captions.GetProperty("source").GetString().Should().Be("Transcript");
        captions.GetProperty("cueCount").GetInt32().Should().Be(2);
        run.PlanOutput.GetProperty("subtitleStorageKeys").GetProperty("srt").GetString().Should().EndWith("step-4-subtitles.srt");
        run.PlanOutput.GetProperty("subtitleStorageKeys").GetProperty("vtt").GetString().Should().EndWith("step-4-subtitles.vtt");
        fixture.Uploads.Single(u => u.Key.EndsWith("|application/x-subrip", StringComparison.Ordinal)).Value.Should().Be(
            "1\r\n00:00:01,000 --> 00:00:03,000\r\nWelcome to the product tour.\r\n\r\n" +
            "2\r\n00:00:04,000 --> 00:00:06,000\r\nToday we look at deploys.\r\n\r\n");
        fixture.Uploads.Single(u => u.Key.EndsWith("|text/vtt", StringComparison.Ordinal)).Value.Should().Be(
            "WEBVTT\n\n00:00:01.000 --> 00:00:03.000\nWelcome to the product tour.\n\n" +
            "00:00:04.000 --> 00:00:06.000\nToday we look at deploys.\n\n");
        CueFiles(run).Values.Should().BeEquivalentTo("Welcome to the product tour.", "Today we look at deploys.");
    }

    [Fact]
    public async Task Transcript_captions_burn_through_textfiles_and_the_caption_text_never_enters_the_argv()
    {
        // Given transcript captions
        using FamilyRenderFixture fixture = Transcribed(c => c);

        // When it is planned and rendered
        PlanToRenderRun run = await RenderAsync(fixture);

        // Then the render draws them through textfile paths and the sidecar files are written
        string graphs = AllGraphs(run);
        graphs.Should().Contain("drawtext").And.Contain("textfile=").And.Contain("expansion=none");
        graphs.Should().NotContain("Welcome", "caption text goes through textfile=, never into the filter string");
        run.FfmpegCalls.Should().NotContain(a => a.Any(x => x.Contains("Welcome", StringComparison.Ordinal)));
        fixture.Uploads.Should().HaveCount(2);
    }

    [Fact]
    public async Task A_translation_replaces_the_words_and_keeps_the_segment_timing()
    {
        // Given a translation of both segments and one line for a segment that does not exist
        string translation = JsonSerializer.Serialize(new
        {
            lines = new object[]
            {
                new { anchorId = "t0", text = "Benvenuti al tour del prodotto.", delivery = "", reason = "" },
                new { anchorId = "t1", text = "Oggi vediamo i deploy.", delivery = "", reason = "" },
                new { anchorId = "t9", text = "A segment that does not exist.", delivery = "", reason = "" }
            },
            planRationale = "Italian"
        });
        using FamilyRenderFixture fixture = Transcribed(c => c with { CaptionTranslationStepOrder = 5 }, translation);

        // When it is planned and rendered
        PlanToRenderRun run = await RenderAsync(fixture);

        // Then the translated words are burned and written at the original timing
        fixture.Uploads.Single(u => u.Key.EndsWith("|application/x-subrip", StringComparison.Ordinal)).Value.Should().Be(
            "1\r\n00:00:01,000 --> 00:00:03,000\r\nBenvenuti al tour del prodotto.\r\n\r\n" +
            "2\r\n00:00:04,000 --> 00:00:06,000\r\nOggi vediamo i deploy.\r\n\r\n");
        JsonElement info = run.PlanOutput.GetProperty("captions").GetProperty("transcript");
        info.GetProperty("translation").GetString().Should().Be("applied");
        info.GetProperty("translatedCount").GetInt32().Should().Be(2);
        info.GetProperty("untranslatedCount").GetInt32().Should().Be(0);
        CueFiles(run).Values.Should().BeEquivalentTo("Benvenuti al tour del prodotto.", "Oggi vediamo i deploy.");
    }

    [Fact]
    public async Task The_latest_run_of_the_translation_step_is_the_one_burned()
    {
        // Given a stale and a latest run of the translation step
        static string Plan(string a, string b) => JsonSerializer.Serialize(new { lines = new object[] { new { anchorId = "t0", text = a }, new { anchorId = "t1", text = b } }, planRationale = "x" });
        using FamilyRenderFixture fixture = Transcribed(c => c with { CaptionTranslationStepOrder = 5 }, Plan("Nuovo uno.", "Nuovo due."), Plan("Vecchio uno.", "Vecchio due."));

        // When it is planned and rendered
        PlanToRenderRun run = await RenderAsync(fixture);

        // Then only the latest words are burned and written
        fixture.Uploads.Single(u => u.Key.EndsWith("|application/x-subrip", StringComparison.Ordinal)).Value.Should().Contain("Nuovo uno.").And.NotContain("Vecchio");
        CueFiles(run).Values.Should().BeEquivalentTo("Nuovo uno.", "Nuovo due.");
    }

    [Fact]
    public async Task A_config_tuned_for_a_narrow_burned_style_still_writes_full_width_subtitle_files()
    {
        // Given one long segment and a punch style at 12 characters a cue
        VideoAnalysisSegment[] segments = [new("t0", "s0", 1.0, 7.0, "This sentence is deliberately longer than twelve characters in total.")];
        VideoAnalysisArtifact artifact = ReelCompileFixture.SingleSourceArtifact(10.0) with { Segments = segments };
        using FamilyRenderFixture fixture = new(artifact)
        {
            Config = c => c with { PrePaddingMs = 0, PostPaddingMs = 0, EnableCaptions = true, CaptionSource = CaptionSource.Transcript, CaptionMaxCharsPerCue = 12, CaptionStyle = CaptionStyle.Punch }
        };

        // When it is planned and rendered
        await RenderAsync(fixture);

        // Then the subtitle file keeps the full sentence
        fixture.Uploads.Single(u => u.Key.EndsWith("|application/x-subrip", StringComparison.Ordinal)).Value.Should().Contain("This sentence is deliberately longer");
    }

    [Fact]
    public async Task An_unreadable_translation_keeps_the_original_words_and_says_so()
    {
        // Given a translation step output that is not JSON
        using FamilyRenderFixture fixture = Transcribed(c => c with { CaptionTranslationStepOrder = 5 }, "not json at all");

        // When it is planned and rendered
        PlanToRenderRun run = await RenderAsync(fixture);

        // Then the original words are burned and written and the plan says the translation was invalid
        fixture.Uploads.Single(u => u.Key.EndsWith("|application/x-subrip", StringComparison.Ordinal)).Value.Should().Contain("Welcome to the product tour.");
        run.PlanOutput.GetProperty("captions").GetProperty("transcript").GetProperty("translation").GetString().Should().Be("translation_output_invalid");
        CueFiles(run).Values.Should().BeEquivalentTo("Welcome to the product tour.", "Today we look at deploys.");
    }
}
