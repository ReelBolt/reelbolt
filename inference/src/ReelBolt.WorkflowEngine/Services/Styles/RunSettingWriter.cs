using ReelBolt.Shared.Briefs;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows.Apps;

namespace ReelBolt.WorkflowEngine.Services.Styles;

/// <summary>The start check's view of a run's own choices, read from the run's style, output format and brief.</summary>
public static class RunSettingWriter
{
    /// <summary>The context for <paramref name="execution"/>.</summary>
    public static RunSettingContext For(WorkflowExecution execution, StoredRunBrief? brief)
    {
        bool forces = RunStyleOverrides.FormatOverride(execution) is not null || RunStyleOverrides.OutputResolutionOf(execution) is not null;
        return new RunSettingContext(RunStyleOverrides.Style(execution)?.Config, brief, forces, RunStyleOverrides.FormatOverride(execution));
    }
}
