using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Inference;
using ReelBolt.Shared.Tenancy;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

public class PlatformServesCustomersTests
{
    private static readonly Guid CustomerOrg = Guid.NewGuid();
    private static readonly Guid OperatorOrg = Guid.NewGuid();
    private static readonly string[] SafetyPaths =
    [
        nameof(IInferenceProviderResolver.ResolveContentModerationAsync),
        nameof(IInferenceProviderResolver.ResolvePlatformTranscriptionAsync),
        nameof(IInferenceProviderResolver.ResolveSafetyDecisionAsync),
    ];

    private static Dictionary<string, string?> FlagOff(string allowlist = "") => new()
    {
        ["Providers:PlatformServesCustomers"] = "false",
        ["Providers:PlatformOrgAllowlist"] = allowlist,
    };

    [Fact]
    public async Task Flag_off_a_customer_org_with_only_a_platform_chat_row_is_refused_by_name()
    {
        InferenceProviderResolver resolver = CreateResolver([Platform(InferenceProviderCapability.Chat)], FlagOff(), CustomerOrg);

        Func<Task> act = () => resolver.ResolveAsync(AgentType.CodeStructureAnalyzer, null, CancellationToken.None);

        NoProviderException refusal = (await act.Should().ThrowAsync<NoProviderException>()).Which;
        refusal.Code.Should().Be("NO_CHAT_PROVIDER");
        refusal.Message.Should().Contain("Add your own key under AI providers");
        refusal.Message.ToLowerInvariant().Should().NotContain("admin");
    }

    [Fact]
    public async Task Flag_off_the_config_fallback_is_not_offered_to_a_customer_org()
    {
        Dictionary<string, string?> config = FlagOff();
        config["AzureOpenAI:Endpoint"] = "https://config-fallback.example";
        InferenceProviderResolver resolver = CreateResolver([], config, CustomerOrg);

        Func<Task> act = () => resolver.ResolveAsync(AgentType.CodeStructureAnalyzer, null, CancellationToken.None);

        await act.Should().ThrowAsync<NoProviderException>();
    }

    [Fact]
    public async Task Flag_off_the_embedding_legacy_fallback_is_not_offered_to_a_customer_org()
    {
        Dictionary<string, string?> config = FlagOff();
        config["AzureOpenAI:Endpoint"] = "https://config-fallback.example";
        InferenceProviderResolver resolver = CreateResolver([], config, CustomerOrg);

        (await resolver.ResolveEmbeddingAsync(null, CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task Flag_off_a_customer_org_keeps_its_own_rows()
    {
        ModelCapabilityView own = Platform(InferenceProviderCapability.Chat, organizationId: CustomerOrg);
        InferenceProviderResolver resolver = CreateResolver([Platform(InferenceProviderCapability.Chat), own], FlagOff(), CustomerOrg);

        ResolvedInferenceProvider resolved = await resolver.ResolveAsync(AgentType.CodeStructureAnalyzer, null, CancellationToken.None);

        resolved.ProviderId.Should().Be(own.Id);
        resolver.RequiresOwnProviders.Should().BeTrue();
    }

    [Fact]
    public async Task Flag_off_an_allowlisted_org_still_uses_the_platform_rows()
    {
        ModelCapabilityView platform = Platform(InferenceProviderCapability.Chat);
        InferenceProviderResolver resolver = CreateResolver([platform], FlagOff($"{Guid.NewGuid()},{OperatorOrg}"), OperatorOrg);

        ResolvedInferenceProvider resolved = await resolver.ResolveAsync(AgentType.CodeStructureAnalyzer, null, CancellationToken.None);

        resolved.ProviderId.Should().Be(platform.Id);
        resolver.RequiresOwnProviders.Should().BeFalse();
    }

    [Fact]
    public async Task Flag_default_on_is_unchanged_a_customer_org_gets_the_platform_row_and_the_config_fallback()
    {
        ModelCapabilityView platform = Platform(InferenceProviderCapability.Chat);
        InferenceProviderResolver withRow = CreateResolver([platform], new Dictionary<string, string?>(), CustomerOrg);
        (await withRow.ResolveAsync(AgentType.CodeStructureAnalyzer, null, CancellationToken.None)).ProviderId.Should().Be(platform.Id);

        InferenceProviderResolver noRow = CreateResolver(
            [], new Dictionary<string, string?> { ["AzureOpenAI:Endpoint"] = "https://config-fallback.example" }, CustomerOrg);
        (await noRow.ResolveAsync(AgentType.CodeStructureAnalyzer, null, CancellationToken.None)).Endpoint
            .Should().Be("https://config-fallback.example");
        noRow.RequiresOwnProviders.Should().BeFalse();
    }

    [Fact]
    public async Task Flag_off_the_safety_paths_keep_a_platform_view_for_a_customer_org()
    {
        InferenceProviderResolver resolver = CreateResolver(
            [Platform(InferenceProviderCapability.ContentModeration, kind: InferenceProviderKind.AzureOpenAI),
             Platform(InferenceProviderCapability.Transcription)],
            FlagOff(), CustomerOrg);

        (await resolver.ResolveContentModerationAsync(null, CancellationToken.None)).Should().NotBeNull();
        (await resolver.ResolvePlatformTranscriptionAsync(CancellationToken.None)).Should().NotBeNull();
        (await resolver.ResolveTranscriptionAsync(null, CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task Flag_off_no_resolver_method_returns_a_platform_row_to_a_customer_org()
    {
        List<ModelCapabilityView> rows = Enum.GetValues<InferenceProviderCapability>().Select(c => Platform(c)).ToList();
        InferenceProviderResolver resolver = CreateResolver(rows, FlagOff(), CustomerOrg);

        MethodInfo[] methods = typeof(IInferenceProviderResolver).GetMethods()
            .Where(m => m.Name.StartsWith("Resolve", StringComparison.Ordinal) && !SafetyPaths.Contains(m.Name))
            .ToArray();
        methods.Should().NotBeEmpty();

        foreach (MethodInfo method in methods)
        {
            object?[] args = method.GetParameters().Select(ArgumentFor).ToArray();
            object? result;
            try
            {
                Task task = (Task)method.Invoke(resolver, args)!;
                await task;
                result = task.GetType().GetProperty("Result")?.GetValue(task);
            }
            catch (NoProviderException)
            {
                continue;
            }

            if (result is null) continue;
            PropertyInfo? managed = result.GetType().GetProperty("IsPlatformManaged");
            managed.Should().NotBeNull($"{method.Name} returned a resolved provider");
            ((bool)managed!.GetValue(result)!).Should().BeFalse($"{method.Name} must not hand a platform row to a customer org");
        }
    }

    [Fact]
    public async Task Flag_off_an_org_with_one_own_provider_of_another_capability_gets_no_platform_picture_edit_or_segmentation()
    {
        InferenceProviderResolver resolver = CreateResolver(
            [Platform(InferenceProviderCapability.Vision, organizationId: CustomerOrg),
             Platform(InferenceProviderCapability.ImageEdit),
             Platform(InferenceProviderCapability.Vision),
             Platform(InferenceProviderCapability.Segmentation)],
            FlagOff(), CustomerOrg);

        (await resolver.ResolveImageJobAsync(InferenceProviderCapability.ImageEdit, null, CancellationToken.None)).Should().BeNull();
        (await resolver.ResolveSegmentationAsync(null, CancellationToken.None)).Should().BeNull();
        ResolvedInferenceProvider? vision = await resolver.ResolveVisionAsync(null, CancellationToken.None);
        vision.Should().NotBeNull();
        vision!.IsPlatformManaged.Should().BeFalse();
    }

    [Fact]
    public async Task Flag_off_the_safety_screeners_keep_a_platform_decision_view_while_run_steps_get_none()
    {
        InferenceProviderResolver resolver = CreateResolver([Platform(InferenceProviderCapability.Decision)], FlagOff(), CustomerOrg);

        (await resolver.ResolveSafetyDecisionAsync(CancellationToken.None)).Should().NotBeNull();
        (await resolver.ResolveDecisionAsync(null, CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task Flag_off_the_safety_screeners_never_use_an_org_row_for_a_blocked_org()
    {
        ModelCapabilityView own = Platform(InferenceProviderCapability.Decision, organizationId: CustomerOrg);
        InferenceProviderResolver resolver = CreateResolver([own, Platform(InferenceProviderCapability.Decision)], FlagOff(), CustomerOrg);

        ResolvedDecisionProvider? safety = await resolver.ResolveSafetyDecisionAsync(CancellationToken.None);

        safety.Should().NotBeNull();
        safety!.ProviderId.Should().NotBe(own.Id);
    }

    [Fact]
    public void Every_no_provider_code_is_a_user_input_failure_so_nothing_is_refunded_as_a_platform_fault()
    {
        foreach (InferenceProviderCapability capability in Enum.GetValues<InferenceProviderCapability>())
        {
            NoProviderException refusal = new(capability);
            ReelBolt.WorkflowEngine.Services.Billing.FailureClassifier.ForCode(refusal.Code)
                .Should().Be(FailureClass.UserInput, refusal.Code);
        }
    }

    [Fact]
    public async Task Flag_off_a_customer_org_with_only_platform_transcription_vision_and_embedding_rows_gets_nothing()
    {
        InferenceProviderResolver resolver = CreateResolver(
            [Platform(InferenceProviderCapability.Transcription),
             Platform(InferenceProviderCapability.Vision),
             Platform(InferenceProviderCapability.Embedding)],
            FlagOff(), CustomerOrg);

        (await resolver.ResolveTranscriptionAsync(null, CancellationToken.None)).Should().BeNull();
        (await resolver.ResolveVisionAsync(null, CancellationToken.None)).Should().BeNull();
        (await resolver.ResolveEmbeddingAsync(null, CancellationToken.None)).Should().BeNull();
        NoProviderException.CodeFor(InferenceProviderCapability.Transcription).Should().Be("NO_TRANSCRIPTION_PROVIDER");
        NoProviderException.CodeFor(InferenceProviderCapability.Vision).Should().Be("NO_VISION_PROVIDER");
        NoProviderException.CodeFor(InferenceProviderCapability.Embedding).Should().Be("NO_EMBEDDING_PROVIDER");
    }

    [Fact]
    public async Task Flag_off_byo_rows_resolve_without_any_entitlement_registered()
    {
        ModelCapabilityView own = Platform(InferenceProviderCapability.Chat, organizationId: CustomerOrg);
        InferenceProviderResolver resolver = CreateResolver([own], FlagOff(), CustomerOrg);

        (await resolver.ResolveAsync(AgentType.CodeStructureAnalyzer, null, CancellationToken.None)).ProviderId.Should().Be(own.Id);
    }

    private static object? ArgumentFor(ParameterInfo parameter)
    {
        Type type = parameter.ParameterType;
        if (type == typeof(CancellationToken)) return CancellationToken.None;
        if (type == typeof(Guid)) return Guid.NewGuid();
        if (type == typeof(AgentType)) return AgentType.CodeStructureAnalyzer;
        if (type == typeof(InferenceProviderCapability)) return InferenceProviderCapability.ImageEdit;
        return null;
    }

    private static ModelCapabilityView Platform(
        InferenceProviderCapability capability,
        Guid? organizationId = null,
        InferenceProviderKind kind = InferenceProviderKind.AzureOpenAI) => new()
        {
            OrganizationId = organizationId,
            Id = Guid.NewGuid(),
            Name = $"{capability}-{(organizationId is null ? "platform" : "own")}",
            Kind = kind,
            Endpoint = "https://provider.example",
            ModelName = "model",
            IsDefault = true,
            IsEnabled = true,
            Capability = capability,
        };

    private static InferenceProviderResolver CreateResolver(
        IReadOnlyList<ModelCapabilityView> providers, IDictionary<string, string?> config, Guid org)
    {
        ServiceCollection services = new();
        services.AddSingleton<IInferenceProviderStore>(new Store(providers));
        ServiceProvider serviceProvider = services.BuildServiceProvider();
        IConfiguration configuration = new ConfigurationBuilder().AddInMemoryCollection(config).Build();
        return new InferenceProviderResolver(
            serviceProvider.GetRequiredService<IServiceScopeFactory>(),
            configuration,
            new Protector(),
            NullLogger<InferenceProviderResolver>.Instance,
            new FixedTenant(org));
    }

    private sealed class FixedTenant(Guid org) : InferenceTenantAccessorBase
    {
        protected override Guid? AmbientOrganizationId => org;
    }

    private sealed class Store(IReadOnlyList<ModelCapabilityView> providers) : IInferenceProviderStore
    {
        public Task<IReadOnlySet<Guid>> LoadUnpricedCapabilityIdsAsync(DateTime at, CancellationToken ct) =>
            Task.FromResult<IReadOnlySet<Guid>>(new HashSet<Guid>());

        public Task<IReadOnlyList<ModelCapabilityView>> LoadEnabledAsync(Guid? organizationId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ModelCapabilityView>>(providers
                .Where(p => p.OrganizationId is null || (organizationId is not null && p.OrganizationId == organizationId))
                .ToList());

        public Task<IReadOnlyDictionary<Guid, Guid?>> LoadAgentOverridesAsync(Guid? organizationId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyDictionary<Guid, Guid?>>(new Dictionary<Guid, Guid?>());

        public Task<IReadOnlyDictionary<AgentType, Guid?>> LoadOrgAgentOverridesAsync(Guid? organizationId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyDictionary<AgentType, Guid?>>(new Dictionary<AgentType, Guid?>());

        public Task<IReadOnlyDictionary<AgentType, Guid?>> LoadBuiltInAgentOverridesAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyDictionary<AgentType, Guid?>>(new Dictionary<AgentType, Guid?>());
    }

    private sealed class Protector : ISecretProtector
    {
        public string Protect(string plaintext) => plaintext;

        public bool TryUnprotect(string? ciphertext, out string plaintext)
        {
            plaintext = ciphertext ?? string.Empty;
            return ciphertext != null;
        }
    }
}
