using System;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Moq;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Auth;
using ReelBolt.Inference.Api.Services.Billing;
using ReelBolt.Inference.Api.Services.DesignSystems;
using ReelBolt.Inference.Api.Services.Workflows;
using ReelBolt.Shared.Auth;
using ReelBolt.Shared.Billing;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Tenancy;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Billing;

public sealed class GateFailClosedTests
{
    private const int Unavailable = 503;

    private sealed class FakeUser(Guid userId, Guid organizationId) : ICurrentUser
    {
        public Guid UserId { get; } = userId;
        public string Email => "t@example.com";
        public bool IsAuthenticated => true;
        public Guid? OrganizationId { get; } = organizationId;
        public OrganizationRole? OrgRole => OrganizationRole.Owner;
        public bool IsPlatformAdmin => false;
    }

    private static (RunStartGate Gate, Project Project, Guid WorkflowId) Rig(
        IPlanGateService? planGate = null,
        IWorkflowCostEstimator? estimator = null,
        IDesignBuildEstimateGate? designBuild = null,
        VideoSourceGate? sourceGate = null,
        bool missingPlanGate = false,
        bool missingEstimator = false,
        bool missingDesignBuild = false,
        bool missingSourceGate = false)
    {
        Guid userId = Guid.NewGuid();
        Guid orgId = TestTenancy.OrgOf(userId);
        var db = new InferenceApiDbContext(new DbContextOptionsBuilder<InferenceApiDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var project = new Project { Id = Guid.NewGuid(), Name = "P", OwnerId = userId, OrganizationId = orgId };
        var workflowId = Guid.NewGuid();
        db.Projects.Add(project);
        db.WorkflowDefinitions.Add(new WorkflowDefinition { Id = workflowId, Name = "W", ProjectId = project.Id });

        var gate = new RunStartGate(
            db,
            new FakeUser(userId, orgId),
            missingPlanGate ? null! : planGate ?? SpendGateTestDoubles.AllowAllPlanGate(),
            missingEstimator ? null! : estimator ?? SpendGateTestDoubles.BillingOffEstimator(),
            missingDesignBuild ? null! : designBuild ?? SpendGateTestDoubles.AllowAllDesignBuildGate(),
            missingSourceGate ? null! : sourceGate ?? SpendGateTestDoubles.SourceGate(db));
        return (gate, project, workflowId);
    }

    private static async Task<(int Status, string Code)> Refuse(RunStartGate gate, Project project, Guid workflowId)
    {
        RunStartDecision decision = await gate.RefuseAsync(
            project, workflowId, null, RunStartPricing.SavedWorkflow, null, CancellationToken.None);
        decision.Outcome.IsRefused.Should().BeTrue("a missing or throwing gate dependency must refuse the run");
        var objectResult = (ObjectResult)decision.Refusal!;
        string code = objectResult.Value!.GetType().GetProperty("code")!.GetValue(objectResult.Value)!.ToString()!;
        return (objectResult.StatusCode ?? 200, code);
    }

    [Fact]
    public async Task A_missing_plan_gate_refuses_with_GATE_UNAVAILABLE()
    {
        var (gate, project, workflowId) = Rig(missingPlanGate: true);

        var (status, code) = await Refuse(gate, project, workflowId);

        status.Should().Be(Unavailable);
        code.Should().Be(GateOutcome.GateUnavailableCode);
    }

    [Fact]
    public async Task A_missing_cost_estimator_refuses_with_GATE_UNAVAILABLE()
    {
        var (gate, project, workflowId) = Rig(missingEstimator: true);

        var (status, code) = await Refuse(gate, project, workflowId);

        status.Should().Be(Unavailable);
        code.Should().Be(GateOutcome.GateUnavailableCode);
    }

    [Fact]
    public async Task A_missing_estimate_gate_refuses_with_GATE_UNAVAILABLE()
    {
        var (gate, project, workflowId) = Rig(missingDesignBuild: true);

        var (status, code) = await Refuse(gate, project, workflowId);

        status.Should().Be(Unavailable);
        code.Should().Be(GateOutcome.GateUnavailableCode);
    }

    [Fact]
    public async Task A_missing_video_source_gate_refuses_with_GATE_UNAVAILABLE()
    {
        var (gate, project, workflowId) = Rig(missingSourceGate: true);

        var (status, code) = await Refuse(gate, project, workflowId);

        status.Should().Be(Unavailable);
        code.Should().Be(GateOutcome.GateUnavailableCode);
    }

    [Fact]
    public async Task A_plan_gate_that_throws_refuses_rather_than_allowing()
    {
        Mock<IPlanGateService> throwing = new();
        throwing.Setup(g => g.CheckResolutionAsync(It.IsAny<Guid>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("ledger unreachable"));
        var (gate, project, workflowId) = Rig(planGate: throwing.Object);

        var (status, code) = await Refuse(gate, project, workflowId);

        status.Should().Be(Unavailable);
        code.Should().Be(GateOutcome.GateUnavailableCode);
    }

    [Fact]
    public async Task An_estimate_gate_that_throws_refuses_rather_than_allowing()
    {
        Mock<IDesignBuildEstimateGate> throwing = new();
        throwing.Setup(g => g.CheckAsync(It.IsAny<Guid?>(), It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<double?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("estimate unreachable"));
        var (gate, project, workflowId) = Rig(designBuild: throwing.Object);

        var (status, code) = await Refuse(gate, project, workflowId);

        status.Should().Be(Unavailable);
        code.Should().Be(GateOutcome.GateUnavailableCode);
    }

    [Fact]
    public async Task A_video_source_gate_that_throws_refuses_rather_than_allowing()
    {
        GateStepResult<VideoSourceRefusal> step = await RunStartGate.GuardAsync<VideoSourceRefusal>(
            "video source", () => Task.FromException<VideoSourceRefusal?>(new InvalidOperationException("source probe unreachable")));

        step.Outcome.Verdict.Should().Be(GateVerdict.Unavailable);
        step.Outcome.Code.Should().Be(GateOutcome.GateUnavailableCode);
    }

    [Fact]
    public async Task A_missing_video_source_gate_step_is_unavailable()
    {
        GateStepResult<VideoSourceRefusal> step = await RunStartGate.CheckSourceAsync(
            null, new Project { Id = Guid.NewGuid(), OrganizationId = Guid.NewGuid() }, Guid.NewGuid(), null, null, null, CancellationToken.None);

        step.Outcome.Verdict.Should().Be(GateVerdict.Unavailable);
        step.Outcome.Code.Should().Be(GateOutcome.GateUnavailableCode);
    }

    [Fact]
    public async Task A_throwing_preflight_refuses_rather_than_allowing()
    {
        Mock<IWorkflowExecutionPreflight> preflight = new();
        preflight.Setup(p => p.CheckAsync(It.IsAny<Guid?>(), It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("balance unreachable"));

        GateStepResult<WorkflowExecutionPreflightResult> step = await RunStartGate.CheckPreflightAsync(
            preflight.Object,
            () => preflight.Object.CheckAsync(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), CancellationToken.None),
            CancellationToken.None);

        step.Outcome.Verdict.Should().Be(GateVerdict.Unavailable);
        step.Outcome.Code.Should().Be(GateOutcome.GateUnavailableCode);
    }

    [Fact]
    public async Task An_allowed_run_still_proceeds_when_every_dependency_is_present()
    {
        var (gate, project, workflowId) = Rig();

        RunStartDecision decision = await gate.RefuseAsync(
            project, workflowId, null, RunStartPricing.SavedWorkflow, null, CancellationToken.None);

        decision.Outcome.IsAllowed.Should().BeTrue("with every gate present and nothing refused the run is allowed");
        decision.Refusal.Should().BeNull();
    }

    [Fact]
    public void The_run_start_gate_requires_every_gate_dependency()
    {
        ConstructorInfo ctor = typeof(RunStartGate).GetConstructors().Single();
        ParameterInfo[] gateParameters = ctor.GetParameters()
            .Where(p => p.ParameterType == typeof(IPlanGateService)
                || p.ParameterType == typeof(IWorkflowCostEstimator)
                || p.ParameterType == typeof(IDesignBuildEstimateGate)
                || p.ParameterType == typeof(VideoSourceGate))
            .ToArray();

        gateParameters.Should().HaveCount(4);
        gateParameters.Should().OnlyContain(p => !p.IsOptional, "a gate dependency must be supplied, never defaulted away");

        NullabilityInfoContext nullability = new();
        gateParameters.Should().OnlyContain(
            p => nullability.Create(p).WriteState != NullabilityState.Nullable,
            "a gate dependency is non-nullable so removing it is a compile error, not an allowance");
    }

    [Fact]
    public void A_run_start_decision_is_closed_with_no_null_means_allow()
    {
        RunStartDecision.Allow.Outcome.Verdict.Should().Be(GateVerdict.Allowed);
        RunStartDecision.Allow.Refusal.Should().BeNull();

        typeof(RunStartDecision).GetProperties().Select(p => p.Name)
            .Should().NotContain("Allowed", "an allowed run is read from Outcome, never from a bool or a null");

        typeof(GateOutcome).GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Where(m => m.Name is "op_Implicit" or "op_Explicit")
            .Should().BeEmpty("a bool cannot silently stand in for an allowed gate");

        GateOutcome.Allow.IsAllowed.Should().BeTrue();
        GateOutcome.Denied("PLAN_NOT_ENTITLED", "no").IsRefused.Should().BeTrue();
        GateOutcome.Unavailable("plan").Verdict.Should().Be(GateVerdict.Unavailable);
        GateOutcome.Unavailable("plan").Code.Should().Be(GateOutcome.GateUnavailableCode);
    }

    [Fact]
    public void Gate_outcome_match_has_one_arm_per_verdict()
    {
        string allowed = GateOutcome.Allow.Match(() => "allow", (_, _) => "deny", (_, _) => "unavailable");
        string denied = GateOutcome.Denied("X", "nope").Match(() => "allow", (_, _) => "deny", (_, _) => "unavailable");
        string unavailable = GateOutcome.Unavailable("plan").Match(() => "allow", (_, _) => "deny", (_, _) => "unavailable");

        allowed.Should().Be("allow");
        denied.Should().Be("deny");
        unavailable.Should().Be("unavailable");
    }

    [Fact]
    public void The_assistant_routes_every_gate_through_the_run_start_gate()
    {
        string root = RepositoryRoot();
        string assistant = System.IO.File.ReadAllText(System.IO.Path.Combine(
            root, "src", "ReelBolt.Inference.Api", "Agents", "Tools", "AssistantToolProvider.cs"));
        string runGate = System.IO.File.ReadAllText(System.IO.Path.Combine(
            root, "src", "ReelBolt.Inference.Api", "Services", "Workflows", "RunStartGate.cs"));

        assistant.Should().Contain("RunStartGate.CheckPlanAsync").And.Contain("RunStartGate.CheckEstimateAsync")
            .And.Contain("RunStartGate.CheckSourceAsync").And.Contain("RunStartGate.CheckTooDemandingAsync")
            .And.Contain("RunStartGate.CheckPreflightAsync").And.Contain("GateUnavailableJson");
        assistant.Should().Contain("if (_designBuildGate is null)").And.Contain("if (_executionPreflight is null)")
            .And.Contain("if (_sourceGate is null)");
        runGate.Should().Contain("if (planGate is null)").And.Contain("if (costEstimator is null)")
            .And.Contain("if (designBuildGate is null)").And.Contain("if (sourceGate is null)")
            .And.Contain("GuardAsync");
    }

    private static string RepositoryRoot([System.Runtime.CompilerServices.CallerFilePath] string sourceFile = "")
    {
        System.IO.DirectoryInfo? dir = new System.IO.FileInfo(sourceFile).Directory;
        while (dir is not null && !System.IO.Directory.Exists(System.IO.Path.Combine(dir.FullName, "src", "ReelBolt.Inference.Api")))
            dir = dir.Parent;

        dir.Should().NotBeNull("the test runs inside the repository, under inference/tests/");
        return dir!.FullName;
    }
}
