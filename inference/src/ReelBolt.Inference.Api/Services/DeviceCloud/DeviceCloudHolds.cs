using Microsoft.EntityFrameworkCore;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Billing;
using ReelBolt.Shared.Data.Models;

namespace ReelBolt.Inference.Api.Services.DeviceCloud;

public static class DeviceCloudHolds
{
    public static ChargeHold Of(DeviceCloudJob job) =>
        new(true, job.HoldReservationId, job.HoldMillis, 0, null)
        {
            OrganizationId = job.OrganizationId,
            Source = UsageSource.Editor,
            RequestId = job.Id
        };

    public static async Task CloseAsync(
        InferenceApiDbContext db, INonWorkflowChargeService? charges, DeviceCloudJob job, ILogger logger)
    {
        if (job.HoldClosed) return;
        long? chargedMillis = job.CreditsChargedMillis > 0 ? job.CreditsChargedMillis : null;
        bool sizePriced = job.Capability == DeviceCloudCapabilities.Image && DeviceCloudWork.Read(job.RequestJson)?.SizePriced == true;
        await NonWorkflowChargeResults.CloseHoldAsync(charges, Of(job), chargedMillis, logger, sizePriced);
        job.HoldClosed = true;
        await db.SaveChangesAsync(CancellationToken.None);
    }
}
