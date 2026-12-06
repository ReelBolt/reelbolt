using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ReelBolt.Inference.Api.Agents.Tools;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.Apps;
using Xunit;
using Xunit.Abstractions;

namespace ReelBolt.WorkflowEngine.Tests.Agents;

/// <summary>
/// The realistic session from the initiative brief: a 9-track timeline edited with twenty
/// semantic write calls, plus one workflow save of the real "edit my video" app (26 steps with
/// their full configs). It prints what the model must emit and read in each shape, before and
/// after a file payload, so the saving can be checked without a model call.
/// </summary>
/// <remarks>
/// The token figure is an estimate: UTF-8 bytes / 4. No tokenizer ships in this repository, so
/// the exact bytes are printed beside it and the ratio is stated, never presented as measured
/// usage. The twenty timeline calls carry ids and words, not a document, so they are identical
/// in every column and are shown as the control group they are.
/// </remarks>
public sealed class PayloadTokenEconomyTests
{
    private readonly ITestOutputHelper _output;

    public PayloadTokenEconomyTests(ITestOutputHelper output) => _output = output;

    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    [Fact]
    public void The_realistic_session_pays_for_one_copy_of_the_workflow_document()
    {
        WorkflowTemplateDefinition template = WorkflowTemplateCatalog.GetAll()
            .Single(t => t.Key == VideoAppTemplates.EditMyVideoKey);
        Dictionary<ReelBolt.Shared.Data.Models.AgentType, Guid> builtIns =
            template.Steps.Select(s => s.AgentType).Distinct().ToDictionary(t => t, _ => Guid.NewGuid());
        string document = JsonSerializer.Serialize(
            template.Steps.Select((s, i) => AssistantStepShapes.FromTemplateStep(s, i + 1, builtIns)).ToList(),
            WebJson);

        string timelineResult = JsonSerializer.Serialize(new { ok = true, applied = 1, dropped = Array.Empty<string>(), revision = 42 }, WebJson);
        string saveResult = JsonSerializer.Serialize(
            new { workflowId = Guid.Empty, name = template.Name, projectId = Guid.Empty, stepCount = template.Steps.Count }, WebJson);
        string digest = JsonSerializer.Serialize(
            new { payload = new { fileId = Guid.Empty, sha256 = new string('0', 64), bytes = Bytes(document), arguments = new[] { "name", "steps" } } },
            WebJson);
        string payloadCall = """{"payloadFileId":"00000000-0000-0000-0000-000000000000"}""";
        string uploadControl = """{"fileName":"steps.json","sizeBytes":12345,"contentType":"application/json"}""";
        string uploadComplete = """{"confirmationToken":"rbu1.0000000000000000000000000000000000000000"}""";

        long doc = Bytes(document);
        long timelineCalls = TimelineCallBytes();
        long resultBytes = Bytes(timelineResult) * 20 + Bytes(saveResult);
        long path = Bytes(payloadCall);
        long upload = Bytes(uploadControl) + Bytes(uploadComplete);
        long digestBytes = Bytes(digest);

        _output.WriteLine($"workflow: {template.Key} ({template.Steps.Count} steps), document {doc} bytes (~{Tokens(doc)} tokens)");
        _output.WriteLine($"20 timeline calls: {timelineCalls} bytes (~{Tokens(timelineCalls)} tokens); the control group");
        _output.WriteLine($"tool results: {resultBytes} bytes (~{Tokens(resultBytes)} tokens); the same in every row");
        _output.WriteLine("");
        _output.WriteLine("MCP session (20 timeline calls + 1 workflow save)");
        _output.WriteLine("row | tool calls | before bytes | after bytes | before ~tok | after ~tok | saved ~tok");
        long timelineAndResults = timelineCalls + resultBytes;
        foreach ((string row, long before, long after, string calls) in McpRows(doc, path, upload, digestBytes))
        {
            long beforeTotal = before + timelineAndResults;
            long afterTotal = after + timelineAndResults;
            _output.WriteLine($"{row} | {calls} | {beforeTotal} | {afterTotal} | {Tokens(beforeTotal)} | {Tokens(afterTotal)} | {Tokens(beforeTotal) - Tokens(afterTotal)}");
        }

        _output.WriteLine("");
        _output.WriteLine("In-app chat (the same workflow save; the app has no timeline tools)");
        _output.WriteLine("row | tool calls | before bytes | after bytes | before ~tok | after ~tok | saved ~tok");
        foreach ((string row, long before, long after, string calls) in AppRows(doc, path))
        {
            _output.WriteLine($"{row} | {calls} | {before} | {after} | {Tokens(before)} | {Tokens(after)} | {Tokens(before) - Tokens(after)}");
        }

        _output.WriteLine("");
        _output.WriteLine("* the plan: the operations written out once before the tool call, as the brief describes. The twenty timeline calls are the control group: they carry ids and words, not a document, and are unchanged on both sides.");

        Assert.True(path < doc / 10, "a payload reference must be a small fraction of the document");
        Assert.True(doc > 4_000, $"a real 26-step app must be a large document; it was {doc} bytes");
    }

    private static IReadOnlyList<(string Row, long Before, long After, string Calls)> McpRows(
        long doc, long path, long upload, long digest) =>
    [
        ("serialization only (the document is written once either way)", doc, doc, "21 -> 22"),
        ("with the written-out plan*", doc + doc, doc, "21 -> 22"),
        ("with upload calls and digest, with plan*", doc + doc + upload, doc + upload + digest, "21 -> 24"),
    ];

    private static IReadOnlyList<(string Row, long Before, long After, string Calls)> AppRows(long doc, long path) =>
    [
        ("file already a project file, serialization only", doc * 2, path * 2, "2 -> 2"),
        ("file already a project file, with plan*", doc * 3, path * 2, "2 -> 2"),
        ("file written in chat, with plan*", doc * 3, doc * 2 + path * 2, "2 -> 4"),
    ];

    private static long Bytes(string text) => Encoding.UTF8.GetByteCount(text);

    private static long Tokens(long bytes) => (bytes + 3) / 4;

    private static long TimelineCallBytes() =>
        TimelineCalls().Sum(entry => Bytes(JsonSerializer.Serialize(entry.Arguments, WebJson)));

    private static IReadOnlyList<(string Tool, Dictionary<string, object?> Arguments)> TimelineCalls() =>
    [
        ("KeepSpans", new() { ["spans"] = "p1,p2,p3,p4,p5", ["reason"] = "the strongest takes" }),
        ("RemoveSpan", new() { ["span"] = "p7", ["reason"] = "a repeat of p3" }),
        ("RemoveSpan", new() { ["span"] = "p11", ["reason"] = "camera shake" }),
        ("PlaceMusic", new() { ["track"] = "x1", ["anchor"] = "e4", ["intensity"] = "Balanced", ["ducking"] = "Light", ["fit"] = "LoopToFit" }),
        ("PlaceSound", new() { ["clip"] = "x3", ["anchor"] = "e9", ["volume"] = "Normal", ["timing"] = "OnCut" }),
        ("PlaceSound", new() { ["clip"] = "x7", ["anchor"] = "e15", ["volume"] = "Subtle", ["timing"] = "Lag" }),
        ("AddTitle", new() { ["text"] = "Turn one idea into a week of clips", ["anchor"] = "e12", ["kind"] = "LowerThird", ["hold"] = "Medium" }),
        ("AddTitle", new() { ["text"] = "No editing skills needed", ["anchor"] = "e21", ["kind"] = "Callout", ["hold"] = "Short" }),
        ("AddMove", new() { ["move"] = "PushIn", ["anchor"] = "e4", ["intensity"] = "Subtle", ["length"] = "Medium" }),
        ("AddMove", new() { ["move"] = "PanRight", ["anchor"] = "e18", ["intensity"] = "Normal", ["length"] = "Long" }),
        ("SetLook", new() { ["look"] = "Warm", ["anchor"] = "e1", ["strength"] = "Subtle", ["shadowTone"] = "Lifted" }),
        ("AddFlash", new() { ["anchor"] = "e15", ["intensity"] = "Strong", ["length"] = "Short", ["colour"] = "White" }),
        ("ApplyRegionEffect", new() { ["region"] = "r1", ["anchor"] = "e9", ["effect"] = "blur" }),
        ("ApplyRegionEffect", new() { ["region"] = "r2", ["anchor"] = "e21", ["effect"] = "highlight" }),
        ("AddRamp", new() { ["span"] = "p18", ["ramp"] = "SlowMo", ["intensity"] = "Strong", ["length"] = "Medium" }),
        ("FollowSubject", new() { ["subject"] = "k2", ["anchor"] = "e7" }),
        ("AddNote", new() { ["text"] = "Check the logo is inside the safe area", ["anchor"] = "e21", ["kind"] = "request" }),
        ("ReviseItem", new() { ["item"] = "i3", ["intensity"] = "Strong", ["reason"] = "too quiet under the music" }),
        ("RemoveItem", new() { ["item"] = "i8", ["reason"] = "the beat moved" }),
        ("AddGraphicAsset", new() { ["asset"] = "x12", ["anchor"] = "e12", ["kind"] = "Title", ["hold"] = "Hold" }),
    ];
}
