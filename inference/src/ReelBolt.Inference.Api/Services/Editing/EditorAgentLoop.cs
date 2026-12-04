using System.Globalization;
using Microsoft.Extensions.AI;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Shared.Editing.Proposals;
using ReelBolt.Shared.Inference;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.Shared.Workflows.RunTimeline.Tools;

namespace ReelBolt.Inference.Api.Services.Editing;

/// <summary>
/// The editor host: the built-in agent (the catalogue prompt, unchanged) runs the shared timeline tools over a scratch timeline;
/// what it stages is mapped to the same string-only proposal actions the one-shot path produces, so the compiler, the
/// staged change set and the accept flow stay as they are. Host-specific text is one first-party ambient block.
/// </summary>
public sealed class EditorAgentLoop(
    IAgentChatClientProvider chatClients, ILogger<EditorAgentLoop> logger, IChatClientFactory? factory = null) : IEditorAgentLoop
{
    /// <summary>"What it may read", shown before and after: words, no ids.</summary>
    public const string MayReadSentence =
        "It may read the clips in this range with their stored facts (spoken lines, shots, moments) and what it has staged so far. It changes only a scratch copy; nothing is applied until you accept.";

    private const string AmbientBlock =
        "\n\n[EDITOR HOST]\nYou are working in a person's editor on the range listed below. Work only through your tools. " +
        "Every id you pass is an alias from the list (items i1.., moments e1.., sound files x1..); never invent one and never write a time or number. " +
        "Nothing is applied until the person accepts; read your staged changes back with ReadTimeline if unsure. " +
        "Stage only the few strongest changes, then finish with one plain sentence saying what you did.\n[/EDITOR HOST]";

    /// <summary>The write tools and lane each helper has on the editor host (those the proposal compiler understands).</summary>
    internal static (string[] Writes, TimelineLane Lane) Grant(string agent) => agent switch
    {
        EditProposalAgents.Recut => (["RemoveSpan"], TimelineLane.Cut),
        EditProposalAgents.Graphics => (["AddTitle"], TimelineLane.Captions),
        EditProposalAgents.Grade => (["SetLook"], TimelineLane.Grade),
        EditProposalAgents.Sfx => (["PlaceSound"], TimelineLane.Sound),
        _ => (["AddNote"], TimelineLane.Notes)
    };

    private static readonly AsyncLocal<ITimelineHost?> HostOverride = new();

    /// <summary>The host a caller put in scope with <see cref="UseHost"/>, for tests that stand in for the model.</summary>
    internal static ITimelineHost? AmbientHost => HostOverride.Value;

    /// <summary>
    /// Runs the specialist's turn on <paramref name="host"/> (the MCP host's staged change set) instead of a scratch timeline,
    /// for the calls made inside the returned scope. The tool grant stays the helper's own.
    /// </summary>
    public static IDisposable UseHost(ITimelineHost host)
    {
        ITimelineHost? previous = HostOverride.Value;
        HostOverride.Value = host;
        return new Restore(previous);
    }

    private static readonly AsyncLocal<long?> BudgetMillis = new();

    /// <summary>The stable code an output carries when the tool loop stopped at the quoted cost ceiling.</summary>
    public const string BudgetStopCode = "quote_ceiling";

    /// <summary>Stops the tool loop (no further model call) once the scope has metered this many credit millis: the hold's hard ceiling.</summary>
    public static IDisposable UseBudget(long millis)
    {
        long? previous = BudgetMillis.Value;
        BudgetMillis.Value = millis;
        return new RestoreBudget(previous);
    }

    private sealed class RestoreBudget(long? previous) : IDisposable
    {
        public void Dispose() => BudgetMillis.Value = previous;
    }

    internal sealed class BudgetClient(IChatClient inner, long ceiling) : DelegatingChatClient(inner)
    {
        public bool Stopped { get; private set; }

        public override Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            if (ReelBolt.Shared.Metering.UsageScope.RunningCreditsMillis >= ceiling)
            {
                Stopped = true;
                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "Stopped at the quoted cost ceiling.")));
            }

            return base.GetResponseAsync(messages, options, cancellationToken);
        }
    }

    private sealed class Restore(ITimelineHost? previous) : IDisposable
    {
        public void Dispose() => HostOverride.Value = previous;
    }

    public async Task<EditProposalOutput?> RunAsync(
        string agent, string view, string? brief, ResolvedInferenceProvider? provider, int maxRounds, CancellationToken ct)
    {
        IChatClient client;
        try
        {
            client = provider is not null && factory is not null
                ? factory.Get(provider)
                : await chatClients.GetAsync(EditProposalAgents.AgentTypeOf(agent), null, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not ModelUnpricedException)
        {
            logger.LogInformation(ex, "No chat provider resolves for the {Agent} editor agent.", agent);
            return null;
        }

        (string[] writes, TimelineLane lane) = Grant(agent);
        ITimelineHost host = HostOverride.Value ?? new EditorScratchTimelineHost(Guid.NewGuid(), EditProposalAgents.DisplayName(agent), new HashSet<TimelineLane> { lane });
        TimelineAgentTools t = new();
        List<AIFunction> tools = [];
        foreach (string w in writes)
            tools.Add(w switch
            {
                "RemoveSpan" => AIFunctionFactory.Create(t.RemoveSpan),
                "AddTitle" => AIFunctionFactory.Create(t.AddTitle),
                "SetLook" => AIFunctionFactory.Create(t.SetLook),
                "PlaceSound" => AIFunctionFactory.Create(t.PlaceSound),
                _ => AIFunctionFactory.Create(t.AddNote)
            });
        tools.Add(AIFunctionFactory.Create(t.ReadTimeline));

        string catalogue = DatabaseSeeder.BuiltInPrompt(EditProposalAgents.AgentTypeOf(agent)) ?? string.Empty;
        List<ChatMessage> messages =
        [
            new(ChatRole.System, catalogue + AmbientBlock),
            new(ChatRole.User, string.IsNullOrWhiteSpace(brief) ? view : view + "\nBrief from the editor: " + brief.Trim())
        ];

        BudgetClient? budgetClient = null;
        if (BudgetMillis.Value is { } budget)
            client = budgetClient = new BudgetClient(client, budget);
        IChatClient looped = new ChatClientBuilder(client)
            .UseFunctionInvocation(configure: c => c.MaximumIterationsPerRequest = Math.Max(1, maxRounds))
            .Build();

        ChatResponse response;
        try
        {
            using IDisposable scope = TimelineStepAmbient.Enter(host);
            response = await looped.GetResponseAsync(messages, new ChatOptions { Tools = [.. tools], MaxOutputTokens = AgentEditProposalModel.MaxOutputTokens }, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not ModelUnpricedException)
        {
            logger.LogWarning(ex, "The {Agent} editor agent failed.", agent);
            return new EditProposalOutput { Summary = "The model did not answer.", Failed = true, BudgetStop = budgetClient?.Stopped == true ? BudgetStopCode : null };
        }

        IReadOnlyList<TimelineBatch> batches = await host.ListBatchesAsync(ct);
        (List<EditProposalAction> actions, int unsupported) = Map(batches);
        int rounds = response.Messages.Count(m => m.Role == ChatRole.Assistant);
        int reads = 0, writeCalls = 0, refused = 0;
        foreach (AIContent c in response.Messages.SelectMany(m => m.Contents))
        {
            if (c is FunctionCallContent call)
            {
                if (call.Name == nameof(TimelineAgentTools.ReadTimeline)) reads++;
                else writeCalls++;
            }
            else if (c is FunctionResultContent r && r.Result?.ToString()?.Contains("\"ok\":false", StringComparison.Ordinal) == true)
                refused++;
        }

        string summary = (response.Text ?? string.Empty).Trim();
        if (summary.Length > 400) summary = summary[..400];
        if (summary.Length == 0 && actions.Count == 0)
            return new EditProposalOutput { Summary = "The model did not answer.", Failed = true, BudgetStop = budgetClient?.Stopped == true ? BudgetStopCode : null };
        return new EditProposalOutput
        {
            Actions = actions,
            Summary = summary,
            Host = new EditorHostLog(rounds, reads, writeCalls, refused, unsupported),
            BudgetStop = budgetClient?.Stopped == true ? BudgetStopCode : null
        };
    }

    /// <summary>Maps what the host staged to proposal actions, ids and words 1:1; a removed or revised action is folded away, an unmapped kind is counted.</summary>
    public static (List<EditProposalAction> Actions, int Unsupported) Map(IReadOnlyList<TimelineBatch> batches)
    {
        List<(string Key, TimelineAction Action)> live = [];
        HashSet<string> removed = new(StringComparer.OrdinalIgnoreCase);
        foreach (TimelineBatch batch in batches)
        {
            IReadOnlyList<string> keys = TimelineItemKeys.KeysFor(batch.Actions);
            for (int i = 0; i < batch.Actions.Count; i++)
            {
                TimelineAction a = batch.Actions[i];
                if (a.Kind == TimelineActionKind.RemoveItem && a.Ids.Count > 0) removed.Add(a.Ids[0]);
                else if (a.Kind != TimelineActionKind.ReviseItem) live.Add((keys[i], a));
            }
        }

        List<EditProposalAction> actions = [];
        int unsupported = 0;
        foreach ((string key, TimelineAction a) in live.Where(l => !removed.Contains(l.Key)))
        {
            EditProposalAction? mapped = MapOne(a);
            if (mapped is null) unsupported++;
            else actions.Add(mapped);
        }

        return (actions, unsupported);
    }

    private static string Cap(string w) => w.Length == 0 ? w : char.ToUpper(w[0], CultureInfo.InvariantCulture) + w[1..];

    private static string W(TimelineAction a, string name) => a.Words.TryGetValue(name, out string? v) ? v : string.Empty;

    private static EditProposalAction? MapOne(TimelineAction a)
    {
        string Id(int i) => i < a.Ids.Count ? a.Ids[i] : string.Empty;
        switch (a.Kind)
        {
            case TimelineActionKind.RemoveSpan:
                return new() { Kind = "remove", ItemId = Id(0), Reason = a.Reason };
            case TimelineActionKind.AddTitle:
                return new()
                {
                    Kind = "addTitle",
                    ItemId = Id(0),
                    Text = a.Text,
                    Reason = a.Reason,
                    Word = W(a, "kind") switch { "lowerthird" => "lowerThird", "callout" => "card", "tag" => "boxed", _ => "plain" }
                };
            case TimelineActionKind.PlaceSound:
                return new() { Kind = "addSfx", Text = Id(0), ItemId = Id(1), Word = Cap(W(a, "volume") is { Length: > 0 } v ? v : "normal"), Reason = a.Reason };
            case TimelineActionKind.SetLook:
                string look = W(a, "look");
                if (look is "" or "none") return null;
                List<string> text = [];
                foreach (string name in new[] { "strength", "shadowtone", "highlighttone" })
                    if (W(a, name) is { Length: > 0 } w && w != "neutral") text.Add(Cap(w));
                return new() { Kind = "setLook", ItemId = Id(0), Word = Cap(look), Text = string.Join(' ', text), Reason = a.Reason };
            case TimelineActionKind.AddNote:
                return new() { Kind = "note", ItemId = Id(0), Text = a.Text, Word = "info", Reason = a.Reason };
            default:
                return null;
        }
    }
}
