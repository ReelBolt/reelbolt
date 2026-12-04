using System;
using System.Linq;
using ReelBolt.Shared.Analysis;
using ReelBolt.WorkflowEngine.Services.Video;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

public class ShotLookAndCaptionsTests
{
    [Fact]
    public void Srt_is_read_into_timed_lines_without_markup()
    {
        string srt = "1\n00:00:01,500 --> 00:00:03,000\n<i>Hello</i> there\n\n2\r\n00:01:00,000 --> 00:01:02,250 X1:0\r\n{\\an8}Second\r\nline\r\n\r\nbad\n\n3\n00:00:05,000 --> 00:00:04,000\nbackwards";
        var lines = SrtLines.Parse(srt);
        Assert.Equal(2, lines.Count);
        Assert.Equal(new AnalysisCaptionLine(1.5, 3.0, "Hello there"), lines[0]);
        Assert.Equal(new AnalysisCaptionLine(60.0, 62.25, "Second line"), lines[1]);
        Assert.Empty(SrtLines.Parse(null));
        Assert.Empty(SrtLines.Parse("no captions here"));
    }

    [Fact]
    public void Shot_look_words_match_the_facts_wording()
    {
        Assert.Equal((null, null), ShotLookWords.From(null));
        Assert.Equal("blown highlights", ShotLookWords.ToneWord("Blown"));
        Assert.Equal("normal contrast", ShotLookWords.ToneWord("anything"));
    }

    [Fact]
    public void Captions_args_map_the_first_subtitle_track_to_srt_on_stdout()
    {
        string[] args = FfmpegArgvBuilder.BuildSubtitleTrackArgs("/tmp/in.mp4", 2);
        Assert.Contains("0:s:0", args);
        Assert.Equal("-", args[^1]);
        Assert.Equal("srt", args[Array.IndexOf(args, "-f") + 1]);
        Assert.True(Array.IndexOf(args, "-protocol_whitelist") < Array.IndexOf(args, "-i"));
    }
}
