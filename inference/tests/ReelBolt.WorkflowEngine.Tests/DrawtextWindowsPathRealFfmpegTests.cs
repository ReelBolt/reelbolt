using System;
using System.Diagnostics;
using System.IO;
using AwesomeAssertions;
using ReelBolt.WorkflowEngine.Services.Video;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

public sealed class DrawtextWindowsPathRealFfmpegTests
{
    [Fact]
    public void A_drive_path_is_escaped_for_both_filter_parsers() =>
        DrawtextFilterBuilder.FontFileOption(@"C:\Users\O'Brien\fonts\a.ttf")
            .Should().Be(@"fontfile='C\:\\Users\\O'\\\''Brien\\fonts\\a.ttf':");

    [Fact]
    public void A_posix_path_is_unchanged() =>
        DrawtextFilterBuilder.FontFileOption("/usr/share/fonts/dejavu/DejaVuSans.ttf")
            .Should().Be("fontfile='/usr/share/fonts/dejavu/DejaVuSans.ttf':");

    [Theory]
    [InlineData(@"C:\Program Files\engine\fonts\a.ttf")]
    [InlineData(@"C:\Users\O'Brien\engine, [1];\fonts\a.ttf")]
    [InlineData(@"C:\Users\Zoë Müller\Schriften\Ünïcødé 字体.ttf")]
    [InlineData(@"\\server\share\engine\fonts\a.ttf")]
    public void Real_ffmpeg_opens_the_font_named_by_a_drive_path(string fontName)
    {
        const string font = "/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf";
        if (OperatingSystem.IsWindows() || !File.Exists(font) || !File.Exists("/usr/bin/ffmpeg")) return;

        // Given a file literally named like a Windows path
        string work = Directory.CreateTempSubdirectory("reelbolt-drive-").FullName;
        try
        {
            File.Copy(font, Path.Combine(work, fontName));
            ProcessStartInfo start = new("/usr/bin/ffmpeg") { WorkingDirectory = work, RedirectStandardError = true };
            foreach (string argument in new[]
                     {
                         "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "color=c=black:s=64x32:d=0.1", "-vf",
                         $"drawtext={DrawtextFilterBuilder.FontFileOption(fontName)}text=x:fontcolor=white", "-frames:v", "1", "-f", "null", "-"
                     })
            {
                start.ArgumentList.Add(argument);
            }

            // When ffmpeg parses the filter
            using Process process = Process.Start(start)!;
            string errors = process.StandardError.ReadToEnd();
            process.WaitForExit();

            // Then it opens that very file
            process.ExitCode.Should().Be(0, errors);
            errors.Should().BeEmpty();
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }
}
