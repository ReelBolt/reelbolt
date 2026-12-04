#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Video.Parity;

/// <summary>The overlay's safe margin: absent from every overlay that does not set it, 0..0.15 when it does.</summary>
public class MediaOverlaySafeMarginFieldTests
{
    private static readonly Guid Project = Guid.Parse("11111111-1111-4111-8111-111111111111");
    private static readonly AssetRef Asset = new(AssetRefKind.ProjectFile, Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa"), null);

    private static EditTimeline Doc(MediaOverlay overlay) => new(
        Guid.NewGuid(), Project, "doc", new EditTimelineSettings(1920, 1080, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0),
        [new Track(Guid.NewGuid(), TrackKind.Video, "V1", null, 64, false, true, false, false, null,
            [new MediaClip(Guid.NewGuid(), "c", 0, 30, Asset, Overlay: overlay)])], [], null, null, null);

    private static ValidationResult Validate(EditTimeline d) => EditTimelineValidator.Validate(
        d, new EditTimelineValidationContext(Project, new Dictionary<AssetRef, long>(), new Dictionary<Guid, Guid> { [Asset.ProjectFileId!.Value] = Project }, new Dictionary<Guid, Guid>()));

    [Fact]
    public void An_overlay_without_a_margin_serializes_without_the_member()
    {
        string json = JsonSerializer.Serialize(Doc(new MediaOverlay("pictureInPicture")), EditTimelineJson.Options);
        json.Should().NotContain("safeMargin");
        JsonSerializer.Serialize(Doc(new MediaOverlay("pictureInPicture", SafeMargin: 0.1)), EditTimelineJson.Options).Should().Contain("\"safeMargin\":0.1");
    }

    [Theory]
    [InlineData(0.0, true)]
    [InlineData(0.04, true)]
    [InlineData(0.15, true)]
    [InlineData(0.16, false)]
    [InlineData(-0.01, false)]
    [InlineData(double.NaN, false)]
    public void The_margin_is_validated_between_zero_and_fifteen_percent(double margin, bool valid)
    {
        ValidationResult result = Validate(Doc(new MediaOverlay("pictureInPicture", SafeMargin: margin)));
        result.IsValid.Should().Be(valid);
        if (!valid) result.Violations.Should().Contain(v => v.Path.EndsWith(".overlay.safeMargin", StringComparison.Ordinal));
    }

    [Fact]
    public void An_overlay_without_a_margin_is_valid_as_before()
    {
        Validate(Doc(new MediaOverlay("card"))).IsValid.Should().BeTrue();
    }
}
