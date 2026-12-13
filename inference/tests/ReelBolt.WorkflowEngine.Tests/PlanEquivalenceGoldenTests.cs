using System.Collections.Generic;
using System.Linq;
using AwesomeAssertions;
using Xunit;
using Xunit.Abstractions;

namespace ReelBolt.WorkflowEngine.Tests;

[CollectionDefinition("PlanEquivalenceFinal", DisableParallelization = true)]
public sealed class PlanEquivalenceFinalCollection;

[Collection("PlanEquivalenceFinal")]
public sealed class PlanEquivalenceGoldenTests(ITestOutputHelper output)
{
    private static readonly IReadOnlyDictionary<string, IReadOnlySet<string>> Methods = new Dictionary<string, IReadOnlySet<string>>
    {
        ["RunTimelinePlannerTests"] = new HashSet<string> { "A_test", "Another" },
        ["CaptionsRenderTests"] = new HashSet<string> { "Karaoke" }
    };

    private static string? NotSkipped(string test) => null;

    [Fact]
    public void The_goldens_captured_from_the_retired_compile_are_present()
    {
        PlanEquivalence.GoldenCount.Should().BeGreaterThan(300);
    }

    [Fact]
    public void Every_golden_of_an_executed_test_was_hit_and_no_golden_names_a_removed_test()
    {
        IReadOnlyList<string> problems = PlanEquivalence.Problems();

        foreach (string line in PlanEquivalence.LastExcused)
            output.WriteLine(line);
        problems.Should().BeEmpty();
    }

    [Fact]
    public void An_extra_golden_for_an_executed_test_fails_the_check()
    {
        IReadOnlyDictionary<string, string> goldens = new Dictionary<string, string>
        {
            ["AAAAAAAAAAAAAAAA"] = "RunTimelinePlannerTests.A_test",
            ["BBBBBBBBBBBBBBBB"] = "RunTimelinePlannerTests.A_test"
        };

        (IReadOnlyList<string> problems, _) = PlanEquivalence.Check(
            goldens, new HashSet<string> { "AAAAAAAAAAAAAAAA" }, new HashSet<string> { "RunTimelinePlannerTests.A_test" }, Methods, NotSkipped);

        problems.Should().ContainSingle().Which.Should().Contain("BBBBBBBBBBBB").And.Contain("never used");
    }

    [Fact]
    public void A_golden_for_a_removed_method_fails_the_check()
    {
        IReadOnlyDictionary<string, string> goldens = new Dictionary<string, string> { ["CCCCCCCCCCCCCCCC"] = "RunTimelinePlannerTests.Deleted" };

        (IReadOnlyList<string> problems, _) = PlanEquivalence.Check(goldens, new HashSet<string>(), new HashSet<string>(), Methods, NotSkipped);

        problems.Should().ContainSingle().Which.Should().Contain("no longer exists");
    }

    [Fact]
    public void A_golden_for_a_removed_class_fails_the_check()
    {
        IReadOnlyDictionary<string, string> goldens = new Dictionary<string, string> { ["DDDDDDDDDDDDDDDD"] = "DeletedTests.A_test" };

        (IReadOnlyList<string> problems, _) = PlanEquivalence.Check(goldens, new HashSet<string>(), new HashSet<string>(), Methods, NotSkipped);

        problems.Should().ContainSingle().Which.Should().Contain("no longer exists");
    }

    [Fact]
    public void A_skipped_test_excuses_its_golden_and_says_which()
    {
        IReadOnlyDictionary<string, string> goldens = new Dictionary<string, string> { ["EEEEEEEEEEEEEEEE"] = "RunTimelinePlannerTests.Another" };

        (IReadOnlyList<string> problems, IReadOnlyList<string> excused) = PlanEquivalence.Check(
            goldens, new HashSet<string>(), new HashSet<string>(), Methods, test => test == "RunTimelinePlannerTests.Another" ? "no corpus media" : null);

        problems.Should().BeEmpty();
        excused.Should().ContainSingle().Which.Should().Contain("RunTimelinePlannerTests.Another").And.Contain("EEEEEEEEEEEE").And.Contain("no corpus media");
    }

    [Fact]
    public void A_test_a_filter_left_out_neither_fails_nor_is_reported_as_skipped()
    {
        IReadOnlyDictionary<string, string> goldens = new Dictionary<string, string>
        {
            ["FFFFFFFFFFFFFFFF"] = "RunTimelinePlannerTests.A_test",
            ["GGGGGGGGGGGGGGGG"] = "CaptionsRenderTests.Karaoke"
        };

        (IReadOnlyList<string> problems, IReadOnlyList<string> excused) = PlanEquivalence.Check(
            goldens, new HashSet<string>(), new HashSet<string> { "CaptionsRenderTests.Karaoke" }, Methods, NotSkipped);

        problems.Should().ContainSingle().Which.Should().Contain("GGGGGGGGGGGG");
        excused.Should().BeEmpty();
    }
}
