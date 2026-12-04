using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;

namespace ReelBolt.WorkflowEngine.Tests.Team;

/// <summary>Records every prompt (messages with the agent's instructions first) a room participant is handed, and answers with canned text.</summary>
internal sealed class GoldenCapturingChatClient(string text) : IChatClient
{
    public List<string> Prompts { get; } = [];

    private void Record(IEnumerable<ChatMessage> messages, ChatOptions? options) =>
        Prompts.Add(string.Join("\n", messages.Select(m => m.Text).Prepend(options?.Instructions)));

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        Record(messages, options);
        return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, text)));
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        Record(messages, options);
        await Task.Yield();
        yield return new ChatResponseUpdate(ChatRole.Assistant, text);
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose()
    {
    }
}

/// <summary>
/// Golden files for "TeamMode off is byte-identical": the captured text is compared with the checked-in file under Team/Golden.
/// Run with GOLDEN_UPDATE=1 to (re)write a file; a changed prompt or output then shows up as a diff in review.
/// </summary>
internal static class RoomGolden
{
    private static readonly Regex Guid = new("[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}", RegexOptions.Compiled);

    /// <summary>Guids and wall-clock durations are the only run-to-run noise; everything else must match byte for byte.</summary>
    public static string Normalize(string s) => Guid.Replace(s, "<guid>").Replace("\r\n", "\n");

    public static string Path(string name, [CallerFilePath] string here = "") =>
        System.IO.Path.Combine(System.IO.Path.GetDirectoryName(here)!, "Golden", name);

    public static (bool Matches, string Message) Compare(string name, string actual)
    {
        string path = Path(name);
        actual = Normalize(actual);
        if (Environment.GetEnvironmentVariable("GOLDEN_UPDATE") == "1")
        {
            File.WriteAllText(path, actual);
            return (true, "updated");
        }

        if (!File.Exists(path))
            return (false, $"Golden file {path} is missing; run once with GOLDEN_UPDATE=1.");
        string expected = File.ReadAllText(path);
        return (expected == actual, $"Golden mismatch for {name}.\n--- expected ---\n{expected}\n--- actual ---\n{actual}");
    }
}
