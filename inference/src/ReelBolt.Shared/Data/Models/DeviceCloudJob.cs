namespace ReelBolt.Shared.Data.Models;

public static class DeviceCloudCapabilities
{
    public const string Speech = "speech";
    public const string Video = "video";
    public const string Image = "image";
}

public static class DeviceCloudJobStates
{
    public const string FinishingSuffix = ":finishing";

    public const string ProviderCalledSuffix = ":called";

    public const string ProviderCallMarker = "provider-call-started";

    public const string Queued = "queued";
    public const string Running = "running";
    public const string Succeeded = "succeeded";
    public const string Failed = "failed";
    public const string Cancelled = "cancelled";

    public static bool IsOpen(string state) => state is Queued or Running;
}

/// <summary>
/// One speech or video operation a paired computer asked the hosted side to run (docs/runner-protocol.md, "Device cloud").
/// API-owned and never tenant-filtered: it is reached only through the device's own organization and device id.
/// </summary>
public class DeviceCloudJob
{
    public Guid Id { get; set; }

    public Guid OrganizationId { get; set; }

    public Guid DeviceId { get; set; }

    public Guid UserId { get; set; }

    public string Capability { get; set; } = string.Empty;

    public string State { get; set; } = DeviceCloudJobStates.Queued;

    public string RequestJson { get; set; } = "{}";

    public string? ErrorCode { get; set; }

    public string? Message { get; set; }

    public Guid? HoldReservationId { get; set; }

    public long HoldMillis { get; set; }

    public bool HoldClosed { get; set; }

    public long CreditsChargedMillis { get; set; }

    public string? RemoteJobId { get; set; }

    public string? ClaimedBy { get; set; }

    public DateTime? LeaseExpiresAt { get; set; }

    public string? ResultStorageKey { get; set; }

    public string? ContentType { get; set; }

    public long? SizeBytes { get; set; }

    public double? DurationSec { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    public DateTime? CompletedAt { get; set; }

    public DateTime? ResultExpiresAt { get; set; }

    public DateTime? ResultDeletedAt { get; set; }
}
