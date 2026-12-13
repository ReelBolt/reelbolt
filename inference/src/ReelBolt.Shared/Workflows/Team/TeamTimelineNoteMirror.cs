using ReelBolt.Shared.Workflows.RunTimeline.Tools;

namespace ReelBolt.Shared.Workflows.Team;

internal sealed class TeamTimelineNoteMirror(ITeamSession team) : ITimelineNoteMirror
{
    public string? Prepare(string? to, string? kind, string? severity, out object? draft)
    {
        string? refusal = TeamNotes.Prepare(team, to, kind, severity, out TeamNoteDraft? prepared);
        draft = prepared;
        return refusal;
    }

    public void Mirror(object draft, string? anchor, string? text) => TeamNotes.Mirror(team, (TeamNoteDraft)draft, anchor, text);
}
