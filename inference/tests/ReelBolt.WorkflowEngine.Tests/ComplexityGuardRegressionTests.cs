using System.Collections;
using System.Collections.Generic;
using System.Linq;
using AwesomeAssertions;
using ReelBolt.Shared.Editing.Proposals;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

[Collection(ComplexityGuardCollection.Name)]
public sealed class ComplexityGuardRegressionTests
{
    private static readonly string[] ScoreKeys = ["overallScore", "score"];

    internal static (double Start, double End)[] GuardWords(int n) => [.. Enumerable.Range(0, 2 * n).Select(i => (i * 1.0, i * 1.0 + 0.5))];

    internal static (double Start, double End)[] GuardSpans(int n) => [.. Enumerable.Range(0, n).Select(i => (i * 2.0 + 0.5, i * 2.0 + 2.3))];

    [Fact]
    public void Merge_word_guard_stays_fast_on_a_very_long_transcript()
    {
        ComplexityGuard.AssertNearLinear(
            n =>
            {
                CountingList words = new(GuardWords(n));
                CountingList spans = new(GuardSpans(n));
                return (() =>
                {
                    words.Reset();
                    spans.Reset();
                    ProposalCuts.Merge(spans, words).Should().NotBeEmpty();
                }, () => words.Steps + spans.Steps);
            },
            2_000,
            name: nameof(Merge_word_guard_stays_fast_on_a_very_long_transcript));
    }

    [Fact]
    public void ParseReviewScore_scores_brace_heavy_unbalanced_text_in_linear_time()
    {
        ComplexityGuard.AssertNearLinear(
            n =>
            {
                string raw = string.Concat(Enumerable.Repeat("{\"a\":[{", n));
                long steps = 0;
                return (() => { _ = RobustJsonExtractor.Measured(() => ReviewLoopStepExecutor.ParseReviewScore(raw), out steps); }, () => steps);
            },
            2_000,
            name: "ParseReviewScore");
    }

    [Fact]
    public void ExtractScoredJsonObject_is_linear_on_brace_heavy_unbalanced_text()
    {
        ComplexityGuard.AssertNearLinear(
            n =>
            {
                string raw = string.Concat(Enumerable.Repeat("{\"a\":[{", n));
                long steps = 0;
                return (() => { _ = RobustJsonExtractor.Measured(() => RobustJsonExtractor.ExtractScoredJsonObject(raw, ScoreKeys), out steps); }, () => steps);
            },
            2_000,
            name: "ExtractScoredJsonObject");
    }

    private sealed class CountingList((double Start, double End)[] items) : IReadOnlyList<(double Start, double End)>
    {
        public long Steps { get; private set; }

        public void Reset() => Steps = 0;

        public (double Start, double End) this[int index]
        {
            get
            {
                Steps++;
                return items[index];
            }
        }

        public int Count => items.Length;

        public IEnumerator<(double Start, double End)> GetEnumerator()
        {
            foreach ((double Start, double End) item in items)
            {
                Steps++;
                yield return item;
            }
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
