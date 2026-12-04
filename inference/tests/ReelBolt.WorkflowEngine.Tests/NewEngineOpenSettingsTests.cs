#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using ReelBolt.Shared.Briefs;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Styles;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.Apps;
using ReelBolt.WorkflowEngine.Tests.AppInputs;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>On the new engine a compile setting the run timeline does not carry yet is refused in plain words at the start; the defaults are not.</summary>
public class NewEngineOpenSettingsTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    /// <summary>The covered recipes that have a compile step, each as its key and its real steps (the catalog's own configs, enums as words).</summary>
    public static IEnumerable<object[]> CoveredWithCompile() =>
        NewEngine.CoveredKeys.Where(k => !BranchJudged.Contains(k)).Where(k => WorkflowTemplateCatalog.GetByKey(k)!.Steps.Any(s => s.StepType == StepType.VideoCompile)).Select(k => new object[] { k });

    /// <summary>The covered recipes with a compile branch the run's inputs can rule out: their start check is judged on the branches the run reaches.</summary>
    internal static readonly string[] BranchJudged = [VideoAppTemplates.EditMyVideoKey, VideoAppTemplates.EffectsOnAClipKey];

    private static List<WorkflowStep> RealSteps(string key) => RecipeSteps.Of(key);

    /// <summary>The recipe's steps with every compile step's real config plus one member set (a raw JSON value), or its config replaced.</summary>
    private static List<WorkflowStep> With(string key, string member, string rawValue)
    {
        List<WorkflowStep> steps = RealSteps(key);
        foreach (WorkflowStep step in steps.Where(s => s.StepType == StepType.VideoCompile))
        {
            JsonObject config = JsonNode.Parse(step.VideoCompileConfigJson ?? "{}")!.AsObject();
            config[member] = JsonNode.Parse(rawValue);
            step.VideoCompileConfigJson = config.ToJsonString();
        }

        return steps;
    }

    private static List<WorkflowStep> Replaced(string key, string? json)
    {
        List<WorkflowStep> steps = RealSteps(key);
        foreach (WorkflowStep step in steps.Where(s => s.StepType == StepType.VideoCompile))
            step.VideoCompileConfigJson = json;
        return steps;
    }

    private static VideoCompileStepConfig Defaults() => JsonSerializer.Deserialize<VideoCompileStepConfig>("{}", VideoCompileParityInventory.ConfigJson)!;

    /// <summary>A value that differs from the member's default, as raw JSON, for any member type.</summary>
    private static string Sample(PropertyInfo prop)
    {
        Type type = Nullable.GetUnderlyingType(prop.PropertyType) ?? prop.PropertyType;
        if (type == typeof(bool)) return JsonSerializer.Serialize(!(prop.GetValue(Defaults()) as bool? ?? false));
        if (type == typeof(string)) return "\"zz-sample\"";
        if (type == typeof(int) || type == typeof(long)) return "7";
        if (type == typeof(double)) return "0.37";
        if (type == typeof(Guid)) return $"\"{Guid.NewGuid()}\"";
        if (type.IsEnum)
        {
            object current = prop.GetValue(Defaults()) ?? Enum.GetValues(type).GetValue(0)!;
            return JsonSerializer.Serialize(Enum.GetValues(type).Cast<object>().First(v => !v.Equals(current)).ToString());
        }

        if (type == typeof(ExtractInputRef)) return """{"from":"Step","stepOrder":3}""";
        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IReadOnlyList<>))
            return type.GetGenericArguments()[0] == typeof(string) ? "[\"face\"]" : "[{}]";
        return "{}";
    }

    private static string CamelOf(string member) => JsonNamingPolicy.CamelCase.ConvertName(member);

    [Theory]
    [MemberData(nameof(CoveredWithCompile))]
    public void A_covered_recipes_real_compile_config_is_read_and_not_refused(string key)
    {
        List<WorkflowStep> steps = RealSteps(key);
        foreach (WorkflowStep step in steps.Where(s => s.StepType == StepType.VideoCompile))
            VideoCompileParityInventory.TryMembersSet(step.VideoCompileConfigJson, out _).Should().BeTrue(key + ": its enums are words");

        NewEngine.UnavailableSettings(steps, null, out bool unreadable).Should().BeEmpty(key);
        unreadable.Should().BeFalse();
        NewEngine.CheckStart(true, false, key, steps, new RunSettingContext(null, null)).Should().BeNull(key);
    }

    [Fact]
    public void There_is_a_covered_recipe_with_a_compile_step_to_test_on()
    {
        CoveredWithCompile().Should().NotBeEmpty();
    }

    [Theory]
    [MemberData(nameof(CoveredWithCompile))]
    public void A_real_covered_config_with_one_open_member_added_is_refused_in_plain_words(string key)
    {
        // Open members read from the inventory at run time, so the test holds as members move to Parity.
        (string Member, string Raw, string Label)[] cases = [.. OpenSettingExamples.Open(4).Select(e => (e.CamelName, e.RawValue, e.Label))];
        foreach ((string member, string raw, string label) in cases)
        {
            NewEngine.StartRefusal? refusal = NewEngine.CheckStart(true, false, key, With(key, member, raw), new RunSettingContext(null, null));
            refusal.Should().NotBeNull(key + " " + member);
            refusal!.Code.Should().Be(NewEngine.OffCode);
            refusal.Message.Should().Contain(label).And.NotContain(NewEngine.OffCode).And.NotContain(char.ToUpperInvariant(member[0]) + member[1..]);
        }
    }

    [Fact]
    public void Every_open_member_set_to_a_non_default_value_is_refused_and_named_by_its_label()
    {
        string key = CoveredWithCompile().Select(o => (string)o[0]).First();
        foreach (PropertyInfo prop in typeof(VideoCompileStepConfig).GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (!VideoCompileParityInventory.Entries.TryGetValue(prop.Name, out ParityInventoryEntry? entry) || entry.Status != ParityStatus.Open) continue;
            if (!prop.CanWrite) continue; // derived from another member (the clamped cap height), refused through it
            List<WorkflowStep> steps = With(key, CamelOf(prop.Name), Sample(prop));
            NewEngine.UnavailableSettings(steps, null, out _).Should().Contain(prop.Name, "the sample must differ from the default: " + prop.Name);

            NewEngine.StartRefusal? refusal = NewEngine.CheckStart(true, false, key, steps, new RunSettingContext(null, null));
            refusal.Should().NotBeNull(prop.Name);
            refusal!.Code.Should().Be(NewEngine.OffCode, prop.Name);
            refusal.Message.Should().Contain(VideoCompileParityInventory.LabelOf(prop.Name), prop.Name);
        }
    }

    [Fact]
    public void Every_open_member_has_a_plain_label_with_no_code_in_it()
    {
        AssertOpenLabels(VideoCompileParityInventory.Entries, VideoCompileParityInventory.Labels);

        Dictionary<string, ParityInventoryEntry> entries = new(StringComparer.Ordinal)
        {
            ["SyntheticOpenMember"] = new("SyntheticOpenMember", ParityStatus.Open, "synthetic for this test", null),
        };
        Dictionary<string, string> labels = new(StringComparer.Ordinal)
        {
            ["SyntheticOpenMember"] = "a synthetic customer setting",
        };
        AssertOpenLabels(entries, labels);

        labels["SyntheticOpenMember"] = "syntheticOpenMember";
        FluentActions.Invoking(() => AssertOpenLabels(entries, labels))
            .Should().Throw<Exception>("an Open member's label must be words, not its member name");
    }

    private static void AssertOpenLabels(
        IReadOnlyDictionary<string, ParityInventoryEntry> entries, IReadOnlyDictionary<string, string> labels)
    {
        foreach (string member in entries.Values.Where(e => e.Status == ParityStatus.Open).Select(e => e.Member))
        {
            labels.Should().ContainKey(member);
            string label = labels[member];
            label.Should().NotBeNullOrWhiteSpace();
            Regex.IsMatch(label, "[a-z][A-Z]").Should().BeFalse(member + ": a label is words, not a member name");
            label.Should().NotContain("_");
        }
    }

    [Fact]
    public void At_most_eight_settings_are_named_and_the_rest_are_counted()
    {
        string[] ten = [.. VideoCompileParityInventory.Entries.Values.Where(e => e.Member != "ClampedMinOverlayCapHeightPct")
            .Select(e => e.Member).GroupBy(VideoCompileParityInventory.LabelOf).Select(g => g.First()).Take(10)];
        ten.Should().HaveCount(10, "the formatter names at most eight distinct labels whatever their status");
        string message = NewEngine.UnavailableMessage(ten);
        int hidden = Math.Max(0, ten.Length - 8);
        if (hidden > 0) message.Should().Contain($"and {hidden} more");
        else message.Should().NotContain("more");
        ten.Take(Math.Min(8, ten.Length)).Select(VideoCompileParityInventory.LabelOf).Should().OnlyContain(l => message.Contains(l));
        ten.Skip(8).Select(VideoCompileParityInventory.LabelOf).Should().OnlyContain(l => !message.Contains(l));
        if (OpenSettingExamples.Open() is [OpenSettingExamples.Example open])
            NewEngine.UnavailableMessage([open.Member]).Should().NotContain("more").And.NotContain(open.Member);
    }

    [Theory]
    [InlineData("{\"maxOverlays\":\"many\"}")]
    [InlineData("[1,2]")]
    [InlineData("not json")]
    [InlineData("\"text\"")]
    public void A_config_that_cannot_be_read_is_refused_never_counted_as_unset(string json)
    {
        string key = CoveredWithCompile().Select(o => (string)o[0]).First();
        NewEngine.StartRefusal? refusal = NewEngine.CheckStart(true, false, key, Replaced(key, json), new RunSettingContext(null, null));
        refusal.Should().NotBeNull();
        refusal!.Code.Should().Be(NewEngine.OffCode);
        refusal.Message.Should().Be(NewEngine.UnreadableMessage);
        NewEngine.CheckStart(false, false, key, Replaced(key, json), new RunSettingContext(null, null)).Should().BeNull("the switch off judges nothing");
    }

    [Fact]
    public void An_empty_list_is_unset_and_a_filled_one_is_refused()
    {
        string key = CoveredWithCompile().Select(o => (string)o[0]).First();
        NewEngine.UnavailableSettings(With(key, "censorLabels", "[]"), null, out _).Should().BeEmpty();
        NewEngine.UnavailableSettings(With(key, "mediaOverlays", "[]"), null, out _).Should().BeEmpty();
        NewEngine.UnavailableSettings(With(key, "censorLabels", "[\"face\"]"), null, out _).Should().BeEmpty();
        NewEngine.UnavailableSettings(With(key, "subjectSafeArea", "0.1"), null, out _).Should().BeEmpty("the safe-area pad is carried");
        NewEngine.UnavailableSettings(With(key, "canvasFill", "\"Blur\""), null, out _).Should().BeEmpty("the blurred fill is carried");
        NewEngine.UnavailableSettings(With(key, "motionPlan", "{\"from\":\"Step\",\"stepOrder\":3}"), null, out _).Should().BeEmpty("the motion plan's cues are carried");
        NewEngine.UnavailableSettings(With(key, "dynamics", "{}"), null, out _).Should().BeEmpty("the dynamics plan's moves and whips are carried");
    }

    [Fact]
    public void A_member_at_parity_or_not_carried_is_not_refused_and_the_switch_off_changes_nothing()
    {
        string key = CoveredWithCompile().Select(o => (string)o[0]).First();
        NewEngine.UnavailableSettings(With(key, "crf", "30"), null, out _).Should().BeEmpty();
        NewEngine.UnavailableSettings(With(key, "programFadeInMs", "123"), null, out _).Should().BeEmpty();
        OpenSettingExamples.Example parity = OpenSettingExamples.AtParity();
        NewEngine.UnavailableSettings(With(key, parity.CamelName, parity.RawValue), null, out _).Should().BeEmpty(parity.Member);
        if (OpenSettingExamples.Open() is [OpenSettingExamples.Example open])
        {
            NewEngine.CheckStart(false, false, key, With(key, open.CamelName, open.RawValue), new RunSettingContext(null, null)).Should().BeNull();
            NewEngine.CheckStart(true, false, key, With(key, open.CamelName, open.RawValue)).Should().BeNull("the plain start check judges recipes, not settings");
        }
    }

    [Fact]
    public void No_open_setting_is_app_bindable_so_a_bound_app_input_cannot_set_one()
    {
        foreach (string member in VideoCompileParityInventory.Entries.Values.Where(e => e.Status == ParityStatus.Open).Select(e => e.Member))
        {
            typeof(VideoCompileStepConfig).GetProperty(member)!.GetCustomAttributes(true)
                .Any(a => a.GetType().Name == "AppBindableAttribute").Should().BeFalse(member);
        }
    }

    [Theory]
    [InlineData("true")]
    [InlineData("false")]
    public void A_bound_app_input_that_sets_a_carried_member_is_not_refused_before_the_snapshot(string value)
    {
        string key = CoveredWithCompile().Select(o => (string)o[0]).First();
        List<WorkflowStep> steps = With(key, "appInputs", """{"enableCaptions":"fade"}""");
        AppManifest manifest = AppInputsTestKit.Manifest(AppInputsTestKit.Input("fade", "toggle", "Fade out"));
        StoredRunBrief brief = new() { Inputs = AppInputsTestKit.Values(("fade", value)) };

        NewEngine.StartRefusal? refusal = NewEngine.CheckStart(true, false, key, NewEngine.BoundCopy(steps, manifest, brief), new RunSettingContext(null, brief));
        refusal.Should().BeNull("captions are carried by the run timeline");

        NewEngine.CheckStart(true, false, key, NewEngine.BoundCopy(steps, manifest, null), new RunSettingContext(null, null)).Should().BeNull("with no values the stored recipe alone is judged");
    }

    [Fact]
    public void An_app_with_a_model_input_is_judged_bound_only_with_the_models_resolved()
    {
        Guid capability = Guid.NewGuid(), provider = Guid.NewGuid();
        AppManifest manifest = AppInputsTestKit.Manifest(
            AppInputsTestKit.Input("fade", "toggle", "Fade out"),
            AppInputsTestKit.Input("videoModel", "model", "Video model", capability: "VideoGeneration"));
        List<WorkflowStep> steps =
        [
            new() { Id = Guid.NewGuid(), StepOrder = 1, StepType = StepType.VideoGenerate,
                VideoGenerateConfigJson = """{"planSource":"Inline","inlinePrompt":"x","durationSeconds":6,"ratio":"16:9","takes":1,"appInputs":{"@model":"videoModel"}}""" },
            new() { Id = Guid.NewGuid(), StepOrder = 2, StepType = StepType.VideoCompile, VideoCompileConfigJson = """{"mode":"Reencode","appInputs":{"enableCaptions":"fade"}}""" },
        ];
        StoredRunBrief brief = new() { Inputs = AppInputsTestKit.Values(("fade", "true"), ("videoModel", $"\"{capability}\"")) };

        NewEngine.UnavailableSettings(NewEngine.BoundCopy(steps, manifest, brief), null, out _).Should().BeEmpty("without the resolver the model value does not bind");
        NewEngine.UnavailableSettings(
                NewEngine.BoundCopy(steps, manifest, brief, (id, cap, step) => id == "videoModel" && cap == capability ? new AppModelTarget(provider, "m") : null), null, out _)
            .Should().BeEmpty("a carried caption setting refuses nothing with the model resolved");
    }

    [Fact]
    public void A_style_or_brief_that_sets_a_carried_member_refuses_nothing()
    {
        string key = CoveredWithCompile().Select(o => (string)o[0]).First();
        List<WorkflowStep> plain = RealSteps(key);
        StyleConfig smooth = new() { Editing = StyleEditing.SmoothTransitions };
        NewEngine.CheckStart(true, false, key, plain, new RunSettingContext(smooth, null))
            .Should().BeNull("transitions between shots are carried by the timeline, so a smooth-transitions style refuses nothing");
        NewEngine.CheckStart(true, false, key, plain, new RunSettingContext(new StyleConfig { Dynamics = StyleDynamics.Fast }, null))
            .Should().BeNull("a fast style turns the motion plan on and the dynamics moves and whips are carried");
        NewEngine.CheckStart(true, false, key, plain, new RunSettingContext(null, new StoredRunBrief { Pace = "fast" }))
            .Should().BeNull("the brief's pace sets dynamics, which is carried");

        NewEngine.CheckStart(true, false, key, plain, new RunSettingContext(null, new StoredRunBrief { OverlayCardAudio = "mute" }))
            .Should().BeNull("a card that mutes the film's sound is carried by the timeline, so the brief's choice refuses nothing");

        NewEngine.CheckStart(true, false, key, plain, new RunSettingContext(new StyleConfig { Editing = StyleEditing.JumpCuts }, new StoredRunBrief()))
            .Should().BeNull("a style or brief that sets nothing open refuses nothing");
    }

    [Theory]
    [InlineData(RunOutputFormat.Vertical)]
    [InlineData(RunOutputFormat.Square)]
    [InlineData(RunOutputFormat.Portrait)]
    [InlineData(RunOutputFormat.Landscape)]
    public void A_run_chosen_output_format_is_carried_and_refuses_nothing(RunOutputFormat format)
    {
        string key = CoveredWithCompile().Select(o => (string)o[0]).First();
        List<WorkflowStep> plain = RealSteps(key);
        NewEngine.CheckStart(true, false, key, plain, new RunSettingContext(null, null, false, RunOutputFormat.Original))
            .Should().BeNull("the original format writes nothing into the compile");
        NewEngine.CheckStart(true, false, key, plain, new RunSettingContext(null, null, true, format))
            .Should().BeNull(format + ": the run timeline lays the compile's canvas and fit");
        NewEngine.CheckStart(false, false, key, plain, new RunSettingContext(null, null, true, format))
            .Should().BeNull("the switch off reads no format");
    }

    [Fact]
    public void A_recipe_setting_an_open_member_says_to_reset_it_and_names_the_recipe()
    {
        string key = CoveredWithCompile().Select(o => (string)o[0]).First();
        string message = NewEngine.CheckStart(
            true, false, key, With(key, "audioCodec", "\"opus\""),
            new RunSettingContext(new StyleConfig { Dynamics = StyleDynamics.Fast }, new StoredRunBrief()))!.Message;
        message.Should().Contain(VideoCompileParityInventory.LabelOf(nameof(VideoCompileStepConfig.AudioCodec))).And.Contain("Reset it to the default")
            .And.NotContain("editing style").And.NotContain("in this run's brief");
    }
}
