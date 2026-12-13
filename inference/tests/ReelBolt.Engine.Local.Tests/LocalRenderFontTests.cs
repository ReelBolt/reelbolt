using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using ReelBolt.Engine.Local;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Xunit;

namespace ReelBolt.Engine.Local.Tests;

public sealed class LocalRenderFontTests
{
    [Fact]
    public void Without_shipped_fonts_the_configured_path_and_no_caption_folder_are_used()
    {
        var options = new LocalRenderOptions { UseShippedFonts = false };

        options.ResolveFontFilePath().Should().Be("/usr/share/fonts/dejavu/DejaVuSans.ttf");
        options.ResolveCaptionFontsDir().Should().BeNull();
    }

    [Fact]
    public void Shipped_fonts_resolve_beside_the_engine()
    {
        var options = new LocalRenderOptions { UseShippedFonts = true };
        var fonts = Path.Combine(AppContext.BaseDirectory, "fonts");

        options.ResolveFontFilePath().Should().Be(Path.Combine(fonts, "DejaVuSans.ttf"));
        options.ResolveCaptionFontsDir().Should().Be(Path.Combine(fonts, "captions"));
    }

    [Fact]
    public void Shipped_fonts_are_the_default_only_on_windows() =>
        new LocalRenderOptions().UseShippedFonts.Should().Be(OperatingSystem.IsWindows());

    [Fact]
    public void A_configured_font_wins_over_the_shipped_one()
    {
        var options = new LocalRenderOptions { UseShippedFonts = true, FontFilePath = "a.ttf", CaptionFontsDir = "b" };

        options.ResolveFontFilePath().Should().Be("a.ttf");
        options.ResolveCaptionFontsDir().Should().Be("b");
    }
}

public sealed class LocalRenderFontRefusalTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("reelbolt-fonts-").FullName;
    private readonly LocalStore _store;
    private readonly TimelineStore _timelines;
    private readonly ProjectRecord _project;

    public LocalRenderFontRefusalTests()
    {
        var folder = Path.Combine(_root, "trip");
        Directory.CreateDirectory(folder);
        _store = new LocalStore(_root);
        _project = _store.UpsertProject("trip", folder);
        _timelines = new TimelineStore(_store);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
    }

    [Theory]
    [InlineData(null, "DejaVuSans.ttf")]
    [InlineData("Montserrat", "Montserrat-Bold.ttf")]
    public async Task A_missing_shipped_font_refuses_the_render_with_its_name(string? captionFont, string missing)
    {
        // Given a captioned timeline and a fonts folder without the needed file
        var fonts = Path.Combine(_root, "fonts");
        Directory.CreateDirectory(fonts);
        if (captionFont is not null)
        {
            File.WriteAllBytes(Path.Combine(fonts, "DejaVuSans.ttf"), [0]);
        }

        var renderer = new LocalTimelineRender(
            _store, _timelines, new LocalRenderOptions { UseShippedFonts = true, ShippedFontsDirectory = fonts });
        var id = StoreCaptioned(captionFont);

        // When it renders
        var act = () => renderer.RenderAsync(_project.Id, id, new TimelineRenderStepConfig(id), null, default);

        // Then the refusal carries the code and the file name
        var error = (await act.Should().ThrowAsync<LocalRenderException>()).Which;
        error.Code.Should().Be(LocalRenderCodes.FontNotAvailable);
        error.Message.Should().Contain(missing);
    }

    private Guid StoreCaptioned(string? font)
    {
        var id = Guid.NewGuid();
        var caption = new Caption(Guid.NewGuid(), "c", 0, 30, "hello", FontSizePx: 20, Font: font);
        var document = new EditTimeline(
            id, _project.Id, "doc",
            new EditTimelineSettings(320, 180, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0),
            [new Track(Guid.NewGuid(), TrackKind.Video, "V1", null, 64, false, true, false, false, null, [caption])],
            []);
        _timelines.Insert(new TimelineRecord(
            id, _project.Id, "doc", JsonSerializer.Serialize(document, EditTimelineJson.Options), 1, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
        return id;
    }
}
