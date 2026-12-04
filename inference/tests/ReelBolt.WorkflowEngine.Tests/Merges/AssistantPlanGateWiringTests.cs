#nullable enable
using System;
using System.Reflection;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using ReelBolt.Inference.Api;
using ReelBolt.Inference.Api.Agents.Tools;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Billing;
using ReelBolt.Inference.Api.Services.Workflows;
using ReelBolt.Shared.Auth;
using ReelBolt.Shared.Tenancy;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Merges;

/// <summary>
/// Chat and MCP both build the assistant's tool provider through <see cref="AssistantToolProviderFactory"/>. It once passed
/// a null plan gate, so ExecuteWorkflow (and the workflow save path) skipped the resolution, plan-step and concurrency checks.
/// This pins that the factory, from the real registrations, hands the provider the real plan gate.
/// </summary>
public sealed class AssistantPlanGateWiringTests
{
    [Fact]
    public void The_factory_built_provider_carries_the_real_plan_gate_for_chat_and_MCP()
    {
        using CompositionRootHarness root = CompositionRootHarness.Build(
            "assistant-plan-gate", (services, configuration) => services.AddInferenceApiServices(configuration));
        using IServiceScope scope = root.Services.CreateScope();
        IServiceProvider sp = scope.ServiceProvider;

        Guid userId = Guid.NewGuid();
        Mock<ICurrentUser> user = new();
        user.SetupGet(x => x.UserId).Returns(userId);
        user.SetupGet(x => x.OrganizationId).Returns(TestTenancy.OrgOf(userId));

        AssistantToolProvider provider = AssistantToolProviderFactory.Create(
            sp.GetRequiredService<InferenceApiDbContext>(),
            sp.GetRequiredService<IWorkflowEditDiffService>(),
            sp.GetRequiredService<IWorkflowExecutionService>(),
            sp.GetRequiredService<IAssistantExecutionGuard>(),
            user.Object,
            sp);

        object? gate = typeof(AssistantToolProvider).GetField("_planGate", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(provider);
        gate.Should().NotBeNull("a null plan gate skips the resolution, step and concurrency checks before the credit preflight");
        gate.Should().BeSameAs(sp.GetRequiredService<IPlanGateService>());
    }
}
