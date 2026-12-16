using System.Globalization;

namespace ReelBolt.Engine.Local;

/// <summary>A named refusal of an AI request: the stable code and the plain sentence the editor shows.</summary>
public sealed record AiRefusal(string Code, string Message);

/// <summary>What the editor reads about one AI capability for one project.</summary>
public sealed record AiStatus(
    string Mode, bool Available, string? Reason, string? ProviderHost, bool Cloud, bool Consent, DateTimeOffset? ConsentedAt, string? ConsentedTo, decimal? CapUsd);

/// <summary>One stored consent: when it was given and the destination it was given for.</summary>
public sealed record AiConsent(DateTimeOffset At, string Destination);

/// <summary>The projects that agreed to send a capability's material to a destination; one row per project and capability, in the local store.</summary>
public sealed class AiConsentStore(LocalStore store)
{
    public AiConsent? Get(Guid projectId, string capability)
    {
        using var connection = store.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT consented_at, destination FROM ai_consents WHERE project_id = $project AND capability = $capability";
        command.Parameters.AddWithValue("$project", projectId.ToString());
        command.Parameters.AddWithValue("$capability", capability);
        using var reader = command.ExecuteReader();
        return reader.Read()
            ? new AiConsent(DateTimeOffset.Parse(reader.GetString(0), CultureInfo.InvariantCulture), reader.GetString(1))
            : null;
    }

    public void Grant(Guid projectId, string capability, string destination, DateTimeOffset now)
    {
        using var connection = store.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO ai_consents (project_id, capability, consented_at, destination) VALUES ($project, $capability, $at, $destination)
            ON CONFLICT (project_id, capability) DO UPDATE SET consented_at = $at, destination = $destination
            """;
        command.Parameters.AddWithValue("$project", projectId.ToString());
        command.Parameters.AddWithValue("$capability", capability);
        command.Parameters.AddWithValue("$at", now.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$destination", destination);
        command.ExecuteNonQuery();
    }

    public void Revoke(Guid projectId, string capability)
    {
        using var connection = store.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM ai_consents WHERE project_id = $project AND capability = $capability";
        command.Parameters.AddWithValue("$project", projectId.ToString());
        command.Parameters.AddWithValue("$capability", capability);
        command.ExecuteNonQuery();
    }
}

/// <summary>Decides whether an AI capability may run for a project: it must be set up, signed in when it runs in the cloud, and the project must have agreed to send its material to the destination.</summary>
public sealed class AiAccess(AiConfig config, AiConsentStore consents)
{
    public const string CloudDestination = "reelbolt-cloud";
    public const string NotConfiguredCode = "ai_not_configured";
    public const string NotSignedInCode = "ai_not_signed_in";
    public const string ConsentRequiredCode = "ai_consent_required";
    public const string SpendCapExceededCode = "ai_spend_cap_exceeded";
    public const string EstimateNotAcceptedCode = "ai_estimate_not_accepted";
    public const string EstimateChangedCode = "ai_estimate_changed";
    public const string DownloadRefusedCode = "ai_download_refused";
    public const string DownloadRefusedMessage = "The provider pointed to a download address ReelBolt will not fetch from, so nothing was added to the project.";
    public const string KeyUnavailableMessage = "The ReelBolt app could not read your saved key from the computer's credential store. Open Settings > Voice and video and enter it again.";
    public const string ConfigInvalidCode = "ai_config_invalid";
    public const string BusyCode = "ai_busy";
    public const string ProviderFailedCode = "ai_provider_failed";
    public const string NotSignedInMessage = "Sign in to ReelBolt in the ReelBolt app: Settings > This computer, to use ReelBolt cloud.";
    public const string EstimateNotAcceptedMessage = "Accept the estimate before starting.";
    public const string BusyMessage = "Another job of this kind is still running. Wait for it to finish.";
    public const string EndpointInternalCode = "ai_endpoint_internal";
    public const string EndpointInternalMessage = "The provider's address leads to a private or internal address on this network, so ReelBolt will not send anything to it.";
    public const string PriceUnavailableCode = "ai_price_unavailable";
    public const string PriceUnavailableMessage = "This model has no known price, so ReelBolt cannot check your spending limit. Choose a priced model or use ReelBolt cloud.";
    public const string ProviderFailedMessage = "The provider could not be reached or did not accept the request.";

    public AiConfig Config => config;

    public static string Noun(string capability) => capability switch
    {
        AiCapabilityIds.Voice => "voice-over",
        AiCapabilityIds.Image => "image generation",
        _ => "video generation",
    };

    public static string ConsentRequiredMessage(string capability, string destination) => capability switch
    {
        AiCapabilityIds.Voice => $"Voice-over sends your text to {DestinationLabel(destination)}. Allow it for this project first.",
        AiCapabilityIds.Image =>
            $"Generating or editing a picture sends your prompt, and for an edit the picture itself, to {DestinationLabel(destination)}. Allow it for this project first.",
        _ => $"Generating a clip sends your prompt to {DestinationLabel(destination)}. Allow it for this project first.",
    };

    public static string SpendCapExceededMessage(decimal estimate, decimal cap) =>
        $"This would cost about {FormatUsd(estimate)}, which is over your limit of {FormatUsd(cap)} per action. Change the limit in the ReelBolt app: Settings > Voice and video.";

    public static string SpendCapUnknownMessage(decimal cap) =>
        $"ReelBolt cannot tell what this will cost, so it cannot check it against your limit of {FormatUsd(cap)} per action. Remove the limit in the ReelBolt app: Settings > Voice and video, or choose another provider.";

    public static string FormatUsd(decimal amount) =>
        "$" + (amount >= 0.01m ? amount.ToString("0.00", CultureInfo.InvariantCulture) : amount.ToString("0.####", CultureInfo.InvariantCulture));

    public string? Destination(string capability) => config.Capability(capability) switch
    {
        { Mode: AiModes.Cloud } => CloudDestination,
        { Mode: AiModes.Key, Provider: { } provider } => provider.ProviderHost,
        _ => null,
    };

    public AiRefusal? Unavailable(string capability)
    {
        var setup = config.Capability(capability);
        if (setup.InvalidReason is { } invalid)
        {
            return new AiRefusal(ConfigInvalidCode, invalid);
        }

        return setup.Mode switch
        {
            AiModes.Key when setup.Provider is not null => null,
            AiModes.Cloud when config.Cloud is not null => null,
            AiModes.Cloud => new AiRefusal(NotSignedInCode, NotSignedInMessage),
            AiModes.Key when setup.KeyUnavailable => new AiRefusal(NotConfiguredCode, KeyUnavailableMessage),
            AiModes.Key => new AiRefusal(NotConfiguredCode, $"Add a {Noun(capability)} key in the ReelBolt app: Settings > Voice and video."),
            _ => new AiRefusal(NotConfiguredCode, $"{AiCapabilityIds.Label(capability)} is switched off. Turn it on in the ReelBolt app: Settings > Voice and video."),
        };
    }

    public AiRefusal? Refusal(Guid projectId, string capability)
    {
        if (Unavailable(capability) is { } unavailable)
        {
            return unavailable;
        }

        return Covers(capability, consents.Get(projectId, capability))
            ? null
            : new AiRefusal(ConsentRequiredCode, ConsentRequiredMessage(capability, Destination(capability)!));
    }

    public AiRefusal? SpendRefusal(string capability, AiEstimate estimate)
    {
        var setup = config.Capability(capability);
        if (capability == AiCapabilityIds.Image && setup.Mode == AiModes.Key && estimate.High is null)
        {
            return new AiRefusal(PriceUnavailableCode, PriceUnavailableMessage);
        }

        if (setup.Mode != AiModes.Key || setup.CapUsd is not { } cap)
        {
            return null;
        }

        return estimate.High switch
        {
            null => new AiRefusal(SpendCapExceededCode, SpendCapUnknownMessage(cap)),
            { } high when high > cap => new AiRefusal(SpendCapExceededCode, SpendCapExceededMessage(high, cap)),
            _ => null,
        };
    }

    public AiStatus Status(Guid projectId, string capability)
    {
        var setup = config.Capability(capability);
        var unavailable = Unavailable(capability);
        var consent = consents.Get(projectId, capability);
        var covered = Covers(capability, consent);
        return new AiStatus(
            setup.Mode, unavailable is null, unavailable?.Message, setup.Mode == AiModes.Key ? setup.Provider?.ProviderHost : null,
            setup.Mode == AiModes.Cloud, covered, covered ? consent!.At : null, consent?.Destination, setup.Mode == AiModes.Key ? setup.CapUsd : null);
    }

    public AiRefusal? Allow(Guid projectId, string capability, DateTimeOffset now)
    {
        if (Unavailable(capability) is { } unavailable)
        {
            return unavailable;
        }

        consents.Grant(projectId, capability, Destination(capability)!, now);
        return null;
    }

    public void Revoke(Guid projectId, string capability) => consents.Revoke(projectId, capability);

    private static string DestinationLabel(string destination) => destination == CloudDestination ? "ReelBolt cloud" : destination;

    private bool Covers(string capability, AiConsent? consent) =>
        consent is not null && Destination(capability) is { } destination && Unavailable(capability) is null
        && string.Equals(consent.Destination, destination, StringComparison.OrdinalIgnoreCase);
}

/// <summary>Turns what went wrong while calling a provider into the named failure the editor shows; a provider's own text is never passed on.</summary>
public static class AiFailures
{
    public static AiRefusal Of(Exception failure) => failure.GetBaseException() switch
    {
        AiRefusalException refusal => new AiRefusal(refusal.Code, refusal.Message),
        HttpRequestException http when http.Message.StartsWith(AiAccess.EndpointInternalCode, StringComparison.Ordinal) =>
            new AiRefusal(AiAccess.EndpointInternalCode, AiAccess.EndpointInternalMessage),
        _ => new AiRefusal(AiAccess.ProviderFailedCode, AiAccess.ProviderFailedMessage),
    };
}
