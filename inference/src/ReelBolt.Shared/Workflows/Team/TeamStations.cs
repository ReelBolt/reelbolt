using ReelBolt.Shared.Data.Models;

namespace ReelBolt.Shared.Workflows.Team;

/// <summary>One node of the graph as the whole-workflow team sees it: no config, only what decides roster, station and reach.</summary>
public sealed record TeamNode(int StepOrder, StepType Type, string? TrueBranch = null, string? FalseBranch = null);

/// <summary>What a station is for: analysis runs before the first turn, the render after the close; the rest a member may ask for.</summary>
public enum TeamStationRole
{
    Requestable,
    FixedBefore,
    FinalRender
}

/// <summary>A station: a deterministic or paid node that runs with its own saved config, up to <see cref="Uses"/> times.</summary>
public sealed record TeamStation(int StepOrder, StepType Type, TeamStationRole Role, int Uses)
{
    /// <summary>The id the tool takes (a word, never a number the agent writes into a config).</summary>
    public string Id => $"s{StepOrder}";
}

/// <summary>The roster (agent nodes in play) and the stations of a whole-workflow team, derived from the graph.</summary>
public sealed record TeamWorkflowPlan(IReadOnlyList<int> MemberStepOrders, IReadOnlyList<TeamStation> Stations)
{
    public IEnumerable<TeamStation> Requestable => Stations.Where(s => s.Role == TeamStationRole.Requestable && s.Uses > 0);

    public IEnumerable<TeamStation> FixedBefore => Stations.Where(s => s.Role == TeamStationRole.FixedBefore && s.Uses > 0);

    public IEnumerable<TeamStation> FinalRenders => Stations.Where(s => s.Role == TeamStationRole.FinalRender && s.Uses > 0);

    public TeamStation? Find(int stepOrder) => Stations.FirstOrDefault(s => s.StepOrder == stepOrder);
}

/// <summary>Derives a <see cref="TeamWorkflowPlan"/>; pure, so the linter, the hold and the executor read one answer.</summary>
public static class TeamWorkflow
{
    /// <summary>Node types that are neither a seat nor a station: control flow, and the team itself.</summary>
    public static bool IsControl(StepType t) =>
        t is StepType.Conditional or StepType.ForEach or StepType.ReviewLoop or StepType.Parallel or StepType.Team;

    /// <summary>Stations that spend platform credits: one of these with no hold is refused ("station_unpriced"), never run unpriced.</summary>
    public static bool IsPaidStation(StepType t) =>
        t is StepType.VideoGenerate or StepType.Voiceover or StepType.AudioGenerate or StepType.ImageGenerate
            or StepType.ThumbnailGenerate or StepType.VideoEnhance or StepType.AudioCleanup;

    public static bool IsStationType(StepType t) => t != StepType.Agent && !IsControl(t);

    public static TeamStationRole RoleOf(StepType t) => t switch
    {
        StepType.VideoAnalyze => TeamStationRole.FixedBefore,
        StepType.VideoCompile or StepType.TimelineRender => TeamStationRole.FinalRender,
        _ => TeamStationRole.Requestable
    };

    /// <summary>
    /// The steps a run reaches for these app inputs. <paramref name="decide"/> answers a Conditional that depends on app inputs
    /// (true = true branch) or null when it cannot be known now, and then both branches are in play (a roster is only ever
    /// narrowed by what the inputs settle).
    /// </summary>
    public static IReadOnlySet<int> Reach(IReadOnlyList<TeamNode> nodes, Func<int, bool?> decide)
    {
        List<TeamNode> ordered = [.. nodes.OrderBy(n => n.StepOrder)];
        HashSet<int> reached = [];
        Stack<int> pending = new();
        if (ordered.Count > 0)
            pending.Push(0);
        while (pending.Count > 0)
        {
            int i = pending.Pop();
            if (i < 0 || i >= ordered.Count || !reached.Add(ordered[i].StepOrder))
                continue;
            TeamNode n = ordered[i];
            if (n.Type != StepType.Conditional)
            {
                pending.Push(i + 1);
                continue;
            }

            bool? answer = decide(n.StepOrder);
            if (answer != false)
                Follow(ordered, n.TrueBranch, i, pending);
            if (answer != true)
                Follow(ordered, n.FalseBranch, i, pending);
        }

        return reached;
    }

    private static void Follow(List<TeamNode> ordered, string? branch, int from, Stack<int> pending)
    {
        if (string.Equals(branch?.Trim(), "end", StringComparison.OrdinalIgnoreCase))
            return;
        if (int.TryParse(branch, out int order))
        {
            int target = ordered.FindIndex(x => x.StepOrder == order);
            pending.Push(target < 0 ? from + 1 : target);
            return;
        }

        pending.Push(from + 1);
    }

    /// <summary>
    /// Agent nodes in reach are the roster; stations are the deterministic and paid nodes in reach, each with its use count
    /// (default one; the config's <c>StationUses</c> may lower or raise it up to the hard maximum, never past it).
    /// </summary>
    public static TeamWorkflowPlan Plan(TeamStepConfig cfg, int teamStepOrder, IReadOnlyList<TeamNode> nodes, Func<int, bool?> decide)
    {
        IReadOnlySet<int> reach = Reach(nodes.Where(n => n.StepOrder != teamStepOrder).ToList(), decide);
        List<int> members = [];
        List<TeamStation> stations = [];
        foreach (TeamNode n in nodes.OrderBy(n => n.StepOrder))
        {
            if (!reach.Contains(n.StepOrder))
                continue;
            if (n.Type == StepType.Agent)
                members.Add(n.StepOrder);
            else if (IsStationType(n.Type))
            {
                int uses = cfg.StationUses is { } u && u.TryGetValue(n.StepOrder, out int set)
                    ? Math.Clamp(set, 0, TeamStepConfig.HardMaxStationUses)
                    : 1;
                stations.Add(new TeamStation(n.StepOrder, n.Type, RoleOf(n.Type), uses));
            }
        }

        return new TeamWorkflowPlan(members, stations);
    }
}

/// <summary>Why a <c>RequestStation</c> was refused. A refusal is a tool answer: it costs nothing and uses no use.</summary>
public static class TeamStationRefusal
{
    public const string UnknownStation = "unknown_station";
    public const string FixedEnd = "fixed_end";
    public const string NoUsesLeft = "no_uses_left";
    public const string ReasonEmpty = "reason_empty";
    public const string NotInPlay = "not_in_play";
    public const string Unpriced = "station_unpriced";
    /// <summary>The database already holds a live row for this use (a race or a replay): nothing is bought.</summary>
    public const string AlreadyUsed = "station_already_used";
}

/// <summary>The verdict on one request: the station to run and which use it is, or the refusal word.</summary>
public sealed record TeamStationDecision(TeamStation? Station, int UseIndex, string? Refusal, IReadOnlyList<string> Allowed)
{
    public bool Granted => Station is not null;
}

/// <summary>
/// The station use counts, taken from COMMITTED station rows (step, useIndex), never from turn memory, so a Resume or Retry sees
/// the same counts and never buys a committed use again.
/// </summary>
public sealed class TeamStationLedger(
    TeamWorkflowPlan plan, IEnumerable<(int StepOrder, int UseIndex)> committed, IEnumerable<(int StepOrder, int UseIndex)>? notCompleted = null)
{
    private readonly HashSet<(int, int)> _committed = [.. committed];

    // A Running or Failed row is a use that was started: counted as used, never reused, never bought again after a crash.
    private readonly HashSet<(int, int)> _started = [.. notCompleted ?? []];
    private readonly Dictionary<int, int> _attempts = [];

    public bool IsCommitted(int stepOrder, int useIndex) => _committed.Contains((stepOrder, useIndex));

    public int UsedOf(int stepOrder) => _committed.Union(_started).Count(c => c.Item1 == stepOrder);

    /// <summary>
    /// Decides a request by id ("s5") or the node's own label. The request carries a step word and a reason and nothing else:
    /// no prompt, cap, take count, model or consent can ride on it. A failed attempt counts as a use, so a failing station
    /// cannot be retried into an open-ended spend.
    /// </summary>
    public TeamStationDecision Decide(string? step, string? reason, Func<TeamStation, string?>? labelOf = null)
    {
        List<string> allowed = [.. plan.Requestable.Select(s => labelOf?.Invoke(s) is { Length: > 0 } l ? l : s.Id)];
        TeamStation? station = Resolve(step, labelOf);
        if (station is null)
            return new TeamStationDecision(null, 0, TeamStationRefusal.UnknownStation, allowed);
        if (station.Role != TeamStationRole.Requestable)
            return new TeamStationDecision(null, 0, TeamStationRefusal.FixedEnd, allowed);
        if (string.IsNullOrWhiteSpace(reason))
            return new TeamStationDecision(null, 0, TeamStationRefusal.ReasonEmpty, allowed);
        int spent = Math.Max(UsedOf(station.StepOrder), _attempts.GetValueOrDefault(station.StepOrder));
        if (spent >= station.Uses)
            return new TeamStationDecision(null, 0, TeamStationRefusal.NoUsesLeft, allowed);
        return new TeamStationDecision(station, NextUseIndex(station.StepOrder), null, allowed);
    }

    /// <summary>The next unused index of a station (committed rows are skipped, so a Resume names the first free one).</summary>
    public int NextUseIndex(int stepOrder)
    {
        int i = 0;
        while (_committed.Contains((stepOrder, i)) || _started.Contains((stepOrder, i)))
            i++;
        return i;
    }

    /// <summary>Marks an attempt started (the use is spent even if it fails, until a row is committed).</summary>
    public void BeginAttempt(int stepOrder, int useIndex)
    {
        _started.Add((stepOrder, useIndex));
        _attempts[stepOrder] = _attempts.GetValueOrDefault(stepOrder) + 1;
    }

    public void Commit(int stepOrder, int useIndex) => _committed.Add((stepOrder, useIndex));

    public TeamStation? Find(string? step, Func<TeamStation, string?>? labelOf = null) => Resolve(step, labelOf);

    private TeamStation? Resolve(string? step, Func<TeamStation, string?>? labelOf)
    {
        string word = step?.Trim() ?? "";
        if (word.Length == 0)
            return null;
        TeamStation? byId = plan.Stations.FirstOrDefault(s => string.Equals(s.Id, word, StringComparison.OrdinalIgnoreCase));
        if (byId is not null)
            return byId;
        return labelOf is null
            ? null
            : plan.Stations.FirstOrDefault(s => string.Equals(labelOf(s)?.Trim(), word, StringComparison.OrdinalIgnoreCase));
    }
}
