using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.Shared.Workflows.RunTimeline.Tools;
using ReelBolt.Shared.Workflows.Team;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Team;

public class TimelineNoteMirrorSeamTests
{
    private static readonly IReadOnlySet<TimelineLane> AllLanes = new HashSet<TimelineLane>(Enum.GetValues<TimelineLane>());

    [Fact]
    public async Task A_timeline_note_in_a_team_turn_lands_on_that_sessions_board_only()
    {
        // Given a team turn on the editor session and another session that is not running
        TeamSessionTests.FakeSession editor = new();
        TeamSessionTests.FakeSession other = new();
        EditorScratchTimelineHost host = new(Guid.NewGuid(), "Agent", AllLanes);
        string answer;

        // When the agent adds a note to the sound seat
        using (TimelineStepAmbient.Enter(host))
        using (TeamSessionAmbient.Enter(editor))
            answer = await new TimelineAgentTools().AddNote("lower the music", null, null, to: "sound", kind: "request", severity: "should");

        // Then exactly one note is on the running session's board and none on the other
        Assert.Contains("\"ok\":true", answer);
        TeamNote note = Assert.Single(editor.Board.Notes);
        Assert.Equal("sound", note.Addressee);
        Assert.Equal(TeamNoteKind.Request, note.Kind);
        Assert.Equal(TeamNoteSeverity.Should, note.Severity);
        Assert.Empty(other.Board.Notes);
    }

    [Fact]
    public async Task A_refused_team_note_writes_nothing_to_the_timeline_or_the_board()
    {
        // Given a team turn
        TeamSessionTests.FakeSession editor = new();
        EditorScratchTimelineHost host = new(Guid.NewGuid(), "Agent", AllLanes);
        string answer;

        // When the note names an unknown kind
        using (TimelineStepAmbient.Enter(host))
        using (TeamSessionAmbient.Enter(editor))
            answer = await new TimelineAgentTools().AddNote("lower the music", to: "sound", kind: "gossip");

        // Then it is refused and the board stays empty
        Assert.Contains("unknown_kind", answer);
        Assert.DoesNotContain("\"ok\":true", answer);
        Assert.Empty(editor.Board.Notes);
    }

    [Fact]
    public async Task A_team_note_whose_timeline_write_is_refused_stays_off_the_board()
    {
        // Given a team turn on a host that refuses every write
        TeamSessionTests.FakeSession editor = new();
        RefusingHost host = new();
        string answer;

        // When the agent adds a note
        using (TimelineStepAmbient.Enter(host))
        using (TeamSessionAmbient.Enter(editor))
            answer = await new TimelineAgentTools().AddNote("lower the music", to: "sound", kind: "request");

        // Then the answer is not ok and the board stays empty
        Assert.DoesNotContain("\"ok\":true", answer);
        Assert.Empty(editor.Board.Notes);
    }

    [Fact]
    public async Task A_suspended_team_session_leaves_the_note_a_plain_timeline_note()
    {
        // Given a team turn whose session is suspended
        TeamSessionTests.FakeSession editor = new();
        EditorScratchTimelineHost host = new(Guid.NewGuid(), "Agent", AllLanes);
        string answer;

        // When the agent adds a note
        using (TimelineStepAmbient.Enter(host))
        using (TeamSessionAmbient.Enter(editor))
        using (TeamSessionAmbient.Suspend())
            answer = await new TimelineAgentTools().AddNote("plain", to: "sound", kind: "gossip");

        // Then the team words are ignored and the board stays empty
        Assert.Contains("\"ok\":true", answer);
        Assert.Empty(editor.Board.Notes);
    }

    [Fact]
    public async Task Outside_a_team_the_note_is_a_plain_timeline_note()
    {
        // Given no team session
        EditorScratchTimelineHost host = new(Guid.NewGuid(), "Agent", AllLanes);
        string answer;

        // When the agent adds a note with team words
        using (TimelineStepAmbient.Enter(host))
            answer = await new TimelineAgentTools().AddNote("plain", to: "sound", kind: "gossip");

        // Then the note is written
        Assert.Contains("\"ok\":true", answer);
    }

    private sealed class RefusingHost : ITimelineHost
    {
        public Guid StepId { get; } = Guid.NewGuid();
        public string AgentName => "Agent";
        public IReadOnlySet<TimelineLane>? WritableLanes => AllLanes;
        public bool TryReserveAction(int count = 1) => true;
        public Task<long> HeadRevisionAsync(CancellationToken ct) => Task.FromResult(0L);

        public Task<TimelineCommitResult> CommitAsync(IReadOnlyList<TimelineAction> actions, long baseRevision, CancellationToken ct) =>
            Task.FromResult(TimelineCommitResult.Refused(TimelineRefusalReason.LaneNotWritable, 0));

        public Task<IReadOnlyList<TimelineBatch>> ListBatchesAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<TimelineBatch>>([]);
    }
}
