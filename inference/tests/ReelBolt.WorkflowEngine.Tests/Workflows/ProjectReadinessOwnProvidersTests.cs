using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Workflows;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows.Apps;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Workflows;

public sealed class ProjectReadinessOwnProvidersTests : IDisposable
{
    private readonly InferenceApiDbContext _db = new(
        new DbContextOptionsBuilder<InferenceApiDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private readonly Project _project = new()
    {
        Id = Guid.NewGuid(),
        Name = "P",
        OwnerId = Guid.NewGuid(),
        OrganizationId = Guid.NewGuid(),
        CreatedAt = DateTime.UtcNow,
        UpdatedAt = DateTime.UtcNow
    };

    public void Dispose() => _db.Dispose();

    private void Seed(Guid? organizationId, InferenceProviderCapability capability)
    {
        InferenceProvider provider = new()
        {
            Id = Guid.NewGuid(),
            Name = "P" + Guid.NewGuid(),
            Kind = InferenceProviderKind.MiniMax,
            Endpoint = "https://p.example",
            OrganizationId = organizationId
        };
        InferenceModel model = new()
        {
            Id = Guid.NewGuid(),
            ProviderId = provider.Id,
            ModelCode = "m",
            DisplayName = "m",
            Provider = provider,
            OrganizationId = organizationId
        };
        _db.ModelCapabilities.Add(new ModelCapability
        {
            Id = Guid.NewGuid(),
            ModelId = model.Id,
            Capability = capability,
            Model = model,
            OrganizationId = organizationId
        });
        _db.SaveChanges();
    }

    private static IConfiguration Config(bool serves, string allowlist = "") => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Providers:PlatformServesCustomers"] = serves ? "true" : "false",
            ["Providers:PlatformOrgAllowlist"] = allowlist
        })
        .Build();

    private Task<ProjectReadinessSnapshot> LoadAsync(IConfiguration? configuration) =>
        new ProjectReadinessFacts(_db, configuration).LoadAsync(_project, CancellationToken.None);

    private static readonly AppStepFacts[] AnalyzeThenAgent =
    [
        new(StepType.VideoAnalyze), new(StepType.Agent)
    ];

    [Fact]
    public async Task Switch_off_counts_platform_rows_and_adds_no_provider_needs()
    {
        Seed(null, InferenceProviderCapability.Chat);

        ProjectReadinessSnapshot snapshot = await LoadAsync(Config(true));

        snapshot.RequiresOwnProviders.Should().BeFalse();
        snapshot.Capabilities.Should().Contain(InferenceProviderCapability.Chat);
        ProjectReadinessFacts.Evaluate(AnalyzeThenAgent, snapshot).Select(m => m.Need)
            .Should().NotContain(["chat", "transcription", "vision"]);
    }

    [Fact]
    public async Task Without_a_configuration_nothing_changes()
    {
        Seed(null, InferenceProviderCapability.Chat);

        ProjectReadinessSnapshot snapshot = await LoadAsync(null);

        snapshot.RequiresOwnProviders.Should().BeFalse();
        snapshot.Capabilities.Should().Contain(InferenceProviderCapability.Chat);
    }

    [Fact]
    public async Task Switch_on_ignores_platform_rows_and_names_what_is_missing()
    {
        Seed(null, InferenceProviderCapability.Chat);
        Seed(null, InferenceProviderCapability.Transcription);

        ProjectReadinessSnapshot snapshot = await LoadAsync(Config(false));

        snapshot.RequiresOwnProviders.Should().BeTrue();
        snapshot.Capabilities.Should().BeEmpty();
        IReadOnlyList<ReadinessMissing> missing = ProjectReadinessFacts.Evaluate(AnalyzeThenAgent, snapshot);
        missing.Select(m => m.Need).Should().Equal("chat", "transcription", "vision");
        missing.Should().OnlyContain(m => m.Action == "connect-provider");
    }

    [Fact]
    public async Task Switch_on_counts_the_organizations_own_rows()
    {
        Seed(_project.OrganizationId, InferenceProviderCapability.Chat);
        Seed(_project.OrganizationId, InferenceProviderCapability.Transcription);
        Seed(_project.OrganizationId, InferenceProviderCapability.Vision);
        Seed(Guid.NewGuid(), InferenceProviderCapability.SpeechSynthesis);

        ProjectReadinessSnapshot snapshot = await LoadAsync(Config(false));

        snapshot.Capabilities.Should().BeEquivalentTo(
            [InferenceProviderCapability.Chat, InferenceProviderCapability.Transcription, InferenceProviderCapability.Vision]);
        ProjectReadinessFacts.Evaluate(AnalyzeThenAgent, snapshot).Should().BeEmpty();
    }

    [Fact]
    public async Task An_allowlisted_organization_keeps_platform_rows()
    {
        Seed(null, InferenceProviderCapability.Chat);

        ProjectReadinessSnapshot snapshot = await LoadAsync(Config(false, _project.OrganizationId.ToString()));

        snapshot.RequiresOwnProviders.Should().BeFalse();
        snapshot.Capabilities.Should().Contain(InferenceProviderCapability.Chat);
    }
}
