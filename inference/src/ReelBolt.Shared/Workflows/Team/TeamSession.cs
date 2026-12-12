using System.Text.RegularExpressions;
using ReelBolt.Shared.IntegrationEvents;
using ReelBolt.Shared.Workflows.RunTimeline.Tools;

namespace ReelBolt.Shared.Workflows.Team;

/// <summary>
/// What the team tools (and S09's <c>AddNote</c>) see of the running session: the board, who is speaking, the roster, and the three
/// things a tool may start (an ask, the end of the session, a published line). Lives in Shared so the Shared timeline tools can read it
/// without referencing the engine; the engine's session runner implements it.
/// </summary>
public interface ITeamSession
{
    TeamBoard Board { get; }
    TeamRoster Roster { get; }

    /// <summary>The seat whose turn it is.</summary>
    TeamSeat Self { get; }

    bool IsReviewer { get; }

    /// <summary>Takes one ask from the per-turn and per-session counts; false when either is spent.</summary>
    bool TryTakeAsk();

    /// <summary>Runs the asked seat's one read-only turn (no write tools, no ask tool) and returns its short reply, or null.</summary>
    Task<string?> AskAsync(TeamSeat seat, string question, CancellationToken ct);

    /// <summary>
    /// The lead puts one question to the customer. False when the run has no customer channel or the per-run count is spent. The team does not
    /// wait: it goes on with its stated assumption, and the answer arrives later as a direction.
    /// </summary>
    bool TryAskCustomer(string question);

    /// <summary>The lead's end of the session; the done rule decides whether it stands.</summary>
    void DeclareDone(string reason);

    void Publish(WorkflowTeamEventKind kind, string text);
}

/// <summary>
/// Carries "the member turn now running belongs to this team session" to its agent: nothing entered means no team tool is added and
/// a timeline note stays a plain timeline note.
/// </summary>
public static class TeamSessionAmbient
{
    private static readonly AsyncLocal<ITeamSession?> Current = new();

    public static ITeamSession? Session => Current.Value;

    public static IDisposable Enter(ITeamSession session)
    {
        ITeamSession? previous = Current.Value;
        Current.Value = session;
        return new Restore(previous, TimelineNoteMirrorAmbient.Enter(new TeamTimelineNoteMirror(session)));
    }

    /// <summary>Clears the session until the returned scope is disposed: an asked agent has no team tools, so it cannot ask back.</summary>
    public static IDisposable Suspend()
    {
        ITeamSession? previous = Current.Value;
        Current.Value = null;
        return new Restore(previous, TimelineNoteMirrorAmbient.Enter(null));
    }

    private static readonly AsyncLocal<bool> AskingNow = new();

    /// <summary>True while an asked teammate answers: its agent gets only read tools (no write, no ask, no metered looks).</summary>
    public static bool Asking => AskingNow.Value;

    /// <summary>The scope of one ask: the session is suspended (the asked agent has no team tools) and its tool list is cut to readers.</summary>
    public static IDisposable BeginAsk()
    {
        ITeamSession? previous = Current.Value;
        bool wasAsking = AskingNow.Value;
        Current.Value = null;
        AskingNow.Value = true;
        return new AskRestore(previous, wasAsking, TimelineNoteMirrorAmbient.Enter(null));
    }

    private sealed class Restore(ITeamSession? previous, IDisposable mirrorScope) : IDisposable
    {
        public void Dispose()
        {
            Current.Value = previous;
            mirrorScope.Dispose();
        }
    }

    private sealed class AskRestore(ITeamSession? previous, bool wasAsking, IDisposable mirrorScope) : IDisposable
    {
        public void Dispose()
        {
            Current.Value = previous;
            mirrorScope.Dispose();
            AskingNow.Value = wasAsking;
        }
    }
}

/// <summary>A validated team note: who it is for, its kind and its severity.</summary>
public sealed record TeamNoteDraft(TeamSeat To, TeamNoteKind Kind, TeamNoteSeverity Severity);

/// <summary>
/// S09's <c>AddNote</c> inside a team session also leaves a note on the board (docs "Four ways to communicate"). The optional words are
/// checked before anything is written; a refusal is a typed <c>{ok:false, error}</c> answer. Only the lead and the reviewer raise a blocker.
/// </summary>
public static partial class TeamNotes
{
    public static readonly IReadOnlyDictionary<string, TeamNoteKind> Kinds = new Dictionary<string, TeamNoteKind>(StringComparer.OrdinalIgnoreCase)
    {
        ["problem"] = TeamNoteKind.Problem,
        ["request"] = TeamNoteKind.Request,
        ["question"] = TeamNoteKind.Question,
        ["info"] = TeamNoteKind.Info
    };

    public static readonly IReadOnlyDictionary<string, TeamNoteSeverity> Severities = new Dictionary<string, TeamNoteSeverity>(StringComparer.OrdinalIgnoreCase)
    {
        ["blocker"] = TeamNoteSeverity.Blocker,
        ["should"] = TeamNoteSeverity.Should,
        ["idea"] = TeamNoteSeverity.Idea
    };

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9_.\-]*$")]
    private static partial Regex IdPattern();

    public static string RolesHint(ITeamSession s) =>
        string.Join(", ", s.Roster.Members.Select(m => m.Role).Concat(s.Roster.Reviewer is null ? [] : [s.Roster.Reviewer.Role]));

    /// <summary>Null on success (with <paramref name="draft"/> set), else the refusal answer as JSON text.</summary>
    public static string? Prepare(ITeamSession s, string? to, string? kind, string? severity, out TeamNoteDraft? draft)
    {
        draft = null;
        TeamNoteKind k = TeamNoteKind.Info;
        if (!string.IsNullOrWhiteSpace(kind) && !Kinds.TryGetValue(kind.Trim(), out k))
            return Refuse("unknown_kind", Kinds.Keys);
        TeamNoteSeverity sev = TeamNoteSeverity.Idea;
        if (!string.IsNullOrWhiteSpace(severity) && !Severities.TryGetValue(severity.Trim(), out sev))
            return Refuse("unknown_severity", Severities.Keys);
        TeamSeat target = s.Roster.Lead;
        if (!string.IsNullOrWhiteSpace(to))
        {
            TeamSeat? found = s.Roster.FindByRole(to.Trim());
            if (found is null)
                return Refuse("unknown_role", [RolesHint(s)]);
            target = found;
        }

        if (sev == TeamNoteSeverity.Blocker && !s.IsReviewer && s.Self.StepOrder != s.Roster.Lead.StepOrder)
            return Refuse("blocker_needs_lead_or_reviewer", []);
        draft = new TeamNoteDraft(target, k, sev);
        return null;
    }

    public static void Mirror(ITeamSession s, TeamNoteDraft draft, string? anchor, string? text)
    {
        string? cleanAnchor = !string.IsNullOrWhiteSpace(anchor) && anchor.Length <= 40 && IdPattern().IsMatch(anchor.Trim()) ? anchor.Trim() : null;
        TeamNote? n = s.Board.AddNote(s.Self.Role, draft.To.Role, draft.Kind, draft.Severity, cleanAnchor, text);
        if (n is not null)
            s.Publish(WorkflowTeamEventKind.Note, n.Text);
    }

    private static string Refuse(string error, IEnumerable<string> allowed)
    {
        string list = string.Join(",", allowed.Select(a => "\"" + a.Replace("\"", "") + "\""));
        return list.Length == 0 ? $"{{\"ok\":false,\"error\":\"{error}\"}}" : $"{{\"ok\":false,\"error\":\"{error}\",\"allowed\":[{list}]}}";
    }
}
