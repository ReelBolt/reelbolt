#nullable enable
using AwesomeAssertions;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Review;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

public sealed class ReviewSpeechFactsTests
{
    private static string Compile(int incomplete = 0, int reordered = 0, bool permitted = false, int joined = 0) =>
        "{\"speech\":{\"totalSentences\":5,\"droppedMeaningShare\":0.2,\"incompleteSentenceCount\":" + incomplete
        + ",\"reorderedCount\":" + reordered + ",\"reorderPermitted\":" + (permitted ? "true" : "false")
        + ",\"joinedFragmentCount\":" + joined + "}}";

    [Fact]
    public void A_joined_fragment_caps_the_score()
    {
        ReviewLoopStepExecutor.ApplyDeterministicCaps(9, Compile(joined: 1)).Should().Be(ReviewSpeechFacts.DefaultCap);
        ReviewLoopStepExecutor.ApplyDeterministicCaps(4, Compile(joined: 1)).Should().Be(4);
    }

    [Fact]
    public void An_incomplete_sentence_or_unpermitted_reorder_caps_and_a_permitted_one_does_not()
    {
        ReviewSpeechFacts.ApplyCap(9, Compile(incomplete: 1)).Should().Be(6);
        ReviewSpeechFacts.ApplyCap(9, Compile(reordered: 2)).Should().Be(6);
        ReviewSpeechFacts.ApplyCap(9, Compile(reordered: 2, permitted: true)).Should().Be(9);
    }

    [Fact]
    public void A_clean_edit_a_missing_node_and_garbage_leave_the_score_alone()
    {
        ReviewLoopStepExecutor.ApplyDeterministicCaps(9, Compile()).Should().Be(9);
        ReviewLoopStepExecutor.ApplyDeterministicCaps(9, "{}").Should().Be(9);
        ReviewSpeechFacts.ApplyCap(9, "not json").Should().Be(9);
        ReviewSpeechFacts.Block("{}").Should().BeNull();
    }

    [Fact]
    public void The_block_reports_the_numbers_and_the_cap()
    {
        string? block = ReviewSpeechFacts.Block(Compile(joined: 1));
        block.Should().StartWith("[SPEECH]").And.Contain("joinedFragments 1").And.Contain("droppedMeaningSharePct 20").And.Contain("capped at 6");
        ReviewSpeechFacts.Block(Compile()).Should().NotContain("capped");
    }

    [Fact]
    public void An_unreliable_transcript_is_said_to_be_skipped_and_never_capped()
    {
        const string skipped = """{"speech":{"totalSentences":0,"incompleteSentenceCount":0,"reorderedCount":0,"reorderPermitted":false,"joinedFragmentCount":0,"punctuationReliable":false,"fails":false}}""";
        ReviewSpeechFacts.Block(skipped).Should().Contain("speech check skipped").And.Contain("no speech cap applied");
        ReviewSpeechFacts.ApplyCap(9, skipped).Should().Be(9);
        ReviewSpeechFacts.Block("{}").Should().BeNull();
    }

    [Fact]
    public void The_configured_cap_is_used()
    {
        ReviewSpeechFacts.ApplyCap(9, Compile(joined: 1), cap: 4).Should().Be(4);
        ReviewSpeechFacts.Block(Compile(joined: 1), cap: 4).Should().Contain("capped at 4");
    }

    [Fact]
    public void A_check_that_failed_to_run_is_said_to_be_skipped_and_never_capped()
    {
        const string failed = """{"speech":{"skipped":"check_failed","totalSentences":0,"fails":false}}""";
        ReviewSpeechFacts.Block(failed).Should().Contain("speech check skipped");
        ReviewSpeechFacts.ApplyCap(9, failed).Should().Be(9);
    }
}
