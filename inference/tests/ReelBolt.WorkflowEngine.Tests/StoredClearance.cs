using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows.RunTimeline;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>What a test that renders a document it built by hand uses: the clearance of a STORED timeline, from an edit_timelines row made for it.</summary>
internal static class StoredClearance
{
    public static CensorClearance For(EditTimeline document) =>
        CensorClearance.ForStoredTimeline(new EditTimelineEntity { Id = document.Id, ProjectId = document.ProjectId, Name = document.Name }, document);
}
