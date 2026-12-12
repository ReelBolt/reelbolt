using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using AwesomeAssertions;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.VideoEvents;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

public partial class VideoAnalyzeStepExecutorTests
{
    [Fact]
    public async Task A_receipt_run_swaps_only_the_view_and_offers_the_same_ids_as_the_full_run()
    {
        (JsonObject full, _) = await RunTalkingHeadAsync(c => c with { Outline = true, OfferSfxClips = true });
        string fullArtifact = _lastArtifactJson!;
        (JsonObject receipt, _) = await RunTalkingHeadAsync(c => c with { Outline = true, OfferSfxClips = true, ViewMode = VideoViewMode.Receipt });
        string receiptArtifact = _lastArtifactJson!;

        // The view is the receipt: counts and words, no ids, no media text.
        JsonObject view = receipt["view"]!.AsObject();
        view["ok"]!.GetValue<bool>().Should().BeTrue();
        view["has"]!["shots"]!.GetValue<int>().Should().Be(89);
        view["has"]!["speech"]!.GetValue<int>().Should().Be(690);
        view["has"]!["sfx"]!.GetValue<int>().Should().Be(14);
        view["sources"]![0]!["length"]!.GetValue<string>().Should().Be("long");
        view.ToJsonString().Should().NotContain("word1").And.NotContain("\"s0\"").And.NotContain("sfx00");
        view["shots"].Should().BeNull();

        // meta carries what the full run's carries, plus the receipt marker and the offered ids for id checks.
        receipt["meta"]!["viewMode"]!.GetValue<string>().Should().Be("Receipt");
        receipt["meta"]!["offeredIdCount"]!.GetValue<int>().Should().Be(full["meta"]!["offeredIdCount"]!.GetValue<int>());
        full["meta"]!["viewMode"].Should().BeNull("a full run's meta is unchanged");
        full["meta"]!["receipt"].Should().BeNull();
        full["view"]!["shots"].Should().NotBeNull();

        // The artifact (what the render plan reads its offered ids from) is the same: same offered lists.
        JsonNode a = JsonNode.Parse(fullArtifact)!, b = JsonNode.Parse(receiptArtifact)!;
        b["offeredIds"]!.ToJsonString().Should().Be(a["offeredIds"]!.ToJsonString());
        b["offeredSfxIds"]!.ToJsonString().Should().Be(a["offeredSfxIds"]!.ToJsonString());

        // A consumer of the receipt sees the same offered ids the full view lists.
        JsonNode normalized = ReceiptOffers.Normalize(receipt)!;
        string[] fromReceipt = [.. normalized["view"]!["shots"]!.AsArray().Select(s => s!["id"]!.GetValue<string>()).Order()];
        string[] fromFull = [.. OutlineViewIds.Expand(full["view"], full["meta"]).Where(x => x.IsShot).Select(x => x.Id).Distinct().Order()];
        fromReceipt.Should().Equal(fromFull);
        normalized["view"]!["segments"]!.AsArray().Count.Should().Be(690);
    }
}
