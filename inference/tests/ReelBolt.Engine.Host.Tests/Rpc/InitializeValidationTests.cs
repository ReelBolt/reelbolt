using System.Text.Json.Nodes;
using AwesomeAssertions;
using ReelBolt.Engine.Host.Rpc;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;
using Xunit;

namespace ReelBolt.Engine.Host.Tests.Rpc;

public sealed class InitializeValidationTests
{
    private static async Task<JsonObject> InitializeWith(string field, JsonNode? value)
    {
        await using var harness = new RpcHarness();
        var parameters = RpcHarness.InitializeParams();
        parameters[field] = value;
        return await harness.CallAsync(1, "initialize", parameters);
    }

    private static void ShouldRefuse(JsonObject response, string field)
    {
        response["error"]!["code"]!.GetValue<int>().Should().Be(-32602);
        response["error"]!["data"]!["code"]!.GetValue<string>().Should().Be("ENGINE_INVALID_PARAMS");
        response["error"]!["data"]!["field"]!.GetValue<string>().Should().Be(field);
    }

    [Theory]
    [InlineData("scratchRoot", "relative/scratch")]
    [InlineData("fontFile", "relative.ttf")]
    [InlineData("fontFile", "/definitely/not/here.ttf")]
    [InlineData("captionFontsDir", "fonts")]
    [InlineData("captionFontsDir", "/definitely/not/here")]
    [InlineData("ffmpegPath", "ffmpeg")]
    [InlineData("ffmpegPath", "/definitely/not/here/ffmpeg")]
    [InlineData("ffprobePath", "ffprobe")]
    [InlineData("ffprobePath", "/definitely/not/here/ffprobe")]
    public async Task A_bad_path_is_refused_with_the_field_name(string field, string value)
    {
        ShouldRefuse(await InitializeWith(field, value), field);
    }

    [Fact]
    public async Task A_scratch_root_that_is_a_file_is_refused()
    {
        ShouldRefuse(await InitializeWith("scratchRoot", RpcFixtures.FontFile), "scratchRoot");
    }

    [Fact]
    public async Task A_scratch_root_others_can_write_to_is_refused()
    {
        var directory = RpcFixtures.NewDirectory();
        PlatformFiles.AllowOthersToWrite(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.OtherWrite);

        ShouldRefuse(await InitializeWith("scratchRoot", directory), "scratchRoot");
    }

    [Fact]
    public async Task A_scratch_root_owned_by_someone_else_is_refused()
    {
        using var anotherUser = PlatformFiles.PretendToBeAnotherUser();

        ShouldRefuse(await InitializeWith("scratchRoot", RpcFixtures.NewScratchRoot()), "scratchRoot");
    }

    [Fact]
    public async Task A_scratch_root_that_is_a_symbolic_link_is_refused()
    {
        var link = Path.Combine(RpcFixtures.NewDirectory(), "link");
        PlatformFiles.CreateDirectoryLink(link, RpcFixtures.ScratchRoot);

        ShouldRefuse(await InitializeWith("scratchRoot", link), "scratchRoot");
    }

    [Fact]
    public async Task A_tool_that_is_not_executable_is_refused()
    {
        if (OperatingSystem.IsWindows())
        {
            await A_tool_that_is_not_an_exe_program_is_refused_on_windows();
            return;
        }

        var file = Path.Combine(RpcFixtures.NewDirectory(), "ffmpeg");
        File.WriteAllText(file, "#!/bin/sh\n");
        File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);

        ShouldRefuse(await InitializeWith("ffmpegPath", file), "ffmpegPath");
    }

    private static async Task A_tool_that_is_not_an_exe_program_is_refused_on_windows()
    {
        foreach (var name in new[] { "ffmpeg", "ffmpeg.cmd", "ffmpeg.bat", "ffmpeg.ps1", "ffmpeg.txt", "ffmpeg.exe.txt" })
        {
            var file = Path.Combine(RpcFixtures.NewScratchRoot(), name);
            File.WriteAllText(file, "MZ");

            var response = await InitializeWith("ffmpegPath", file);

            ShouldRefuse(response, "ffmpegPath");
            response["error"]!["data"]!["reason"]!.GetValue<string>().Should().Be("must be an .exe program");
        }
    }

    [Fact]
    public async Task A_tool_that_is_a_directory_is_refused()
    {
        ShouldRefuse(await InitializeWith("ffprobePath", RpcFixtures.FontsDir), "ffprobePath");
    }

    [Fact]
    public async Task A_valid_initialize_reports_only_what_works_and_the_real_renderer_version()
    {
        await using var harness = new RpcHarness();

        var response = await harness.CallAsync(1, "initialize", RpcHarness.InitializeParams());

        var result = response["result"]!;
        result["rendererVersion"]!.GetValue<string>().Should().Be(RegionRecipeHasher.RendererVersion);
        var capabilities = result["capabilities"]!.AsArray().Select(c => c!.GetValue<string>()).ToArray();
        capabilities.Should().Contain(["timeline.validate", "timeline.applyOps", "job.cancel", "media.probe", "analysis.run", "analysis.pass.silence", "analysis.pass.shots", "analysis.pass.frameGrid", "analysis.pass.beats", "analysis.pass.events", "analysis.pass.chroma", "analysis.pass.feature"]);
        capabilities.Should().Contain(["render.timeline", "callback.cache.fetch", "callback.cache.store", "callback.text.screen", "notification.progress"]);
        capabilities.Should().Contain("callback.insert.resolve");
    }

    [Fact]
    public async Task A_tool_others_can_write_to_or_in_a_folder_others_can_write_to_is_refused()
    {
        var writableTool = Path.Combine(RpcFixtures.NewScratchRoot(), PlatformFiles.ToolName("ffmpeg"));
        File.WriteAllText(writableTool, "#!/bin/sh\n");
        PlatformFiles.AllowOthersToWrite(writableTool, (UnixFileMode)0x1ED | UnixFileMode.OtherWrite);
        var openFolder = RpcFixtures.NewDirectory();
        PlatformFiles.AllowOthersToWrite(openFolder, (UnixFileMode)0x1FF);
        var toolInOpenFolder = Path.Combine(openFolder, PlatformFiles.ToolName("ffprobe"));
        File.WriteAllText(toolInOpenFolder, "#!/bin/sh\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(toolInOpenFolder, (UnixFileMode)0x1ED);
        }

        ShouldRefuse(await InitializeWith("ffmpegPath", writableTool), "ffmpegPath");
        ShouldRefuse(await InitializeWith("ffprobePath", toolInOpenFolder), "ffprobePath");
    }

    [Fact]
    public async Task A_font_or_font_folder_others_can_write_to_is_refused()
    {
        var fonts = RpcFixtures.NewDirectory();
        var font = Path.Combine(fonts, "a.ttf");
        File.WriteAllText(font, "font");
        PlatformFiles.AllowOthersToWrite(font, (UnixFileMode)0x1B4 | UnixFileMode.OtherWrite);
        var writableFolder = RpcFixtures.NewDirectory();
        PlatformFiles.AllowOthersToWrite(writableFolder, (UnixFileMode)0x1FF);

        ShouldRefuse(await InitializeWith("fontFile", font), "fontFile");
        ShouldRefuse(await InitializeWith("captionFontsDir", writableFolder), "captionFontsDir");
    }

    [WindowsOnlyFact]
    public async Task A_tool_that_is_a_link_is_refused_on_windows()
    {
        var real = Path.Combine(RpcFixtures.NewDirectory(), "ffmpeg.exe");
        File.WriteAllText(real, "MZ");
        var link = Path.Combine(RpcFixtures.NewDirectory(), "ffmpeg.exe");
        PlatformFiles.CreateFileLink(link, real);

        ShouldRefuse(await InitializeWith("ffmpegPath", link), "ffmpegPath");
    }

    [WindowsOnlyFact]
    public async Task A_tool_a_scratch_root_or_a_fonts_folder_on_a_network_share_or_a_device_path_is_refused()
    {
        foreach (var field in new[] { "ffmpegPath", "ffprobePath", "fontFile", "captionFontsDir", "scratchRoot" })
        {
            ShouldRefuse(await InitializeWith(field, @"\\server\share\x"), field);
            ShouldRefuse(await InitializeWith(field, @"\\.\C:\x"), field);
        }
    }

    [WindowsOnlyFact]
    public async Task A_tool_in_a_folder_where_others_may_create_files_is_refused_on_windows()
    {
        var folder = RpcFixtures.NewDirectory();
        PlatformFiles.AllowOthersToCreateOnly(folder, UnixFileMode.None);
        var tool = Path.Combine(folder, "ffmpeg.exe");
        File.WriteAllText(tool, "MZ");

        ShouldRefuse(await InitializeWith("ffmpegPath", tool), "ffmpegPath");
    }
}
