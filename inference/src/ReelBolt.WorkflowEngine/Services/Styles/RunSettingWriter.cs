using ReelBolt.Shared.Briefs;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.Apps;
using ReelBolt.WorkflowEngine.Services.Briefs;

namespace ReelBolt.WorkflowEngine.Services.Styles;

/// <summary>
/// The start check's view of a run's own choices, made from the compile's real override writers (the run brief's, then the run style's)
/// rather than a reading of them: the open members a writer changes on a step's config are the ones the run sets.
/// </summary>
public static class RunSettingWriter
{
    /// <summary>The context for <paramref name="execution"/> whose settings are exactly what the compile's writers change.</summary>
    public static RunSettingContext For(WorkflowExecution execution, StoredRunBrief? brief)
    {
        bool forces = RunStyleOverrides.FormatOverride(execution) is not null || RunStyleOverrides.OutputResolutionOf(execution) is not null;
        return new RunSettingContext(RunStyleOverrides.Style(execution)?.Config, brief, forces, RunStyleOverrides.FormatOverride(execution))
        {
            OverrideWriter = config => Written(config, execution, brief)
        };
    }

    private static IReadOnlyList<(string Member, RunSettingContext.Source From)> Written(
        VideoCompileStepConfig config, WorkflowExecution execution, StoredRunBrief? brief)
    {
        RunBriefState? state = brief is null ? null : new RunBriefState(brief);
        VideoCompileStepConfig afterBrief = RunBriefOverrides.ApplyToCompile(config, state);
        VideoCompileStepConfig afterStyle = RunStyleOverrides.ApplyToCompile(afterBrief, execution, out _);

        HashSet<string> before = [.. VideoCompileParityInventory.MembersSet(config)];
        List<(string, RunSettingContext.Source)> written = [];
        foreach (string member in VideoCompileParityInventory.OpenOnly(VideoCompileParityInventory.MembersSet(afterBrief).Where(m => !before.Contains(m))))
            written.Add((member, RunSettingContext.Source.Brief));

        HashSet<string> afterBriefSet = [.. VideoCompileParityInventory.MembersSet(afterBrief)];
        bool pace = RunStyleOverrides.BriefPace(execution) is not null;
        foreach (string member in VideoCompileParityInventory.OpenOnly(VideoCompileParityInventory.MembersSet(afterStyle).Where(m => !afterBriefSet.Contains(m) && !before.Contains(m))))
        {
            // The pace fills the dynamic edit and the transitions it needs; those come from the brief when it carries the pace.
            bool fromPace = pace && member is nameof(VideoCompileStepConfig.Dynamics) or nameof(VideoCompileStepConfig.TransitionPolicy);
            bool fromFormat = member is nameof(VideoCompileStepConfig.OutputFormat) or nameof(VideoCompileStepConfig.OutputFit);
            written.Add((member, fromFormat ? RunSettingContext.Source.Format : fromPace ? RunSettingContext.Source.Brief : RunSettingContext.Source.Style));
        }

        return written;
    }
}
