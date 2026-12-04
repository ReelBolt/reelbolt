using System;
using System.Collections.Generic;
using System.Threading;
using Moq;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Billing;
using ReelBolt.Inference.Api.Services.Workflows;
using ReelBolt.Shared.Billing;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;

namespace ReelBolt.WorkflowEngine.Tests.Billing;

/// <summary>Explicit, permissive gate doubles for tests that exercise a different gate. Never null.</summary>
public static class SpendGateTestDoubles
{
    public static IPlanGateService AllowAllPlanGate()
    {
        Mock<IPlanGateService> gate = new();
        gate.Setup(g => g.CheckResolutionAsync(It.IsAny<Guid>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((PlanGateViolation?)null);
        gate.Setup(g => g.CheckExecuteAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((PlanGateViolation?)null);
        gate.Setup(g => g.CheckRunStepsAsync(
                It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<Guid>(),
                It.IsAny<IReadOnlyList<WorkflowStep>?>(), It.IsAny<IReadOnlyCollection<int>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((PlanGateViolation?)null);
        return gate.Object;
    }

    public static IWorkflowCostEstimator BillingOffEstimator()
    {
        Mock<IWorkflowCostEstimator> estimator = new();
        estimator.SetupGet(e => e.BillingEnabled).Returns(false);
        return estimator.Object;
    }

    public static VideoSourceGate SourceGate(InferenceApiDbContext db) => new(db, VideoSourceLimits.Default);

    public static ReelBolt.Inference.Api.Services.DesignSystems.IDesignBuildEstimateGate AllowAllDesignBuildGate()
    {
        Mock<ReelBolt.Inference.Api.Services.DesignSystems.IDesignBuildEstimateGate> gate = new();
        gate.Setup(g => g.CheckAsync(It.IsAny<Guid?>(), It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<double?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ReelBolt.Inference.Api.Services.DesignSystems.DesignBuildGateResult.NotApplicable);
        gate.Setup(g => g.CheckRunAsync(
                It.IsAny<Guid?>(), It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<Guid?>(),
                It.IsAny<double?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ReelBolt.Inference.Api.Services.DesignSystems.DesignBuildGateResult.NotApplicable);
        return gate.Object;
    }
}
