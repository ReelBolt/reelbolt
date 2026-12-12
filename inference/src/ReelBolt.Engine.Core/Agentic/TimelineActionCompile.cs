using System.Text.Json;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Editing.Proposals;
using ReelBolt.Shared.Workflows.RunTimeline;

namespace ReelBolt.Engine.Agentic;

/// <summary>
/// The pure compile of staged timeline actions into the review groups a person accepts or rejects: the mapper, the special
/// kinds and the shared proposal compiler, in the one order the hosted engine uses. A hosted host may pass a fallback for the
/// kinds whose compile needs its analysis service; it runs in the same action position so the group order stays identical.
/// </summary>
public static class TimelineActionCompile
{
    public static (List<TimelineProposalGroup> Groups, List<string> Rejected) Compile(
        IReadOnlyList<TimelineBatch> batches, EditTimeline document, EditProposalView view, double fps,
        Func<TimelineAction, (EditProposalGroup? Group, string? Why)?>? hosted = null)
    {
        (List<EditProposalAction> actions, _) = TimelineActionMapper.Map(batches);
        (List<EditProposalAction> keepActions, List<string> keepRejected) = TimelineActionMapper.KeepLines(batches, view);
        actions.AddRange(keepActions);
        List<TimelineProposalGroup> groups = [];
        List<string> rejected = [.. keepRejected];

        foreach (TimelineAction action in batches.SelectMany(b => b.Actions))
        {
            (EditProposalGroup? group, string? why) = action.Kind switch
            {
                TimelineActionKind.PlaceMusic => TimelineActionCompiler.CompilePlaceMusic(action, document, view, fps),
                TimelineActionKind.AddGraphicAsset => TimelineActionCompiler.CompileAddGraphicAsset(action, document, view, fps),
                TimelineActionKind.AddMove => TimelineActionCompiler.CompileAddMove(action, document, view, fps),
                TimelineActionKind.AddRamp => TimelineActionCompiler.CompileAddRamp(action, document, view, fps),
                TimelineActionKind.AddFlash => TimelineActionCompiler.CompileAddFlash(action, document, view, fps),
                TimelineActionKind.ApplyRegionEffect => TimelineActionCompiler.CompileApplyRegionEffect(action, document, view),
                TimelineActionKind.PinScreen => TimelinePinScreen.CompilePinScreen(action, document, view, fps),
                _ => hosted?.Invoke(action) ?? (null, null)
            };
            if (why is not null) rejected.Add(why);
            else if (group is not null) groups.Add(ToProposalGroup(group));
        }

        foreach (IGrouping<string, EditProposalAction> byAgent in actions.GroupBy(a => AgentFor(a.Kind)))
        {
            EditProposal proposal = EditProposalCompiler.Compile(
                document, byAgent.Key, new EditProposalOutput { Actions = [.. byAgent] }, view, fps, Guid.NewGuid);
            groups.AddRange(proposal.Groups.Select(ToProposalGroup));
            rejected.AddRange(proposal.Rejected);
        }

        return (groups, rejected);
    }

    private static TimelineProposalGroup ToProposalGroup(EditProposalGroup group) => new(
        group.Label,
        JsonSerializer.SerializeToElement(group.Ops, EditTimelineJson.Options),
        group.TouchedItemIds,
        group.TouchesUserOwned,
        group.Reason,
        group.Cuts is { Count: > 0 } ? [.. group.Cuts.Select(c => new TimelineProposalCut(c.ItemId, c.StartSec, c.EndSec))] : null);

    private static string AgentFor(string kind) => kind switch
    {
        "remove" or "keepLines" => EditProposalAgents.Recut,
        "addTitle" => EditProposalAgents.Graphics,
        "setLook" => EditProposalAgents.Grade,
        "addSfx" => EditProposalAgents.Sfx,
        _ => EditProposalAgents.Review
    };
}
