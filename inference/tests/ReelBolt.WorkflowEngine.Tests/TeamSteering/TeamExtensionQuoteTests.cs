#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Moq;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Billing;
using ReelBolt.Inference.Api.Services.TeamSteering;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows.Team;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.TeamSteering;

public class TeamExtensionQuoteTests
{
    private sealed class Rig
    {
        public InferenceApiDbContext Db { get; } = new(new DbContextOptionsBuilder<InferenceApiDbContext>()
            .UseInMemoryDatabase("team-extension-quote-" + Guid.NewGuid().ToString("N")).Options);
        public Guid OrganizationId { get; } = Guid.NewGuid();
        public Guid ProjectId { get; } = Guid.NewGuid();
        public Guid ExecutionId { get; } = Guid.NewGuid();

        public Rig(TeamStepConfig live, int liveOrder, TeamStepConfig? snapshot, int snapshotOrder)
        {
            Guid liveDefinition = Guid.NewGuid();
            Guid? snapshotDefinition = snapshot is null ? null : Guid.NewGuid();
            Db.WorkflowExecutions.Add(new WorkflowExecution
            {
                Id = ExecutionId,
                ProjectId = ProjectId,
                OrganizationId = OrganizationId,
                WorkflowDefinitionId = liveDefinition,
                SnapshotDefinitionId = snapshotDefinition
            });
            Db.WorkflowSteps.Add(Step(liveDefinition, liveOrder, live));
            if (snapshotDefinition is { } s)
                Db.WorkflowSteps.Add(Step(s, snapshotOrder, snapshot!));
            Db.SaveChanges();
        }

        private static WorkflowStep Step(Guid definition, int order, TeamStepConfig cfg) => new()
        {
            Id = Guid.NewGuid(),
            WorkflowDefinitionId = definition,
            StepOrder = order,
            StepType = StepType.Team,
            TeamConfigJson = JsonSerializer.Serialize(cfg)
        };
    }

    private static TeamStepConfig Cfg(int extensionTurns) => new()
    {
        MemberStepOrders = [1],
        LeadStepOrder = 1,
        MaxTurns = 4,
        MaxTurnsPerMember = 2,
        SessionCeilingMillis = 1_000_000,
        ExtensionTurns = extensionTurns
    };

    private static Mock<IWorkflowCostEstimator> Estimator()
    {
        Mock<IWorkflowCostEstimator> estimator = new();
        estimator.SetupGet(e => e.BillingEnabled).Returns(true);
        estimator.Setup(e => e.EstimateAsync(It.IsAny<Guid?>(), It.IsAny<IReadOnlyList<WorkflowStep>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid? _, IReadOnlyList<WorkflowStep> steps, CancellationToken _) =>
            {
                int order = steps.Single(s => s.StepType == StepType.Team).StepOrder;
                return new WorkflowCostEstimate(true, false, 0, 0, 0, [])
                {
                    TeamTurnWorstMillis = new Dictionary<int, long> { [order] = order * 100 }
                };
            });
        return estimator;
    }

    [Fact]
    public async Task The_quote_prices_the_run_snapshot_not_the_live_workflow_after_it_changed()
    {
        Rig rig = new(Cfg(extensionTurns: 7), liveOrder: 9, Cfg(extensionTurns: 2), snapshotOrder: 5);
        TeamExtensionQuote quote = new(rig.Db, Estimator().Object);

        long? millis = await quote.QuoteMillisAsync(rig.OrganizationId, rig.ProjectId, rig.ExecutionId, default);

        Assert.Equal(5 * 100 * 2, millis);
    }

    [Fact]
    public async Task A_run_without_a_snapshot_still_prices_its_live_workflow()
    {
        Rig rig = new(Cfg(extensionTurns: 3), liveOrder: 4, snapshot: null, snapshotOrder: 0);
        TeamExtensionQuote quote = new(rig.Db, Estimator().Object);

        long? millis = await quote.QuoteMillisAsync(rig.OrganizationId, rig.ProjectId, rig.ExecutionId, default);

        Assert.Equal(4 * 100 * 3, millis);
    }
}
