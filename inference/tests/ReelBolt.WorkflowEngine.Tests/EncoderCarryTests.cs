#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Editing.Silence;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.Apps;
using ReelBolt.WorkflowEngine.Data;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>
/// The encoder settings of a compile under the new engine (N18): each mapped member reaches the run-timeline render that replaces the compile, through
/// <see cref="NewEngine.CarryEncodeSettings"/>; each refused member is Open and named by the start check. A member whose carry is dropped leaves the
/// render with the edition's own value, so its row here fails.
/// </summary>
public class EncoderCarryTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };
    private static readonly JsonSerializerOptions CompileJson = VideoCompileParityInventory.ConfigJson;

    public sealed record Mapped(string Member, Func<VideoCompileStepConfig, VideoCompileStepConfig> Set, string JsonPath, string Expected);

    private static VideoCompileStepConfig Base() => new(Version: 1, Decision: new ExtractInputRef(ExtractInputSource.Step, StepOrder: 2), AnalysisStepOrder: 1);

    public static IEnumerable<object[]> MappedMembers() =>
    [
        [new Mapped("RateControl", c => c with { RateControl = TimelineRenderRateControl.Capped, VideoBitrateKbps = 4000 }, "encode.rateControl", "Capped")],
        [new Mapped("VideoBitrateKbps", c => c with { RateControl = TimelineRenderRateControl.Capped, VideoBitrateKbps = 4000 }, "encode.videoBitrateKbps", "4000")],
        [new Mapped("Crf", c => c with { Crf = 23 }, "encode.crf", "23")],
        [new Mapped("Preset", c => c with { Preset = "slow" }, "encode.speed", "Slow")],
        [new Mapped("VideoCodec", c => c with { VideoCodec = "libx265" }, "encode.codec", "H265")],
        [new Mapped("AudioCodec", c => c with { AudioCodec = "libmp3lame" }, "encode.audioCodec", "Mp3")],
        [new Mapped("EncodeStage", c => c with { EncodeStage = CompileEncodeStage.Plan }, "encode.stage", "Plan")],
        [new Mapped("OutputFileName", c => c with { OutputFileName = "launch-cut.mp4" }, "outputFileName", "launch-cut.mp4")],
        [new Mapped("RegisterProjectFile", c => c with { RegisterProjectFile = false }, "registerProjectFile", "false")],
    ];

    private static (WorkflowStep Compile, WorkflowStep Render) Steps(VideoCompileStepConfig compile)
    {
        WorkflowStep c = new() { Id = Guid.NewGuid(), StepOrder = 3, StepType = StepType.VideoCompile, VideoCompileConfigJson = JsonSerializer.Serialize(compile, CompileJson) };
        WorkflowStep r = new()
        {
            Id = Guid.NewGuid(),
            StepOrder = 9,
            StepType = StepType.TimelineRender,
            TimelineRenderConfigJson = """{"version":1,"useRunTimeline":true,"outputFileName":"film.mp4"}"""
        };
        return (c, r);
    }

    private static JsonObject Carried(VideoCompileStepConfig compile, string? runFileName = null)
    {
        (WorkflowStep c, WorkflowStep r) = Steps(compile);
        NewEngine.CarryEncodeSettings([c, r], runFileName).Should().BeEmpty();
        return JsonNode.Parse(r.TimelineRenderConfigJson)!.AsObject();
    }

    private static JsonNode? At(JsonObject config, string path)
    {
        JsonNode? node = config;
        foreach (string part in path.Split('.')) node = (node as JsonObject)?[part];
        return node;
    }

    [Theory]
    [MemberData(nameof(MappedMembers))]
    public void A_mapped_encoder_setting_reaches_the_converteds_render_config(Mapped m)
    {
        VideoCompileStepConfig compile = m.Set(Base());
        VideoCompileParityInventory.MembersSet(compile).Should().Contain(m.Member);
        JsonObject render = Carried(compile);
        At(render, m.JsonPath)?.ToJsonString().Trim('"').Should().Be(m.Expected, $"{m.Member} must reach the render's Encode contract");
    }

    [Fact]
    public void The_compiles_default_encode_is_carried_not_the_renders_own_default()
    {
        JsonObject render = Carried(Base(), "Spring teaser - run 2.mp4");
        At(render, "encode.crf")!.GetValue<int>().Should().Be(20, "the compile's default CRF 20, not the render's 18");
        At(render, "encode.speed")!.GetValue<string>().Should().Be("Fast", "the compile's default veryfast preset, not the render's Medium");
        At(render, "encode.codec")!.GetValue<string>().Should().Be("H264");
        At(render, "encode.rateControl").Should().BeNull("the compile set no rate control");
        At(render, "encode.videoBitrateKbps").Should().BeNull();
        render["outputFileName"]!.GetValue<string>().Should().Be("Spring teaser - run 2.mp4", "the compile's default name is the workflow's name and run number");
        render["registerProjectFile"]!.GetValue<bool>().Should().BeTrue();
    }

    [Fact]
    public void A_name_the_compile_and_the_render_would_clean_differently_is_delivered_under_the_compiles_name()
    {
        const string raw = "café final.mp4";
        string expected = VideoCompileStepExecutor.SanitizeOutputFileName(raw);
        expected.Should().Be("caf__final.mp4");
        TimelineEncodeCarry.SafeFileName(raw).Should().Be(expected, "the carried name must be the compile's own sanitized name");

        JsonObject render = Carried(Base() with { OutputFileName = raw }, "Spring teaser - run 2.mp4");
        render["outputFileName"]!.GetValue<string>().Should().Be(expected);
    }

    [Fact]
    public async Task The_run_file_name_is_read_in_a_live_scope_and_survives_its_disposal()
    {
        var services = new ServiceCollection();
        string database = Guid.NewGuid().ToString();
        services.AddDbContext<WorkflowEngineDbContext>(o => o.UseInMemoryDatabase(database));
        await using ServiceProvider provider = services.BuildServiceProvider();

        Guid definitionId = Guid.NewGuid(), projectId = Guid.NewGuid();
        var earlier = new WorkflowExecution { Id = Guid.NewGuid(), WorkflowDefinitionId = definitionId, ProjectId = projectId, StartedAt = new DateTime(2026, 10, 1) };
        var current = new WorkflowExecution { Id = Guid.NewGuid(), WorkflowDefinitionId = definitionId, ProjectId = projectId, StartedAt = new DateTime(2026, 10, 4) };
        using (IServiceScope seed = provider.CreateScope())
        {
            WorkflowEngineDbContext db = seed.ServiceProvider.GetRequiredService<WorkflowEngineDbContext>();
            db.WorkflowDefinitions.Add(new WorkflowDefinition { Id = definitionId, Name = "Spring teaser", ProjectId = projectId });
            db.WorkflowExecutions.AddRange(earlier, current);
            await db.SaveChangesAsync();
        }

        string? name = await VideoCompileStepExecutor.ResolveRunFileNameAsync(
            provider.GetRequiredService<IServiceScopeFactory>(), current, 0, NullLogger.Instance, default);
        name.Should().Be("Spring teaser - run 2.mp4", "the query must run inside the live scope that resolves the context");
    }

    [Fact]
    public void A_custom_output_name_and_the_registration_choice_reach_the_render()
    {
        JsonObject render = Carried(Base() with { OutputFileName = "launch-cut.mp4", RegisterProjectFile = false }, "Spring teaser - run 2.mp4");
        render["outputFileName"]!.GetValue<string>().Should().Be("launch-cut.mp4", "a name the author chose is kept verbatim");
        render["registerProjectFile"]!.GetValue<bool>().Should().BeFalse();
    }

    [Fact]
    public async Task The_run_file_name_carried_to_the_render_is_the_compiles_own()
    {
        await using WorkflowEngineDbContext db = new(new DbContextOptionsBuilder<WorkflowEngineDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        Guid definitionId = Guid.NewGuid();
        db.WorkflowDefinitions.Add(new WorkflowDefinition { Id = definitionId, Name = "Spring teaser", ProjectId = Guid.NewGuid() });
        var earlier = new WorkflowExecution { Id = Guid.NewGuid(), WorkflowDefinitionId = definitionId, ProjectId = Guid.NewGuid(), StartedAt = new DateTime(2026, 10, 1) };
        var current = new WorkflowExecution { Id = Guid.NewGuid(), WorkflowDefinitionId = definitionId, ProjectId = earlier.ProjectId, StartedAt = new DateTime(2026, 10, 4) };
        db.WorkflowExecutions.AddRange(earlier, current);
        await db.SaveChangesAsync();

        string? name = await VideoCompileStepExecutor.ResolveRunFileNameAsync(db, current, 0, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, default);
        name.Should().Be("Spring teaser - run 2.mp4");

        (WorkflowStep c, WorkflowStep r) = Steps(Base());
        NewEngine.CarryEncodeSettings([c, r], name).Should().BeEmpty();
        JsonNode.Parse(r.TimelineRenderConfigJson)!["outputFileName"]!.GetValue<string>().Should().Be(name);
    }

    [Fact]
    public void A_codec_the_render_contract_cannot_encode_is_refused_by_name_at_the_start()
    {
        string key = CoveredKey();
        List<WorkflowStep> steps = RecipeSteps.Of(key);
        foreach (WorkflowStep step in steps.Where(s => s.StepType == StepType.VideoCompile))
        {
            JsonObject config = JsonNode.Parse(step.VideoCompileConfigJson ?? "{}")!.AsObject();
            config["videoCodec"] = "libvpx-vp9";
            step.VideoCompileConfigJson = config.ToJsonString();
        }

        NewEngine.UnavailableSettings(steps, null, out _).Should().Contain("VideoCodec");
        NewEngine.StartRefusal? refusal = NewEngine.CheckStart(true, false, key, steps, new RunSettingContext(null, null));
        refusal.Should().NotBeNull();
        refusal!.Code.Should().Be(NewEngine.OffCode);
        refusal.Message.Should().Contain(VideoCompileParityInventory.LabelOf("VideoCodec"));
    }

    [Fact]
    public void A_silence_trim_that_mutes_is_carried_and_not_refused_at_the_start()
    {
        string key = CoveredKey();
        List<WorkflowStep> steps = RecipeSteps.Of(key);
        foreach (WorkflowStep step in steps.Where(s => s.StepType == StepType.VideoCompile))
        {
            JsonObject config = JsonNode.Parse(step.VideoCompileConfigJson ?? "{}")!.AsObject();
            config["silenceTrim"] = new JsonObject { ["mode"] = "Mute" };
            step.VideoCompileConfigJson = config.ToJsonString();
        }

        NewEngine.UnavailableSettings(steps, null, out _).Should().NotContain("SilenceTrim");
        NewEngine.CheckStart(true, false, key, steps, new RunSettingContext(null, null)).Should().BeNull();
        TimelineEncodeCarry.RefusedMembers(Base() with { SilenceTrim = new SilencePolicy(Mode: SilenceTrimMode.Mute) })
            .Should().NotContain("SilenceTrim", "the compile's mute spans are carried on the run timeline's dialogue track");
    }

    [Theory]
    [InlineData(SilenceTrimMode.Remove)]
    [InlineData(SilenceTrimMode.Cap)]
    [InlineData(SilenceTrimMode.Pad)]
    public void A_silence_trim_that_cuts_is_carried_in_the_kept_spans_and_is_not_refused(SilenceTrimMode mode)
    {
        TimelineEncodeCarry.RefusedMembers(Base() with { SilenceTrim = new SilencePolicy(Mode: mode) })
            .Should().NotContain("SilenceTrim", $"{mode} is already in the kept spans the run timeline keeps");
    }

    [Fact]
    public void A_rendered_compile_set_to_mute_silence_is_carried_and_not_refused()
    {
        (WorkflowStep compile, _) = Steps(Base() with { SilenceTrim = new SilencePolicy(Mode: SilenceTrimMode.Mute) });

        NewEngine.RenderTimeRefusal([compile], null).Should().BeNull();
        NewEngine.RenderTimeRefusal([compile], new HashSet<Guid> { compile.Id }).Should().BeNull(
            "a compile the run actually reached is judged the same way");
    }

    [Fact]
    public void A_rendered_compile_set_to_cut_silence_is_not_refused()
    {
        (WorkflowStep compile, _) = Steps(Base() with { SilenceTrim = new SilencePolicy(Mode: SilenceTrimMode.Remove) });

        NewEngine.RenderTimeRefusal([compile], null).Should().BeNull(
            "Remove is already in the kept spans the run timeline keeps");
    }

    [Fact]
    public void A_copy_audio_codec_is_carried_by_name_and_accepted_for_the_render_to_ignore_with_a_warning()
    {
        JsonObject render = Carried(Base() with { AudioCodec = "copy" });
        At(render, "encode.audioCodec")!.GetValue<string>().Should().Be("Copy", "copy is carried as itself, never silently swapped for another codec");

        TimelineRenderStepConfig config = JsonSerializer.Deserialize<TimelineRenderStepConfig>(render.ToJsonString(), Web)!;
        config.Validate().Should().BeEmpty("accepted, as the compile accepted the setting");
    }

    [Fact]
    public void Compiles_that_disagree_on_the_audio_codec_are_not_carried_in_silence()
    {
        (WorkflowStep one, WorkflowStep render) = Steps(Base() with { AudioCodec = "libmp3lame" });
        WorkflowStep two = new() { Id = Guid.NewGuid(), StepOrder = 5, StepType = StepType.VideoCompile, VideoCompileConfigJson = JsonSerializer.Serialize(Base() with { AudioCodec = "aac" }, CompileJson) };
        NewEngine.CarryEncodeSettings([one, render, two], null).Should().Contain("AudioCodec");
    }

    [Fact]
    public void An_encode_once_pair_carries_one_final_stage_for_its_one_render()
    {
        (WorkflowStep plan, WorkflowStep render) = Steps(Base() with { EncodeStage = CompileEncodeStage.Plan });
        WorkflowStep final = new() { Id = Guid.NewGuid(), StepOrder = 5, StepType = StepType.VideoCompile, VideoCompileConfigJson = JsonSerializer.Serialize(Base() with { EncodeStage = CompileEncodeStage.Final }, CompileJson) };
        NewEngine.CarryEncodeSettings([plan, final, render], null).Should().BeEmpty("the one render is the Final encode");
        At(JsonNode.Parse(render.TimelineRenderConfigJson)!.AsObject(), "encode.stage")!.GetValue<string>().Should().Be("Final");
    }

    [Fact]
    public void A_run_whose_compiles_all_plan_carries_the_plan_stage()
    {
        (WorkflowStep plan, WorkflowStep render) = Steps(Base() with { EncodeStage = CompileEncodeStage.Plan });
        NewEngine.CarryEncodeSettings([plan, render], null).Should().BeEmpty();
        At(JsonNode.Parse(render.TimelineRenderConfigJson)!.AsObject(), "encode.stage")!.GetValue<string>().Should().Be("Plan");
    }

    [Fact]
    public void An_absent_encode_stage_leaves_the_render_without_one()
    {
        JsonObject render = Carried(Base());
        At(render, "encode.stage").Should().BeNull("an absent setting stays absent");
        At(render, "encode.audioCodec").Should().BeNull("the compile's default aac leaves the render's own default standing");
    }

    [Fact]
    public void Every_mapped_member_is_decided_with_a_reason()
    {
        foreach (string member in TimelineEncodeCarry.MappedMembers)
        {
            VideoCompileParityInventory.Entries[member].Status.Should().NotBe(ParityStatus.Open, member);
            VideoCompileParityInventory.Entries[member].Reason.Should().NotBeNullOrWhiteSpace(member);
        }
    }

    [Fact]
    public void Compiles_that_disagree_on_a_mapped_member_are_not_carried_in_silence()
    {
        (WorkflowStep one, WorkflowStep render) = Steps(Base() with { Crf = 23 });
        WorkflowStep two = new() { Id = Guid.NewGuid(), StepOrder = 5, StepType = StepType.VideoCompile, VideoCompileConfigJson = JsonSerializer.Serialize(Base() with { Crf = 30 }, CompileJson) };
        NewEngine.CarryEncodeSettings([one, render, two], null).Should().Contain("Crf");
    }

    [Fact]
    public void The_shadow_selectors_have_no_customer_path_and_are_not_carried()
    {
        foreach (string member in new[] { "ShadowTimeline", "ShadowOnly" })
        {
            VideoCompileParityInventory.Entries[member].Status.Should().Be(ParityStatus.NotCarried, member);
            VideoCompileParityInventory.Entries[member].Reason.Should().Contain("no customer path", member);
        }
    }

    private static string CoveredKey() => NewEngine.CoveredKeys.First(k => !NewEngineOpenSettingsTests.BranchJudged.Contains(k)
        && WorkflowTemplateCatalog.GetByKey(k)!.Steps.Any(s => s.StepType == StepType.VideoCompile));
}
