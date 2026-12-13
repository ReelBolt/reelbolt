using AwesomeAssertions;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Services.Video;
using Xunit;

namespace ReelBolt.Engine.Core.Tests;

/// <summary>
/// Pins the bounds the engine applies to a host's resolved insert before any filter text exists. A
/// value outside a bound must name its field, never be clamped or skipped.
/// </summary>
public sealed class InsertResolutionWireTests
{
    private static InsertResolutionWire Valid() => new(
        [new InsertQuadFrameWire(0, 10, 10, 20, 10, 10, 20, 20, 20)],
        CanvasWidth: 100,
        CanvasHeight: 100);

    private static void Refuses(InsertResolutionWire wire, string field)
    {
        Action act = wire.Validate;
        act.Should().Throw<InsertResolutionWireException>().Which.Field.Should().Be(field);
    }

    [Fact]
    public void A_valid_payload_passes()
    {
        Valid().Validate();
    }

    [Fact]
    public void At_least_one_keyframe_is_required()
    {
        Refuses(Valid() with { Keyframes = [] }, "keyframes");
    }

    [Fact]
    public void The_keyframe_count_is_capped()
    {
        var frames = Enumerable.Range(0, InsertResolutionWire.MaxKeyframes + 1)
            .Select(i => new InsertQuadFrameWire(i, 10, 10, 20, 10, 10, 20, 20, 20))
            .ToList();
        Refuses(Valid() with { Keyframes = frames }, "keyframes");
    }

    [Fact]
    public void Frame_indices_must_strictly_increase()
    {
        Refuses(Valid() with
        {
            Keyframes =
            [
                new InsertQuadFrameWire(2, 10, 10, 20, 10, 10, 20, 20, 20),
                new InsertQuadFrameWire(2, 10, 10, 20, 10, 10, 20, 20, 20),
            ],
        }, "keyframes[1].frameIndex");
    }

    [Fact]
    public void A_non_finite_coordinate_is_refused()
    {
        Refuses(Valid() with
        {
            Keyframes = [new InsertQuadFrameWire(0, double.NaN, 10, 20, 10, 10, 20, 20, 20)],
        }, "keyframes[0].x0");
        Refuses(Valid() with
        {
            Keyframes = [new InsertQuadFrameWire(0, 10, double.PositiveInfinity, 20, 10, 10, 20, 20, 20)],
        }, "keyframes[0].y0");
    }

    [Fact]
    public void Coordinates_must_stay_inside_the_canvas_bounds()
    {
        Refuses(Valid() with
        {
            Keyframes = [new InsertQuadFrameWire(0, -101, 10, 20, 10, 10, 20, 20, 20)],
        }, "keyframes[0].x0");
        Refuses(Valid() with
        {
            Keyframes = [new InsertQuadFrameWire(0, 10, 201, 20, 10, 10, 20, 20, 20)],
        }, "keyframes[0].y0");
    }

    [Fact]
    public void The_canvas_must_be_inside_its_bounds()
    {
        Refuses(Valid() with { CanvasWidth = 15 }, "canvas");
        Refuses(Valid() with { CanvasHeight = InsertResolutionWire.MaxCanvasSide + 1 }, "canvas");
    }

    [Fact]
    public void A_mesh_is_limited_in_cells_and_needs_every_point()
    {
        Refuses(Valid() with { Mesh = new InsertMeshWire(9, 9, []) }, "mesh");
        Refuses(Valid() with
        {
            Mesh = new InsertMeshWire(1, 1, [new InsertMeshFrameWire(0, [[0, 0], [1, 0], [0, 1]])]),
        }, "mesh.keyframes[0].points");
    }

    [Fact]
    public void A_matte_channel_or_key_value_out_of_range_is_refused()
    {
        Refuses(Valid() with { Matte = new InsertMatteWire(256, 0, 0, 0.1, 0.1) }, "matte");
        Refuses(Valid() with { Matte = new InsertMatteWire(0, 0, 0, 1.5, 0.1) }, "matte");
    }

    [Fact]
    public void A_fit_box_or_overscan_out_of_range_is_refused()
    {
        Refuses(Valid() with { ContentFit = new InsertContentFitWire("contain", 32769, 10) }, "contentFit");
        Refuses(Valid() with { ContentOverscan = 2 }, "contentOverscan");
        Refuses(Valid() with { ContentFit = new InsertContentFitWire("stretch", 10, 10) with { Mode = "fill" } }, "contentFit.mode");
    }

    [Fact]
    public void The_intent_key_is_stable_and_distinguishes_intents()
    {
        InsertIntent first = new("ProjectFile:a", "r0", new InsertContentRef(InsertContentRef.ProjectFileKind, ProjectFileId: Guid.NewGuid()));
        InsertIntent same = first with { };
        InsertIntent other = new(first.MediaRef, "r1", first.Content);

        InsertIntentKey.For(first).Should().Be(InsertIntentKey.For(same));
        InsertIntentKey.For(first).Should().NotBe(InsertIntentKey.For(other));
        InsertIntentKey.For(first).Should().HaveLength(64);
    }
}
