using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using ReelBolt.Inference.Api.Controllers.Dto;
using ReelBolt.Inference.Api.Services.Workflows;
using ReelBolt.Shared.Briefs;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.Apps;
using ReelBolt.Shared.Workflows.Lint;
using ReelBolt.WorkflowEngine.Tests.Workflows.Lint;
using Xunit;
using static ReelBolt.WorkflowEngine.Tests.AppInputs.AppInputsTestKit;

namespace ReelBolt.WorkflowEngine.Tests.AppInputs;

/// <summary>
/// The app-input run gate and the linter judge only the steps the chosen values can reach: a step on the branch a
/// Conditional rules out never runs, so what its hidden input binds to it is no reason to refuse (music-or-sound-effect).
/// </summary>
public class AppInputInactiveBranchTests
{
    private static readonly string[] AppInputRules = ["WL028", "WL029", "WL030", "WL031", "WL032", "WL033"];

    private static IReadOnlyList<WorkflowStep> StepsOf(WorkflowTemplateDefinition template) =>
        [.. AppBindingStep.FromTemplate(template).Select(s =>
        {
            WorkflowStep step = new()
            {
                Id = Guid.NewGuid(),
                StepOrder = s.StepOrder,
                StepType = s.StepType,
                ConditionExpression = s.ConditionExpression,
                TrueBranchStepOrder = s.TrueBranchStepOrder,
                FalseBranchStepOrder = s.FalseBranchStepOrder,
                LoopTargetStepOrder = s.LoopTargetStepOrder,
                Label = s.Name,
                AgentDefinitionId = Guid.NewGuid()
            };
            AppBindingStep.SetConfigJson(step, s.ConfigJson);
            return step;
        })];

    private static async Task<IReadOnlyList<LintFinding>> LintAsync(AppManifest manifest, IReadOnlyList<WorkflowStep> steps, RunBrief? brief)
    {
        LintKit.FakeFacts facts = new();
        WorkflowLinter linter = new(new LintKit.FixedFactsSource(facts));
        WorkflowLintReport report = await linter.LintAsync(
            new WorkflowLintRequest(Guid.NewGuid(), Guid.NewGuid(), steps, brief, null, facts, manifest), CancellationToken.None);
        return report.Findings;
    }

    private static WorkflowTemplateDefinition MusicOrSfx() =>
        WorkflowTemplateCatalog.GetAll().Single(t => t.Key == WorkflowTemplatePresets.MusicOrSoundEffectKey);

    [Theory]
    [InlineData("Music", "musicPrompt")]
    [InlineData("SoundEffect", "sfxPrompt")]
    public async Task Music_or_sound_effect_passes_the_gate_and_the_lint_for_either_kind(string kind, string promptId)
    {
        WorkflowTemplateDefinition template = MusicOrSfx();
        IReadOnlyList<WorkflowStep> steps = StepsOf(template);
        Dictionary<string, JsonElement> values = Values(("kind", $"\"{kind}\""), (promptId, "\"a calm tune\""));

        AppInputGateResult gate = AppInputValueValidator.Evaluate(template.AppManifest, steps, values, null);
        gate.Refused.Should().BeFalse(gate.Message);

        IReadOnlyList<LintFinding> findings = await LintAsync(template.AppManifest!, steps, new RunBrief(Inputs: values));
        findings.Where(f => f.Severity == LintSeverity.Error && AppInputRules.Contains(f.RuleId)).Should().BeEmpty();
    }

    [Fact]
    public async Task Music_or_sound_effect_lint_without_a_brief_has_no_WL029()
    {
        WorkflowTemplateDefinition template = MusicOrSfx();
        IReadOnlyList<LintFinding> findings = await LintAsync(template.AppManifest!, StepsOf(template), null);
        findings.Rule("WL029").Should().BeEmpty();
    }

    [Fact]
    public void A_validator_crash_on_a_reachable_step_still_refuses_the_run()
    {
        AppManifest app = Manifest(Input("prompt", "longText", "Prompt"));
        const string config = """{"kind":"Music","prompt":"{{input.prompt}}","durationSec":30,"takes":1,"maxSpendCredits":1500,"registerProjectFile":true}""";

        AppInputGateResult crashed = AppInputValueValidator.Evaluate(app, [AudioStep(1, config)], Values(("prompt", "\"ok\"")), null,
            saveValidate: _ => throw new InvalidOperationException("boom"));
        crashed.Refused.Should().BeTrue();
    }

    [Fact]
    public void A_reachable_step_the_bound_values_break_is_refused_but_the_same_error_on_a_ruled_out_step_is_not()
    {
        AppManifest app = Manifest(Input("go", "toggle", "Go", def: "true"), Input("prompt", "longText", "Prompt"));
        WorkflowStep decide = new()
        {
            Id = Guid.NewGuid(),
            StepOrder = 1,
            StepType = StepType.Conditional,
            AgentDefinitionId = Guid.NewGuid(),
            ConditionExpression = "input.go == true",
            TrueBranchStepOrder = "2",
            FalseBranchStepOrder = "3"
        };
        const string config = """{"kind":"Music","prompt":"{{input.prompt}}","durationSec":30,"takes":1,"maxSpendCredits":1500,"registerProjectFile":true}""";
        IReadOnlyList<WorkflowStep> steps = [decide, AudioStep(2, config), AudioStep(3, config)];

        // The injected validator errors only for a bound step whose prompt is empty (the step the value broke).
        IReadOnlyList<string> Validate(IEnumerable<CreateWorkflowStepRequest> requests) =>
            [.. requests.Where(r => r.AudioGenerateConfigJson is { } c && c.Contains("\"prompt\":\"\"", StringComparison.Ordinal))
                .Select(r => $"Step {r.StepOrder} (AudioGenerate): prompt is required")];

        Dictionary<string, JsonElement> blank = Values(("go", "true"), ("prompt", "\"\""));
        AppInputGateResult onReach = AppInputValueValidator.Evaluate(app, steps, blank, null, saveValidate: Validate);
        onReach.Refused.Should().BeTrue("step 2 is reached and its bound prompt is empty");
        onReach.Code.Should().Be(AppInputValueProblem.Invalid);

        // Swap the branches: go=true now runs step 3 only, so the broken step 2 is ruled out.
        WorkflowStep decideEnd = new()
        {
            Id = Guid.NewGuid(),
            StepOrder = 1,
            StepType = StepType.Conditional,
            AgentDefinitionId = Guid.NewGuid(),
            ConditionExpression = "input.go == true",
            TrueBranchStepOrder = "3",
            FalseBranchStepOrder = "2"
        };
        AppInputGateResult offReach = AppInputValueValidator.Evaluate(app, [decideEnd, AudioStep(2, config), AudioStep(3, """{"kind":"Music","prompt":"fine","durationSec":30,"takes":1,"maxSpendCredits":1500,"registerProjectFile":true}""")],
            Values(("go", "true"), ("prompt", "\"\"")), null, saveValidate: Validate);
        offReach.Refused.Should().BeFalse("step 2 is ruled out by go=true; only step 3 runs");
    }

    [Fact]
    public void A_ruled_out_step_after_a_step_with_output_is_still_judged_because_the_engine_reads_that_output()
    {
        AppManifest app = Manifest(Input("go", "toggle", "Go", def: "true"), Input("prompt", "longText", "Prompt"));
        const string broken = """{"kind":"Music","prompt":"{{input.prompt}}","durationSec":30,"takes":1,"maxSpendCredits":1500,"registerProjectFile":true}""";
        const string fine = """{"kind":"Music","prompt":"fine","durationSec":30,"takes":1,"maxSpendCredits":1500,"registerProjectFile":true}""";
        WorkflowStep decide = new()
        {
            Id = Guid.NewGuid(),
            StepOrder = 2,
            StepType = StepType.Conditional,
            AgentDefinitionId = Guid.NewGuid(),
            ConditionExpression = "input.go == true",
            TrueBranchStepOrder = "4",
            FalseBranchStepOrder = "3"
        };
        IReadOnlyList<WorkflowStep> steps = [AudioStep(1, fine), decide, AudioStep(3, broken), AudioStep(4, fine)];

        IReadOnlyList<string> Validate(IEnumerable<CreateWorkflowStepRequest> requests) =>
            [.. requests.Where(r => r.AudioGenerateConfigJson is { } c && c.Contains("\"prompt\":\"\"", StringComparison.Ordinal))
                .Select(r => $"Step {r.StepOrder} (AudioGenerate): prompt is required")];

        AppInputGateResult gate = AppInputValueValidator.Evaluate(app, steps, Values(("go", "true"), ("prompt", "\"\"")), null, saveValidate: Validate);
        gate.Refused.Should().BeTrue("step 1 produces output, so the engine may take either branch of step 2");
    }

    private static IReadOnlyList<string> EmptyPromptErrors(IEnumerable<CreateWorkflowStepRequest> requests) =>
        [.. requests.Where(r => r.AudioGenerateConfigJson is { } c && c.Contains("\"prompt\":\"\"", StringComparison.Ordinal))
            .Select(r => $"Step {r.StepOrder} (AudioGenerate): prompt is required")];

    private const string BrokenAudio = """{"kind":"Music","prompt":"{{input.prompt}}","durationSec":30,"takes":1,"maxSpendCredits":1500,"registerProjectFile":true}""";
    private const string FineAudio = """{"kind":"Music","prompt":"fine","durationSec":30,"takes":1,"maxSpendCredits":1500,"registerProjectFile":true}""";

    private static WorkflowStep Cond(int order, string whenTrue, string whenFalse) => new()
    {
        Id = Guid.NewGuid(),
        StepOrder = order,
        StepType = StepType.Conditional,
        AgentDefinitionId = Guid.NewGuid(),
        ConditionExpression = "input.go == true",
        TrueBranchStepOrder = whenTrue,
        FalseBranchStepOrder = whenFalse
    };

    [Fact]
    public void A_review_loop_aimed_at_a_leading_conditional_keeps_the_ruled_out_branch_judged()
    {
        AppManifest app = Manifest(Input("go", "toggle", "Go", def: "true"), Input("prompt", "longText", "Prompt"));
        WorkflowStep loop = new()
        {
            Id = Guid.NewGuid(),
            StepOrder = 5,
            StepType = StepType.ReviewLoop,
            AgentDefinitionId = Guid.NewGuid(),
            LoopTargetStepOrder = 1
        };
        IReadOnlyList<WorkflowStep> steps = [Cond(1, "3", "2"), AudioStep(2, BrokenAudio), AudioStep(3, FineAudio), AudioStep(4, FineAudio), loop];

        AppInputGateResult gate = AppInputValueValidator.Evaluate(app, steps, Values(("go", "true"), ("prompt", "\"\"")), null, saveValidate: EmptyPromptErrors);
        gate.Refused.Should().BeTrue("the loop re-enters step 1 with the reviewer's output");
    }

    [Fact]
    public void A_later_conditional_branching_back_to_a_leading_conditional_keeps_the_ruled_out_branch_judged()
    {
        AppManifest app = Manifest(Input("go", "toggle", "Go", def: "true"), Input("prompt", "longText", "Prompt"));
        IReadOnlyList<WorkflowStep> steps = [Cond(1, "3", "2"), AudioStep(2, BrokenAudio), AudioStep(3, FineAudio), Cond(4, "end", "1")];

        AppInputGateResult gate = AppInputValueValidator.Evaluate(app, steps, Values(("go", "true"), ("prompt", "\"\"")), null, saveValidate: EmptyPromptErrors);
        gate.Refused.Should().BeTrue("step 4 can send the run back to step 1 with the output of steps 2 and 3");
    }

    [Theory]
    [InlineData(" 1")]
    [InlineData("1 ")]
    [InlineData("+1")]
    public void A_back_branch_the_engine_still_parses_keeps_the_ruled_out_branch_judged(string target)
    {
        AppManifest app = Manifest(Input("go", "toggle", "Go", def: "true"), Input("prompt", "longText", "Prompt"));
        IReadOnlyList<WorkflowStep> steps = [Cond(1, "3", "2"), AudioStep(2, BrokenAudio), AudioStep(3, FineAudio), Cond(4, "end", target)];

        AppInputGateResult gate = AppInputValueValidator.Evaluate(app, steps, Values(("go", "true"), ("prompt", "\"\"")), null, saveValidate: EmptyPromptErrors);
        gate.Refused.Should().BeTrue();
    }

    [Fact]
    public void A_finish_here_conditional_stays_trusted_with_a_review_loop_in_the_workflow()
    {
        AppManifest app = Manifest(Input("go", "toggle", "Go", def: "true"), Input("prompt", "longText", "Prompt"));
        WorkflowStep finish = new()
        {
            Id = Guid.NewGuid(),
            StepOrder = 3,
            StepType = StepType.Conditional,
            AgentDefinitionId = Guid.NewGuid(),
            TrueBranchStepOrder = "end"
        };
        WorkflowStep loop = new()
        {
            Id = Guid.NewGuid(),
            StepOrder = 2,
            StepType = StepType.ReviewLoop,
            AgentDefinitionId = Guid.NewGuid(),
            LoopTargetStepOrder = 1
        };
        // 1 makes the output, 2 reviews it, 3 always ends the run, 4 (broken, bound to a hidden input) never runs.
        IReadOnlyList<WorkflowStep> steps = [AudioStep(1, FineAudio), loop, finish, AudioStep(4, BrokenAudio)];

        AppInputGateResult gate = AppInputValueValidator.Evaluate(app, steps, Values(("go", "true"), ("prompt", "\"\"")), null, saveValidate: EmptyPromptErrors);
        gate.Refused.Should().BeFalse(gate.Message);
    }

    [Fact]
    public void A_review_rerun_can_land_on_a_step_a_blank_conditional_before_the_loop_skipped()
    {
        AppManifest app = Manifest(Input("prompt", "longText", "Prompt"));
        WorkflowStep skip = new()
        {
            Id = Guid.NewGuid(),
            StepOrder = 2,
            StepType = StepType.Conditional,
            AgentDefinitionId = Guid.NewGuid(),
            TrueBranchStepOrder = "4"
        };
        WorkflowStep review = new()
        {
            Id = Guid.NewGuid(),
            StepOrder = 4,
            StepType = StepType.ReviewLoop,
            AgentDefinitionId = Guid.NewGuid(),
            LoopTargetStepOrder = 1
        };
        // The blank Conditional jumps over step 3, but a rerun planned at run time may restart from step 3.
        IReadOnlyList<WorkflowStep> steps = [AudioStep(1, FineAudio), skip, AudioStep(3, BrokenAudio), review];

        AppInputValueValidator.Evaluate(app, steps, Values(("prompt", "\"\"")), null, saveValidate: EmptyPromptErrors).Refused.Should().BeTrue();
    }

    [Fact]
    public void A_step_both_branches_skip_is_judged_when_a_reachable_review_loop_can_rerun_from_it()
    {
        AppManifest app = Manifest(Input("go", "toggle", "Go", def: "true"), Input("prompt", "longText", "Prompt"));
        WorkflowStep review = new()
        {
            Id = Guid.NewGuid(),
            StepOrder = 6,
            StepType = StepType.ReviewLoop,
            AgentDefinitionId = Guid.NewGuid(),
            LoopTargetStepOrder = 5
        };
        // 1 branches over 2 (broken, skipped by both sides: 3 and 4 are the targets), then 5 and the loop at 6.
        IReadOnlyList<WorkflowStep> steps = [Cond(1, "3", "4"), AudioStep(2, BrokenAudio), AudioStep(3, FineAudio), AudioStep(4, FineAudio), AudioStep(5, FineAudio), review];

        AppInputValueValidator.Evaluate(app, steps, Values(("go", "true"), ("prompt", "\"\"")), null, saveValidate: EmptyPromptErrors).Refused.Should().BeTrue();
    }

    private static WorkflowStep AudioStep(int order, string config) => new()
    {
        Id = Guid.NewGuid(),
        StepOrder = order,
        StepType = StepType.AudioGenerate,
        AgentDefinitionId = Guid.NewGuid(),
        AudioGenerateConfigJson = config
    };

    /// <summary>
    /// Every shipped template with an app manifest has at least one input combination (defaults, required inputs filled, and
    /// every value of each choice or switch a Conditional reads) that the run gate and the linter's app-input rules accept.
    /// </summary>
    [Fact]
    public async Task Every_shipped_app_has_a_passing_combination_for_every_value_of_each_input_a_conditional_reads()
    {
        List<string> stuck = [];
        int checkedApps = 0;
        foreach (WorkflowTemplateDefinition template in WorkflowTemplateCatalog.GetAll().Where(t => t.AppManifest?.Inputs is not null && !t.Hidden))
        {
            checkedApps++;
            IReadOnlyList<WorkflowStep> steps = StepsOf(template);
            (List<Dictionary<string, JsonElement>> combos, List<(string Id, List<JsonElement> Options)> deciders) = Combinations(template);
            HashSet<string> covered = [];
            bool anyPass = false;
            string last = "";
            foreach (Dictionary<string, JsonElement> values in combos)
            {
                // The real gate (a run start) and the estimate gate; the run gate may still ask for the media permission.
                AppInputGateResult real = AppInputValueValidator.Evaluate(template.AppManifest, steps, values, "notes");
                if (real.Refused && real.InputId != MediaEgressPermission.InputId)
                {
                    last = $"run gate {real.Code}: {real.Message}";
                    continue;
                }

                AppInputGateResult gate = AppInputValueValidator.Evaluate(template.AppManifest, steps, values, "notes", forEstimate: true);
                if (gate.Refused)
                {
                    last = $"gate {gate.Code}: {gate.Message}";
                    continue;
                }

                IReadOnlyList<LintFinding> findings = await LintAsync(template.AppManifest!, steps, new RunBrief(Inputs: values));
                LintFinding? bad = findings.FirstOrDefault(f => f.Severity == LintSeverity.Error && AppInputRules.Contains(f.RuleId));
                if (bad is not null)
                {
                    last = $"lint {bad.RuleId}: {bad.Message}";
                    continue;
                }

                anyPass = true;
                foreach ((string id, _) in deciders)
                    covered.Add($"{id}={values[id].GetRawText()}");
            }

            foreach ((string id, List<JsonElement> options) in deciders)
            {
                foreach (JsonElement option in options)
                {
                    if (!covered.Contains($"{id}={option.GetRawText()}"))
                        stuck.Add($"{template.Key}: {id}={option.GetRawText()} ({last})");
                }
            }

            if (!anyPass)
                stuck.Add($"{template.Key}: no passing combination ({last})");
        }

        checkedApps.Should().BeGreaterThan(0);
        stuck.Should().BeEmpty("every shipped app must be creatable and runnable for every value a Conditional reads");
    }

    private static (List<Dictionary<string, JsonElement>> Combos, List<(string Id, List<JsonElement> Options)> Deciders) Combinations(WorkflowTemplateDefinition template)
    {
        AppManifest manifest = template.AppManifest!;
        List<AppManifestInput> inputs = [.. (manifest.Inputs ?? []).Where(i => i.Kind == AppManifestVocabulary.KindInput && i.Id is not null)];
        Dictionary<string, JsonElement> baseValues = new(StringComparer.Ordinal);
        foreach (AppManifestInput input in inputs)
        {
            if (Sample(input) is { } sample)
                baseValues[input.Id!] = sample;
        }

        string conditions = string.Join(' ', template.Steps.Select(s => s.ConditionExpression).Where(c => c is not null));
        List<(string Id, List<JsonElement> Options)> deciders = [];
        foreach (AppManifestInput input in inputs.Where(i => conditions.Contains($"input.{i.Id}", StringComparison.Ordinal)))
        {
            List<JsonElement> options = input.Type switch
            {
                "toggle" => [J("true"), J("false")],
                _ => [.. (input.Options ?? []).Select(o => o.Value)]
            };
            if (options.Count > 0)
                deciders.Add((input.Id!, options));
        }

        IEnumerable<Dictionary<string, JsonElement>> product = [baseValues];
        foreach ((string id, List<JsonElement> options) in deciders)
        {
            product = product.SelectMany(v => options.Select(o => new Dictionary<string, JsonElement>(v, StringComparer.Ordinal) { [id] = o })).ToList();
        }

        return ([.. product], deciders);
    }

    private static JsonElement? Sample(AppManifestInput input)
    {
        if (input.Default is { } def && def.ValueKind != JsonValueKind.Null)
            return def;
        switch (input.Type)
        {
            case "shortText":
            case "longText":
                return input.Required == true ? J("\"sample text\"") : null;
            case "number":
            case "duration":
                if (input.Choices is { Count: > 0 })
                    return input.Choices[0];
                return input.Required == true || input.Min is not null ? J((input.Min ?? 1).ToString(System.Globalization.CultureInfo.InvariantCulture)) : null;
            case "choice":
                return input.Options is { Count: > 0 } ? input.Options[0].Value : null;
            case "toggle":
                return J("false");
            case "shape":
                return input.Required == true ? J("\"9:16\"") : null;
            default:
                return null;
        }
    }
}
