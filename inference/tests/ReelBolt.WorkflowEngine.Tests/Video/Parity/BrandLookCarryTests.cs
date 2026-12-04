#nullable enable
using System;
using System.Linq;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using ReelBolt.Shared.DesignSystems;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.DesignSystems;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.Timeline.Translators;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Video.Parity;

/// <summary>The brand colours and fonts a run's design system substitutes reach the title and caption looks the run timeline lays.</summary>
public class BrandLookCarryTests
{
    private static readonly VideoCompileStepConfig Captions = new VideoCompileStepConfig(1, new ExtractInputRef(ExtractInputSource.Previous), 0)
    {
        EnableCaptions = true,
        DesignSystemColors = true,
        DesignSystemFonts = true
    };

    private static JsonObject Design()
    {
        JsonObject design = DesignDocument.New();
        DesignDocument.SetToken(design, "color.brand.primary", "color",
            new JsonObject { ["hex"] = "#0b1f3a", ["colorSpace"] = "srgb" }, new TokenProvenance("imported", "test", null, null), 1.0);
        DesignDocument.SetToken(design, "color.brand.secondary", "color",
            new JsonObject { ["hex"] = "#ffe066", ["colorSpace"] = "srgb" }, new TokenProvenance("imported", "test", null, null), 1.0);
        design["typography"] = new JsonObject
        {
            ["family"] = new JsonObject
            {
                ["heading"] = new JsonObject { ["$type"] = "fontFamily", ["$value"] = new JsonArray("Montserrat") }
            }
        };
        return design;
    }

    private static DesignSystemRunState State() => new(new LoadedProfile(Design(), 1, null, 0), new DesignSystemAmbientOptions());

    private static VideoCompileStepConfig Resolved()
    {
        DesignSystemRunState state = State();
        VideoCompileBrandOverrides? overrides = state.DeriveVideoCompileOverrides(Captions);
        overrides.Should().NotBeNull();
        return DesignSystemRunState.Apply(Captions, overrides);
    }

    private static ResolvedOverlay Overlay() =>
        new("g1", "LowerThird", "Opening", "Sub", 1000, "Normal", 1, 2.5, new VideoAnalysisRect(0, 0.6, 1, 0.4), "white", PlacementRegion: "LowerThird");

    [Fact]
    public void The_brand_colour_reaches_the_title_look_the_run_timeline_draws()
    {
        VideoCompileStepConfig resolved = Resolved();
        resolved.OverlayFontColor.Should().Be("#ffe066");
        GraphicsTranslator.TitleLooks([Overlay()], resolved, 1920, 1080).Single().Look.Color.Should().Be("#FFE066");
    }

    [Fact]
    public void The_brand_font_reaches_the_caption_look_the_run_timeline_draws()
    {
        VideoCompileStepConfig resolved = Resolved();
        resolved.CaptionFont.Should().Be(CaptionFont.Montserrat);
        VideoCompileStepExecutor.BuildCaptionLook(resolved, 320, 180)!.Font.Should().Be("Montserrat");
    }

    [Fact]
    public void Without_the_brand_override_the_looks_keep_the_configured_colour_and_the_style_face()
    {
        VideoCompileStepConfig plain = Captions with { OverlayFontColor = "white", CaptionFont = CaptionFont.Auto };
        DesignSystemRunState.Apply(plain, null).Should().BeSameAs(plain);
        VideoCompileStepExecutor.BuildCaptionLook(plain, 320, 180)!.Font.Should().Be("Inter");
        GraphicsTranslator.TitleLooks([Overlay()], plain, 1920, 1080).Single().Look.Color.Should().Be("#FFFFFF");
    }
}
