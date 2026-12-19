using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using Xunit;

namespace ReelBolt.Engine.Local.Tests;

public sealed class StoredRowShapeGuardTests
{
    private static readonly Regex DirectParse = new(@"JsonSerializer\.Deserialize|JsonDocument\.Parse|JsonNode\.Parse|JsonSerializer\.SerializeToElement\(\s*JsonDocument", RegexOptions.Compiled);

    private static readonly Regex ScreeningFile = new(@"(Screening|CutPoint|Cutpoints|Audio|OnScreenText|Transition|AnalysisReader\.Text)", RegexOptions.Compiled);

    private static readonly (string File, int Count, string Why)[] Exempt =
    [
        ("ReelBolt.Shared/Analysis/StoredRowShape.cs", int.MaxValue, "the shared check itself"),
        ("ReelBolt.Shared/Analysis/ScreeningJoinKinds.cs", 1, "shot_captions, shot_look and subtitle_track: own root and list check, throws JsonException"),
        ("ReelBolt.Shared/Analysis/ScreeningJoinModel.cs", 1, "per-shot caption and look entries: own list check, an entry of the wrong shape is skipped and counted"),
        ("ReelBolt.Shared/Analysis/OnScreenTextSheets.cs", 1, "a vision model's answer, not a stored row"),
        ("ReelBolt.Shared/Analysis/ScreeningJoin.cs", 3, "the join's own output rows, not stored rows"),
    ];

    private static string SourceRoot([CallerFilePath] string here = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", "..", "src"));

    private static IEnumerable<string> Roots(string src) =>
    [
        Path.Combine(src, "ReelBolt.Shared", "Analysis"),
        Path.Combine(src, "ReelBolt.Inference.Api", "Services", "Analysis"),
        Path.Combine(src, "ReelBolt.Engine.Local"),
        Path.Combine(src, "ReelBolt.WorkflowEngine", "Services", "Video"),
    ];

    [Fact]
    public void Guard_every_screening_kind_parses_a_stored_row_through_the_shared_shape_check()
    {
        string src = SourceRoot();
        List<string> offenders = [];
        foreach (string root in Roots(src))
        {
            foreach (string path in Directory.EnumerateFiles(root, "*.cs", SearchOption.TopDirectoryOnly))
            {
                string name = Path.GetFileName(path);
                if (!ScreeningFile.IsMatch(name)) continue;
                string relative = Path.GetRelativePath(src, path).Replace('\\', '/');
                int count = File.ReadAllLines(path).Count(l => !l.TrimStart().StartsWith("//", StringComparison.Ordinal) && DirectParse.IsMatch(l));
                int allowed = Exempt.FirstOrDefault(e => e.File == relative).Count;
                if (count > allowed) offenders.Add($"{relative}: {count} direct parse(s), {allowed} allowed");
            }
        }

        offenders.Should().BeEmpty("a stored screening row is parsed only by StoredRowShape, which answers `<kind>_result_unreadable` for a wrong shape; add an exemption only for something that is not a stored screening row");
    }
}

public sealed class StoredRowShapeKindTests
{
    public static TheoryData<string, string> Shapes()
    {
        TheoryData<string, string> data = [];
        string[] kinds = ["transitions", "cutpoints", "audio", "text"];
        string[] jsons = ["{}", "[]", "null"];
        foreach (string kind in kinds)
            foreach (string json in jsons) data.Add(kind, json);
        data.Add("transitions", "{\"shots\":[null],\"boundaries\":[]}");
        data.Add("cutpoints", "{\"version\":\"cutpoints-1\",\"candidates\":[null],\"noCut\":[]}");
        data.Add("audio", "{\"spans\":[null],\"events\":[],\"tempo\":{},\"binDbfs\":[],\"seconds\":[]}");
        data.Add("text", "{\"items\":[null]}");
        data.Add("text", "{\"items\":null}");
        return data;
    }

    [Theory]
    [MemberData(nameof(Shapes))]
    public void A_wrong_shape_row_is_refused_by_the_shared_check_with_the_named_code(string kind, string json)
    {
        Exception? thrown = Record.Exception(() =>
        {
            switch (kind)
            {
                case "transitions": ReelBolt.Shared.Analysis.StoredRowShape.Transitions(json); break;
                case "cutpoints": ReelBolt.Shared.Analysis.StoredRowShape.Cutpoints(json); break;
                case "audio": ReelBolt.Shared.Analysis.StoredRowShape.Audio(json); break;
                default: ReelBolt.Shared.Analysis.StoredRowShape.Text(json); break;
            }
        });

        thrown.Should().BeOfType<System.Text.Json.JsonException>();
        ReelBolt.Shared.Analysis.StoredRowShape.Code(kind).Should().Be($"{kind}_result_unreadable");
    }
}
