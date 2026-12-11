#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.Apps;
using ReelBolt.Shared.Workflows.RunTimeline;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>Every branch shape converts onto the new engine: each compile that runs on a path films through its own render, as many films as the compile made.</summary>
public class CompileBranchShapesConversionTests
{
    private const string CompileConfig = """{"version":1,"decision":{"from":"Previous"},"analysisStepOrder":1}""";

    private static readonly Guid DefinitionId = Guid.NewGuid();

    private static WorkflowStep Step(int order, StepType type, string label, Action<WorkflowStep>? edit = null)
    {
        WorkflowStep step = new()
        {
            Id = Guid.NewGuid(),
            WorkflowDefinitionId = DefinitionId,
            AgentDefinitionId = Guid.NewGuid(),
            StepOrder = order,
            StepType = type,
            Label = label,
            PlanConfigJson = type == StepType.VideoCompile ? CompileConfig : null
        };
        edit?.Invoke(step);
        return step;
    }

    private static List<WorkflowStep> Walk(IReadOnlyList<WorkflowStep> steps, Func<WorkflowStep, bool> takeTrue, int reviewLoops = 0)
    {
        List<WorkflowStep> ordered = [.. steps.OrderBy(s => s.StepOrder)];
        List<WorkflowStep> visited = [];
        int at = 0, loops = reviewLoops;
        while (at < ordered.Count)
        {
            WorkflowStep step = ordered[at];
            visited.Add(step);
            if (visited.Count > 200)
                throw new InvalidOperationException("a run that never ends");
            if (step.StepType == StepType.Conditional)
            {
                string? branch = takeTrue(step) ? step.TrueBranchStepOrder : step.FalseBranchStepOrder;
                if (string.Equals(branch, "end", StringComparison.OrdinalIgnoreCase))
                    break;
                at = int.TryParse(branch, out int order) && ordered.FindIndex(x => x.StepOrder == order) is var found and >= 0 ? found : at + 1;
            }
            else if (step.StepType == StepType.ReviewLoop && loops-- > 0)
            {
                at = ordered.FindIndex(x => x.StepOrder == step.LoopTargetStepOrder);
            }
            else
            {
                at++;
            }
        }

        return visited;
    }

    private static List<WorkflowStep> Converted(string? key, List<WorkflowStep> steps, out NewEngine.Assessment assessment)
    {
        assessment = NewEngine.Assess(key, steps);
        assessment.UnreadableConfig.Should().BeFalse("no branch shape is declined");
        NewEngine.CheckStart(false, key, steps).Should().BeNull();
        NewEngine.Apply(assessment, steps, Guid.NewGuid()).Should().BeTrue();
        steps.Should().NotContain(s => s.StepType == StepType.VideoCompile);
        steps.Select(s => s.StepOrder).Should().Equal(Enumerable.Range(1, steps.Count));
        return steps;
    }

    private static IReadOnlyList<Guid>? ScopeOf(WorkflowStep render) =>
        JsonNode.Parse(render.TimelineRenderConfigJson!)!["scopeStepIds"]?.AsArray().Select(n => Guid.Parse(n!.GetValue<string>())).ToList();

    private static void EachRenderFilmsTheCompileDirectlyBeforeIt(List<WorkflowStep> path, List<WorkflowStep> run, bool scoped)
    {
        for (int i = 0; i < path.Count; i++)
        {
            if (path[i].StepType != StepType.TimelineRender)
                continue;
            WorkflowStep compile = path[i - 1];
            RenderPlanStep.Is(compile).Should().BeTrue("a render directly follows the compile it films");
            IReadOnlyList<Guid>? scope = ScopeOf(path[i]);
            if (!scoped)
            {
                scope.Should().BeNull("a run whose compiles never share a path renders the whole run timeline");
                continue;
            }

            scope.Should().HaveCount(2);
            scope!.Should().Contain(compile.Id);
            WorkflowStep resolve = run.Single(s => s.Id == scope.Single(id => id != compile.Id));
            RenderPlanStep.IsCutOnly(resolve).Should().BeTrue("the other scope step is the compile's cut-only resolve");
            resolve.StepOrder.Should().Be(compile.StepOrder - 1);
        }
    }

    [Fact]
    public void A_compile_after_a_compile_on_one_path_films_each_through_its_own_scoped_render()
    {
        List<WorkflowStep> original =
        [
            Step(1, StepType.VideoAnalyze, "Analyze"),
            Step(2, StepType.Agent, "Decide"),
            Step(3, StepType.VideoCompile, "First film"),
            Step(4, StepType.VideoCompile, "Second film"),
        ];
        int films = Walk(original, _ => true).Count(s => s.StepType == StepType.VideoCompile);

        List<WorkflowStep> run = Converted(null, original, out NewEngine.Assessment assessment);

        assessment.Custom.Should().BeTrue();
        List<WorkflowStep> path = Walk(run, _ => true);
        path.Count(s => s.StepType == StepType.TimelineRender).Should().Be(films).And.Be(2);
        EachRenderFilmsTheCompileDirectlyBeforeIt(path, run, scoped: true);
        List<Guid> scopes = [.. path.Where(s => s.StepType == StepType.TimelineRender).SelectMany(s => ScopeOf(s)!)];
        scopes.Should().OnlyHaveUniqueItems("each film's scope is its own pair");
    }

    [Fact]
    public void A_conditional_that_jumps_to_the_step_after_a_compile_skips_the_compile_and_its_render_together()
    {
        List<WorkflowStep> original =
        [
            Step(1, StepType.VideoAnalyze, "Analyze"),
            Step(2, StepType.Conditional, "Film it?", s => { s.ConditionExpression = "input.film"; s.TrueBranchStepOrder = "3"; s.FalseBranchStepOrder = "4"; }),
            Step(3, StepType.VideoCompile, "Film"),
            Step(4, StepType.Agent, "Wrap up"),
        ];
        int filmed = Walk(original, _ => true).Count(s => s.StepType == StepType.VideoCompile);
        int skipped = Walk(original, _ => false).Count(s => s.StepType == StepType.VideoCompile);
        filmed.Should().Be(1);
        skipped.Should().Be(0);

        List<WorkflowStep> run = Converted(null, original, out _);

        List<WorkflowStep> filmedPath = Walk(run, _ => true);
        filmedPath.Count(s => s.StepType == StepType.TimelineRender).Should().Be(filmed);
        EachRenderFilmsTheCompileDirectlyBeforeIt(filmedPath, run, scoped: false);
        List<WorkflowStep> skippedPath = Walk(run, _ => false);
        skippedPath.Count(s => s.StepType == StepType.TimelineRender).Should().Be(skipped);
        skippedPath.Count(RenderPlanStep.Is).Should().Be(0, "the jump lands after the render, not on it");
        skippedPath.Count(RenderPlanStep.IsCutOnly).Should().Be(0);
        skippedPath.Last().Label.Should().Be("Wrap up");
    }

    [Fact]
    public void A_review_loop_that_loops_to_the_step_after_a_compile_films_once_and_repeats_only_what_follows()
    {
        List<WorkflowStep> original =
        [
            Step(1, StepType.VideoAnalyze, "Analyze"),
            Step(2, StepType.VideoCompile, "Film"),
            Step(3, StepType.Agent, "Check"),
            Step(4, StepType.ReviewLoop, "Review", s => { s.LoopTargetStepOrder = 3; s.MaxIterations = 3; s.MinScore = 8; }),
        ];
        int films = Walk(original, _ => true, reviewLoops: 2).Count(s => s.StepType == StepType.VideoCompile);
        films.Should().Be(1);

        List<WorkflowStep> run = Converted(null, original, out _);

        List<WorkflowStep> path = Walk(run, _ => true, reviewLoops: 2);
        path.Count(s => s.StepType == StepType.TimelineRender).Should().Be(films);
        path.Count(s => s.Label == "Check").Should().Be(3);
        EachRenderFilmsTheCompileDirectlyBeforeIt(path, run, scoped: false);
    }

    [Fact]
    public void A_review_loop_that_loops_back_over_a_compile_films_it_again_each_pass()
    {
        List<WorkflowStep> original =
        [
            Step(1, StepType.Agent, "Decide"),
            Step(2, StepType.VideoCompile, "Film"),
            Step(3, StepType.ReviewLoop, "Review", s => { s.LoopTargetStepOrder = 1; s.MaxIterations = 3; s.MinScore = 8; }),
        ];
        int films = Walk(original, _ => true, reviewLoops: 2).Count(s => s.StepType == StepType.VideoCompile);
        films.Should().Be(3);

        List<WorkflowStep> run = Converted(null, original, out _);

        List<WorkflowStep> path = Walk(run, _ => true, reviewLoops: 2);
        path.Count(s => s.StepType == StepType.TimelineRender).Should().Be(films);
        EachRenderFilmsTheCompileDirectlyBeforeIt(path, run, scoped: false);
    }

    [Theory]
    [InlineData("video-derush-edit")]
    [InlineData(WorkflowTemplateCatalog.TestimonialReelTemplateKey)]
    public void The_shipped_footage_recipes_that_were_declined_convert_and_film_as_often_as_their_compiles_did(string key)
    {
        WorkflowTemplateDefinition template = WorkflowTemplateCatalog.GetByKey(key)!;
        List<WorkflowStep> original = RecipeSteps.Of(template);
        Dictionary<Guid, AgentType> agents = original.Zip(template.Steps, (s, t) => (s.AgentDefinitionId, t.AgentType)).ToDictionary(x => x.AgentDefinitionId, x => x.AgentType);
        NewEngine.Assess(key, original, agents).UnreadableConfig.Should().BeFalse();
        int[] loops = [0, 1, 2];
        int[] filmsPerLoops = [.. loops.Select(l => Walk(original, _ => true, l).Count(s => s.StepType == StepType.VideoCompile))];

        List<WorkflowStep> run = RecipeSteps.Of(template);
        NewEngine.Assessment assessment = NewEngine.Assess(key, run, agents);
        NewEngine.Apply(assessment, run, Guid.NewGuid()).Should().BeTrue();

        run.Should().NotContain(s => s.StepType == StepType.VideoCompile);
        for (int i = 0; i < loops.Length; i++)
        {
            List<WorkflowStep> path = Walk(run, _ => true, loops[i]);
            path.Count(s => s.StepType == StepType.TimelineRender).Should().Be(filmsPerLoops[i], $"{loops[i]} review loops");
            EachRenderFilmsTheCompileDirectlyBeforeIt(path, run, scoped: true);
        }
    }

    [Fact]
    public void A_recipe_with_one_compile_keeps_its_render_config_without_a_scope_member()
    {
        List<WorkflowStep> run = Converted(null,
        [
            Step(1, StepType.VideoAnalyze, "Analyze"),
            Step(2, StepType.VideoCompile, "Film"),
        ], out _);

        run.Single(s => s.StepType == StepType.TimelineRender).TimelineRenderConfigJson.Should().NotContain("scopeStepIds");
    }
}
