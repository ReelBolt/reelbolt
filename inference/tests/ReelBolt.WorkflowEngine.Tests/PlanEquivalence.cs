using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Execution;
using Xunit;
using Xunit.Sdk;

namespace ReelBolt.WorkflowEngine.Tests;

internal static partial class PlanEquivalence
{
    private static readonly object Gate = new();
    private static readonly Regex Guids = new("[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}", RegexOptions.Compiled);
    private static readonly Regex Compact = new("(?<![0-9a-fA-F])[0-9a-f]{32}(?![0-9a-fA-F])", RegexOptions.Compiled);
    private static readonly Regex Timestamps = new(@"\d{4}-\d{2}-\d{2}[T ]\d{2}:\d{2}:\d{2}(\.\d+)?(Z|[+-]\d{2}:\d{2})?", RegexOptions.Compiled);
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static readonly Dictionary<string, int> Hits = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, int> Occurrences = new(StringComparer.Ordinal);
    private static readonly Regex RepoPaths = new(@"/[^|\s""]*?/inference/", RegexOptions.Compiled);
    private static readonly AsyncLocal<string?> Pinned = new();
    private static readonly HashSet<string> Executed = new(StringComparer.Ordinal);
    private static int _runs;
    private static int _allowlisted;

    internal static string Normalize(string text) => RepoPaths.Replace(Timestamps.Replace(Compact.Replace(Guids.Replace(text, "<guid>"), "<guid32>"), "<ts>"), "<repo>/inference/");

    private static string ConfigName(string name) => name == "VideoCompileConfigJson" ? "PlanConfigJson" : name;

    private static string Describe(object? value)
    {
        if (value is null) return "";
        StringBuilder sb = new();
        foreach (PropertyInfo p in value.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance)
                     .Where(p => p.PropertyType == typeof(string) && (p.Name.EndsWith("Json", StringComparison.Ordinal) || p.Name is "ConditionExpression" or "Label"))
                     .OrderBy(p => ConfigName(p.Name), StringComparer.Ordinal))
            sb.Append('|').Append(ConfigName(p.Name)).Append('=').Append(p.GetValue(value) as string);
        return sb.ToString();
    }

    internal static string KeyOf(VideoAnalysisArtifact artifact, StepExecutionContext context, string salt, string test)
    {
        StringBuilder sb = new();
        sb.Append(JsonSerializer.Serialize(artifact, Web));
        foreach (WorkflowStep step in context.AllSteps.OrderBy(s => s.StepOrder))
            sb.Append("|step:").Append(step.StepOrder).Append(':').Append(step.StepType).Append(Describe(step));
        sb.Append("|exec").Append(Describe(context.Execution));
        foreach (StepOutputHistoryEntry h in context.StepOutputHistory.OrderBy(h => h.StepOrder))
            sb.Append('|').Append(h.StepOrder).Append(':').Append(h.Output);
        sb.Append("|salt:").Append(salt).Append("|test:").Append(test);
        string text = Normalize(sb.ToString());
        int occurrence;
        lock (Gate)
        {
            occurrence = Occurrences[text] = Occurrences.GetValueOrDefault(text) + 1;
        }

        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text + "#" + occurrence)));
        return hash;
    }

    private static string ActionsOf(IEnumerable<TimelineAction> committed) =>
        string.Join("\n", committed.Select(a => Normalize($"{a.Kind}|{a.Lane}|{string.Join(",", a.Ids)}|{string.Join(",", a.Words.OrderBy(w => w.Key, StringComparer.Ordinal).Select(w => w.Key + "=" + w.Value))}")));

    internal static string Listing(Moq.Mock<ReelBolt.WorkflowEngine.Services.Storage.IProjectFileWorkspace> workspace)
    {
        StringBuilder sb = new();
        foreach (Moq.IInvocation invocation in workspace.Invocations.Where(i => i.Method.Name.StartsWith("List", StringComparison.Ordinal)))
        {
            object? value = invocation.ReturnValue;
            if (value is not null && value.GetType().GetProperty("Result") is { } result)
                value = result.GetValue(value);
            sb.Append('|').Append(invocation.Method.Name).Append('=').Append(value is null ? "" : JsonSerializer.Serialize(value, value.GetType(), Web));
        }

        return sb.ToString();
    }

    private sealed record Plan(string Status, string Output, string Failure, string Actions, string Test);

    private static readonly Lazy<Dictionary<string, Plan>> Golden = new(() =>
    {
        Dictionary<string, Plan> map = new(StringComparer.Ordinal);
        string path = Path.Combine(AppContext.BaseDirectory, "TestData", "PlanEquivalence", "master-plans.jsonl");
        foreach (string line in File.ReadAllLines(path).Where(l => l.Length > 0))
        {
            JsonElement e = JsonDocument.Parse(line).RootElement;
            map.Add(e.GetProperty("inputHash").GetString()!, new Plan(
                e.GetProperty("status").GetString()!, e.GetProperty("output").GetString()!, e.GetProperty("failure").GetString()!, e.GetProperty("actions").GetString()!, e.GetProperty("test").GetString()!));
        }

        return map;
    });

    private static readonly Lazy<Dictionary<string, string>> NewAfterCapture = new(() =>
    {
        string path = Path.Combine(AppContext.BaseDirectory, "TestData", "PlanEquivalence", "new-after-capture.txt");
        return File.ReadAllLines(path)
            .Where(l => l.Length > 0 && !l.StartsWith('#'))
            .Select(l => l.Split(" # ", 2))
            .ToDictionary(p => p[0].Trim(), p => p.Length > 1 ? p[1].Trim() : "", StringComparer.Ordinal);
    });

    internal static int GoldenCount => Golden.Value.Count;

    internal static int Runs => _runs;

    internal static int Allowlisted => _allowlisted;

    internal static int HitCount => Hits.Values.Sum();

    internal static string ClassOf(string test) => test[..test.LastIndexOf('.')];

    internal static void NoteExecuted(string className, string methodName)
    {
        lock (Gate) Executed.Add(NormalizeClass(className) + "." + methodName);
    }

    private static readonly Lazy<Dictionary<string, HashSet<string>>> Methods = new(() =>
    {
        Dictionary<string, HashSet<string>> map = new(StringComparer.Ordinal);
        foreach (Type type in typeof(PlanEquivalence).Assembly.GetTypes())
        {
            string key = NormalizeClass(type.Name);
            if (!map.TryGetValue(key, out HashSet<string>? names)) map[key] = names = new(StringComparer.Ordinal);
            foreach (MethodInfo method in type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
                names.Add(method.Name);
        }

        return map;
    });

    internal static string? SkipReasonOf(string test)
    {
        if (!Methods.Value.ContainsKey(ClassOf(test))) return null;
        string name = test[(test.LastIndexOf('.') + 1)..];
        foreach (Type type in typeof(PlanEquivalence).Assembly.GetTypes().Where(t => NormalizeClass(t.Name) == ClassOf(test)))
            foreach (MethodInfo method in type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly).Where(m => m.Name == name))
                if (method.GetCustomAttributes(typeof(FactAttribute), inherit: true).Cast<FactAttribute>().FirstOrDefault()?.Skip is { Length: > 0 } skip)
                    return skip;
        return null;
    }

    internal static IReadOnlyList<string> LastExcused { get; private set; } = [];

    internal static IReadOnlyList<string> Problems()
    {
        lock (Gate)
        {
            (IReadOnlyList<string> problems, IReadOnlyList<string> excused) = Check(
                Golden.Value.ToDictionary(g => g.Key, g => g.Value.Test), Hits.Keys.ToHashSet(StringComparer.Ordinal), Executed,
                Methods.Value.ToDictionary(m => m.Key, m => (IReadOnlySet<string>)m.Value, StringComparer.Ordinal), SkipReasonOf);
            LastExcused = excused;
            return problems;
        }
    }

    internal static (IReadOnlyList<string> Problems, IReadOnlyList<string> Excused) Check(
        IReadOnlyDictionary<string, string> goldenTests, IReadOnlySet<string> hit, IReadOnlySet<string> executedTests,
        IReadOnlyDictionary<string, IReadOnlySet<string>> methodsByClass, Func<string, string?> skipReasonOf)
    {
        List<string> problems = [];
        List<string> excused = [];
        foreach ((string hash, string test) in goldenTests)
        {
            string className = ClassOf(test);
            string method = test[(test.LastIndexOf('.') + 1)..];
            if (!methodsByClass.TryGetValue(className, out IReadOnlySet<string>? methods) || !methods.Contains(method))
                problems.Add($"golden {hash[..12]} is keyed to {test}, which no longer exists");
            else if (executedTests.Contains(test))
            {
                if (!hit.Contains(hash)) problems.Add($"golden {hash[..12]} of {test} was never used although the test ran");
            }
            else if (skipReasonOf(test) is { } reason)
                excused.Add($"{test} is skipped ({reason}); golden {hash[..12]} excused");
        }

        return (problems, excused);
    }

    internal static string Pin()
    {
        string test = CurrentTest();
        Pinned.Value = test;
        return test;
    }

    internal static IReadOnlyDictionary<string, string> Allowlist => NewAfterCapture.Value;

    private static string NormalizeClass(string name) => Regex.Replace(name.Replace("VideoCompileStepExecutorTests", "RunTimelinePlannerTests"), "^VideoCompile", "RunTimeline");

    internal static string CurrentTest()
    {
        if (Pinned.Value is { } pinned) return pinned;
        foreach (System.Diagnostics.StackFrame frame in new System.Diagnostics.StackTrace().GetFrames())
        {
            MethodBase? method = frame.GetMethod();
            Type? type = method?.DeclaringType;
            if (method is null || type is null) continue;
            MethodBase? original = method;
            Type owner = type;
            if (type.Name.StartsWith('<') && type.DeclaringType is { } outer)
            {
                string name = type.Name.Substring(1, type.Name.IndexOf('>') - 1);
                original = outer.GetMethod(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly);
                owner = outer;
            }

            if (original is not null && original.GetCustomAttributes(typeof(FactAttribute), inherit: true).Length > 0)
                return NormalizeClass(owner.Name) + "." + original.Name;
        }

        return "unknown";
    }

    internal static void Verify(VideoAnalysisArtifact artifact, StepExecutionContext context, string salt, string test, StepExecutionResult plan, IEnumerable<TimelineAction> committed)
    {
        string key = KeyOf(artifact, context, salt, test);
        lock (Gate) _runs++;
        if (!Golden.Value.TryGetValue(key, out Plan? recorded))
        {
            if (NewAfterCapture.Value.ContainsKey(test))
            {
                lock (Gate) _allowlisted++;
                return;
            }

            throw new XunitException($"No plan was recorded from the retired compile for this input of {test} (hash {key}); list the test in TestData/PlanEquivalence/new-after-capture.txt with a reason only if it is new since the capture.");
        }

        lock (Gate) Hits[key] = Hits.GetValueOrDefault(key) + 1;
        string output = Normalize(plan.Output ?? "");
        string failure = Normalize(plan.ErrorDetails ?? "");
        string actions = ActionsOf(committed);
        if (recorded.Status != plan.Status.ToString() || recorded.Output != output || recorded.Failure != failure || recorded.Actions != actions)
            throw new XunitException("The plan differs from the one the retired compile produced for the same inputs.\nNEW: " + plan.Status + " " + output + "\n" + failure + "\n" + actions
                + "\nGOLDEN: " + recorded.Status + " " + recorded.Output + "\n" + recorded.Failure + "\n" + recorded.Actions);
    }
}
