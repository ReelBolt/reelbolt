namespace ReelBolt.Engine.Local;

/// <summary>A named refusal of a transcription request: the stable code and the plain sentence the editor shows.</summary>
public sealed record TranscriptionRefusal(string Code, string Message);

/// <summary>What the editor reads about transcription for one project.</summary>
public sealed record TranscriptionStatus(bool Configured, string? ProviderHost, string? Model, bool Consent, DateTimeOffset? ConsentedAt, string? ConsentedHost);

/// <summary>One stored consent: when it was given and the provider host it was given for.</summary>
public sealed record TranscriptionConsent(DateTimeOffset At, string? Host);

/// <summary>The projects that agreed to send their audio to the transcription provider; one row per project, in the local store.</summary>
public sealed class TranscriptionConsentStore(LocalStore store)
{
    public TranscriptionConsent? Get(Guid projectId)
    {
        using var connection = store.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT consented_at, provider_host FROM transcription_consents WHERE project_id = $project";
        command.Parameters.AddWithValue("$project", projectId.ToString());
        using var reader = command.ExecuteReader();
        return reader.Read()
            ? new TranscriptionConsent(DateTimeOffset.Parse(reader.GetString(0), System.Globalization.CultureInfo.InvariantCulture), reader.IsDBNull(1) ? null : reader.GetString(1))
            : null;
    }

    public void Grant(Guid projectId, string host, DateTimeOffset now)
    {
        using var connection = store.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO transcription_consents (project_id, consented_at, provider_host) VALUES ($project, $at, $host)
            ON CONFLICT (project_id) DO UPDATE SET consented_at = $at, provider_host = $host
            """;
        command.Parameters.AddWithValue("$project", projectId.ToString());
        command.Parameters.AddWithValue("$at", now.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$host", host);
        command.ExecuteNonQuery();
    }

    public void Revoke(Guid projectId)
    {
        using var connection = store.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM transcription_consents WHERE project_id = $project";
        command.Parameters.AddWithValue("$project", projectId.ToString());
        command.ExecuteNonQuery();
    }
}

/// <summary>Decides whether a project may have its audio transcribed: a provider must be configured and the project must have agreed to send audio to it.</summary>
public sealed class TranscriptionAccess(TranscriptionSettings? settings, TranscriptionConsentStore consents, bool keyUnavailable = false, string? configProblem = null)
{
    public const string KeyUnavailableCode = "transcription_key_unavailable";
    public const string KeyUnavailableMessage = "The ReelBolt app could not read your saved key from the computer's credential store. Open Settings > AI keys and enter it again.";

    public const string ConfigInvalidCode = "ai_config_invalid";
    public const string NotConfiguredCode = "transcription_not_configured";
    public const string ConsentRequiredCode = "transcription_consent_required";
    public const string NotConfiguredMessage = "Add a transcription key in the ReelBolt app: Settings > AI keys.";

    public bool Configured => settings is not null;

    public bool KeyUnavailable => settings is null && keyUnavailable;

    public string UnavailableReason => configProblem is not null && settings is null ? configProblem : KeyUnavailable ? KeyUnavailableMessage : NotConfiguredMessage;

    public static string ConsentRequiredMessage(string host) =>
        $"Transcribing sends this video's audio to {host}. Allow it for this project first.";

    private TranscriptionRefusal Unconfigured() =>
        configProblem is not null
            ? new TranscriptionRefusal(ConfigInvalidCode, configProblem)
            : KeyUnavailable
            ? new TranscriptionRefusal(KeyUnavailableCode, KeyUnavailableMessage)
            : new TranscriptionRefusal(NotConfiguredCode, NotConfiguredMessage);

    public TranscriptionRefusal? Refusal(Guid projectId)
    {
        if (settings is null)
        {
            return Unconfigured();
        }

        return !Covers(consents.Get(projectId))
            ? new TranscriptionRefusal(ConsentRequiredCode, ConsentRequiredMessage(settings.ProviderHost))
            : null;
    }

    public TranscriptionStatus Status(Guid projectId)
    {
        var consent = consents.Get(projectId);
        var covered = Covers(consent);
        return new TranscriptionStatus(settings is not null, settings?.ProviderHost, settings?.Model, covered, covered ? consent!.At : null, consent?.Host);
    }

    public TranscriptionRefusal? Allow(Guid projectId, DateTimeOffset now)
    {
        if (settings is null)
        {
            return Unconfigured();
        }

        consents.Grant(projectId, settings.ProviderHost, now);
        return null;
    }

    public void Revoke(Guid projectId) => consents.Revoke(projectId);

    private bool Covers(TranscriptionConsent? consent) =>
        settings is not null && consent is not null && string.Equals(consent.Host, settings.ProviderHost, StringComparison.OrdinalIgnoreCase);
}
