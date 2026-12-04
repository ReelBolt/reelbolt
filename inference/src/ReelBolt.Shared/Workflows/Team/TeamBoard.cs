using System.Text.Json;
using System.Text.Json.Serialization;
using ReelBolt.Shared.Editing;

namespace ReelBolt.Shared.Workflows.Team;

public enum TeamNoteKind { Problem, Request, Question, Info, Direction }

public enum TeamNoteSeverity { Idea, Should, Blocker }

public enum TeamNoteState { Open, Done, Declined }

/// <summary>A note: durable team memory. Anchored to an offered id, addressed to a role (a member's StepOrder name), never carrying a number.</summary>
public sealed record TeamNote(
    string Id, string Author, string Addressee, TeamNoteKind Kind, TeamNoteSeverity Severity, string Anchor, string Text,
    TeamNoteState State = TeamNoteState.Open, string? Reason = null, string? ClosedBy = null);

/// <summary>A hand-off: a task on the board that gives the named role a write turn.</summary>
public sealed record TeamTask(string Id, string From, string Role, string Request, IReadOnlyList<string> Anchors, bool Done = false);

/// <summary>A status line posted to the whole team.</summary>
public sealed record TeamMessage(int Sequence, string From, string Text);

/// <summary>
/// The session's board: notes, hand-offs and status lines (docs/design/shared-project-engine.md "Four ways to communicate").
/// All text passes the overlay sanitizer and a length cap on the way in, so a reader can fence it as untrusted. Pure and
/// deterministic, so the scheduler and the done rule read it without a model call. Roles are compared case-insensitively.
/// </summary>
public sealed class TeamBoard
{
    public const int MaxTextLength = 280;
    public const int MaxNotes = 60;
    public const int MaxTasks = 60;
    public const int MaxMessages = 200;
    public const int DigestMessages = 8;
    public const int DigestMessageChars = 200;

    private readonly List<TeamNote> _notes = [];
    private readonly List<TeamTask> _tasks = [];
    private readonly List<TeamMessage> _messages = [];
    private int _noteSeq;
    private int _taskSeq;

    public IReadOnlyList<TeamNote> Notes => _notes;
    public IReadOnlyList<TeamTask> Tasks => _tasks;
    public IReadOnlyList<TeamMessage> Messages => _messages;

    private static string Clean(string? text) => OverlayTextSanitizer.Sanitize(text ?? "", MaxTextLength);

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>Adds a note; null when the text is empty or the board is full.</summary>
    public TeamNote? AddNote(string author, string addressee, TeamNoteKind kind, TeamNoteSeverity severity, string? anchor, string? text)
    {
        string clean = Clean(text);
        if (clean.Length == 0 || _notes.Count >= MaxNotes)
            return null;
        TeamNote note = new($"n{++_noteSeq}", author, addressee, kind, severity, anchor ?? "", clean);
        _notes.Add(note);
        return note;
    }

    /// <summary>
    /// Closes a note as done or declined. Only its author, the lead or the reviewer closes a blocker; a lead alone cannot
    /// close another agent's blocker (the reviewer must): the refusal word is returned, null on success.
    /// </summary>
    public string? ResolveNote(string noteId, string by, bool isLead, bool isReviewer, bool declined, string? reason)
    {
        int i = _notes.FindIndex(n => n.Id == noteId);
        if (i < 0)
            return "unknown_note";
        TeamNote n = _notes[i];
        if (n.State != TeamNoteState.Open)
            return "already_closed";
        if (n.Severity == TeamNoteSeverity.Blocker && !Same(n.Author, by) && !isReviewer)
            return isLead ? "blocker_needs_reviewer" : "not_allowed";
        string cleanReason = Clean(reason);
        if (declined && cleanReason.Length == 0)
            return "reason_required";
        _notes[i] = n with { State = declined ? TeamNoteState.Declined : TeamNoteState.Done, Reason = cleanReason.Length == 0 ? null : cleanReason, ClosedBy = by };
        return null;
    }

    /// <summary>The author word of the customer's notes; the engine's own lines use "engine".</summary>
    public const string CustomerAuthor = "customer";

    /// <summary>
    /// A customer direction or answer as a note for the lead: kind direction, severity blocker (above every other priority, and an open one
    /// stops the lead ending the session), text sanitized and capped like any note. The words direct the film, never a tool or a cap.
    /// </summary>
    public TeamNote? AddCustomerNote(string leadRole, bool isAnswer, string? text)
    {
        string clean = Clean(text);
        if (clean.Length == 0)
            return null;
        // A flood of customer notes may exceed MaxNotes: the oldest closed ones make room, never an open one.
        if (_notes.Count >= MaxNotes)
        {
            int closed = _notes.FindIndex(n => n.State != TeamNoteState.Open);
            if (closed < 0)
                return null;
            _notes.RemoveAt(closed);
        }

        string body = isAnswer ? "Answer to your question: " + clean : clean;
        TeamNote note = new($"n{++_noteSeq}", CustomerAuthor, leadRole, TeamNoteKind.Direction,
            isAnswer ? TeamNoteSeverity.Should : TeamNoteSeverity.Blocker, "", body.Length > MaxTextLength ? body[..MaxTextLength] : body);
        _notes.Add(note);
        return note;
    }

    /// <summary>
    /// Whether another customer note fits (the board holds <see cref="MaxNotes"/>; a closed note makes room, an open one never goes). The session
    /// stops reading directions at the first one that does not fit, so the cursor never moves past a direction nobody took.
    /// </summary>
    public bool HasRoomForCustomerNote => _notes.Count < MaxNotes || _notes.Any(n => n.State != TeamNoteState.Open);

    /// <summary>True when the customer has left a note the lead has not yet triaged.</summary>
    public bool HasUntriagedCustomerNote(string leadRole) =>
        OpenNotes.Any(n => n.Author == CustomerAuthor && string.Equals(n.Addressee, leadRole, StringComparison.OrdinalIgnoreCase));

    /// <summary>The lead has read the customer's notes (its triage turn ran): they are done, whatever tasks it opened from them.</summary>
    public void CloseCustomerNotes()
    {
        for (int i = 0; i < _notes.Count; i++)
            if (_notes[i].Author == CustomerAuthor && _notes[i].State == TeamNoteState.Open)
                _notes[i] = _notes[i] with { State = TeamNoteState.Done, ClosedBy = "engine" };
    }

    /// <summary>How many questions the lead has put to the customer (counted from the board, so a Resume rebuilds it).</summary>
    public int CustomerQuestionsAsked => _messages.Count(m => m.Text.StartsWith(QuestionPrefix, StringComparison.Ordinal));

    public const string QuestionPrefix = "(to the customer) ";

    public TeamTask? HandOff(string from, string role, string? request, IEnumerable<string>? anchors)
    {
        string clean = Clean(request);
        if (clean.Length == 0 || _tasks.Count >= MaxTasks)
            return null;
        TeamTask task = new($"t{++_taskSeq}", from, role, clean, [.. (anchors ?? []).Take(10)]);
        _tasks.Add(task);
        return task;
    }

    public bool CompleteTask(string taskId)
    {
        int i = _tasks.FindIndex(t => t.Id == taskId && !t.Done);
        if (i < 0)
            return false;
        _tasks[i] = _tasks[i] with { Done = true };
        return true;
    }

    public TeamMessage? Post(string from, string? text)
    {
        string clean = Clean(text);
        if (clean.Length == 0 || _messages.Count >= MaxMessages)
            return null;
        TeamMessage m = new(_messages.Count + 1, from, clean);
        _messages.Add(m);
        return m;
    }

    public IEnumerable<TeamNote> OpenNotes => _notes.Where(n => n.State == TeamNoteState.Open);

    public IEnumerable<TeamNote> OpenNotesFor(string role) => OpenNotes.Where(n => Same(n.Addressee, role));

    public IEnumerable<TeamTask> OpenTasksFor(string role) => _tasks.Where(t => !t.Done && Same(t.Role, role));

    public bool HasOpenBlocker => OpenNotes.Any(n => n.Severity == TeamNoteSeverity.Blocker);

    /// <summary>The bounded digest a turn starts with: the latest few messages, each cut, plus the role's open notes and tasks.</summary>
    public string Digest(string role)
    {
        List<string> lines = [];
        foreach (TeamMessage m in _messages.TakeLast(DigestMessages))
            lines.Add($"say {m.From}: {Cut(m.Text)}");
        foreach (TeamNote n in OpenNotesFor(role))
            lines.Add($"note {n.Id} {n.Kind.ToString().ToLowerInvariant()}/{n.Severity.ToString().ToLowerInvariant()} from {n.Author}: {Cut(n.Text)}");
        foreach (TeamTask t in OpenTasksFor(role))
            lines.Add($"task {t.Id} from {t.From}: {Cut(t.Request)}");
        return string.Join('\n', lines);
    }

    private static readonly JsonSerializerOptions SnapshotJson = new() { Converters = { new JsonStringEnumConverter() } };

    private sealed record Snapshot(List<TeamNote> Notes, List<TeamTask> Tasks, List<TeamMessage> Messages);

    /// <summary>The whole board as JSON, kept in each committed turn record so a Resume restores it.</summary>
    public string ToJson() => JsonSerializer.Serialize(new Snapshot([.. _notes], [.. _tasks], [.. _messages]), SnapshotJson);

    /// <summary>Restores a board from <see cref="ToJson"/>; false when a non-empty snapshot cannot be read (a Resume must then end, not guess).</summary>
    public static bool TryFromJson(string? json, out TeamBoard board)
    {
        board = new TeamBoard();
        if (string.IsNullOrWhiteSpace(json))
            return true;
        try
        {
            if (JsonSerializer.Deserialize<Snapshot>(json, SnapshotJson) is null)
                return false;
        }
        catch (JsonException)
        {
            return false;
        }

        board = FromJson(json);
        return true;
    }

    /// <summary>Restores a board from <see cref="ToJson"/>; an empty or unreadable snapshot is an empty board.</summary>
    public static TeamBoard FromJson(string? json)
    {
        TeamBoard board = new();
        if (string.IsNullOrWhiteSpace(json))
            return board;
        try
        {
            Snapshot? snap = JsonSerializer.Deserialize<Snapshot>(json, SnapshotJson);
            if (snap is null)
                return board;
            board._notes.AddRange(snap.Notes ?? []);
            board._tasks.AddRange(snap.Tasks ?? []);
            board._messages.AddRange(snap.Messages ?? []);
            board._noteSeq = board._notes.Count;
            board._taskSeq = board._tasks.Count;
        }
        catch (JsonException)
        {
            return new TeamBoard();
        }

        return board;
    }

    private static string Cut(string s) => s.Length <= DigestMessageChars ? s : s[..DigestMessageChars];
}
