using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using ReelBolt.Inference.Api.Services.DeviceCloud;
using ReelBolt.Inference.Api.Services.FolderSync;
using ReelBolt.Inference.Api.Services.Storage;
using ReelBolt.Shared.Data.Models;

namespace ReelBolt.Inference.Api.Controllers;

/// <summary>
/// What a paired computer may ask of ReelBolt cloud: account facts, and speech, video and picture generation with the workspace's
/// credits (docs/runner-protocol.md, "Device cloud"). Signed like folder sync (<see cref="DeviceAuthenticationFilter"/>), acting
/// as the pairing user inside the device's own organization; a computer sees only its own jobs.
/// </summary>
[ApiController]
[Route("api/v1/device/cloud")]
[AllowAnonymous]
[ServiceFilter(typeof(DeviceAuthenticationFilter))]
public class DeviceCloudController(
    DeviceCloudService cloud,
    DeviceProjectAccess access,
    IFileStorageService storage) : ControllerBase
{
    private DeviceContext Device => HttpContext.GetDevice();

    [HttpGet("account")]
    public async Task<IActionResult> Account(CancellationToken ct)
    {
        if (!await access.PairingUserMayEditAsync(Device, ct)) return OwnerLacksAccess();
        return Ok(await cloud.AccountAsync(Device, ct));
    }

    [HttpPost("speech/estimate")]
    public async Task<IActionResult> EstimateSpeech([FromBody] SpeechRequestBody body, CancellationToken ct) =>
        !await access.PairingUserMayEditAsync(Device, ct) ? OwnerLacksAccess() : Answer(await cloud.EstimateSpeechAsync(Device, body, ct), StatusCodes.Status200OK);

    [HttpPost("video/estimate")]
    public async Task<IActionResult> EstimateVideo([FromBody] VideoRequestBody body, CancellationToken ct) =>
        !await access.PairingUserMayEditAsync(Device, ct) ? OwnerLacksAccess() : Answer(await cloud.EstimateVideoAsync(Device, body, ct), StatusCodes.Status200OK);

    [HttpPost("image/estimate")]
    public async Task<IActionResult> EstimateImage([FromBody] ImageRequestBody body, CancellationToken ct) =>
        !await access.PairingUserMayEditAsync(Device, ct) ? OwnerLacksAccess() : Answer(await cloud.EstimateImageAsync(Device, body, ct), StatusCodes.Status200OK);

    [HttpPost("image/start")]
    public async Task<IActionResult> StartImage([FromBody] ImageStartBody body, CancellationToken ct) =>
        !await access.PairingUserMayEditAsync(Device, ct) ? OwnerLacksAccess() : Answer(await cloud.StartImageAsync(Device, body, ct), StatusCodes.Status202Accepted);

    [HttpPost("speech/start")]
    public async Task<IActionResult> StartSpeech([FromBody] SpeechStartBody body, CancellationToken ct) =>
        !await access.PairingUserMayEditAsync(Device, ct) ? OwnerLacksAccess() : Answer(await cloud.StartSpeechAsync(Device, body, ct), StatusCodes.Status202Accepted);

    [HttpPost("video/start")]
    public async Task<IActionResult> StartVideo([FromBody] VideoStartBody body, CancellationToken ct) =>
        !await access.PairingUserMayEditAsync(Device, ct) ? OwnerLacksAccess() : Answer(await cloud.StartVideoAsync(Device, body, ct), StatusCodes.Status202Accepted);

    [HttpGet("jobs/{jobId:guid}")]
    public async Task<IActionResult> GetJob(Guid jobId, CancellationToken ct)
    {
        if (!await access.PairingUserMayEditAsync(Device, ct)) return OwnerLacksAccess();
        DeviceCloudJob? job = await cloud.FindAsync(Device, jobId, ct);
        return job is null ? JobNotFound() : Ok(DeviceCloudService.Describe(job));
    }

    [HttpGet("jobs/{jobId:guid}/result")]
    public async Task<IActionResult> GetResult(Guid jobId, CancellationToken ct)
    {
        if (!await access.PairingUserMayEditAsync(Device, ct)) return OwnerLacksAccess();
        DeviceCloudJob? job = await cloud.FindAsync(Device, jobId, ct);
        if (job is null) return JobNotFound();
        if (job.State != DeviceCloudJobStates.Succeeded)
        {
            return StatusCode(StatusCodes.Status409Conflict, new
            {
                code = DeviceCloudCodes.ResultNotReady,
                message = "This job has no result to download."
            });
        }

        if (job.ResultDeletedAt is not null || job.ResultStorageKey is null)
        {
            return StatusCode(StatusCodes.Status410Gone, new
            {
                code = DeviceCloudCodes.ResultExpired,
                message = "This result was kept for a short time and has been removed. Start the job again."
            });
        }

        Stream content;
        try
        {
            content = await storage.DownloadAsync(job.Id, job.ResultStorageKey, ct);
        }
        catch (Exception ex) when (ex is FileNotFoundException || ex is Amazon.S3.AmazonS3Exception { StatusCode: System.Net.HttpStatusCode.NotFound })
        {
            return StatusCode(StatusCodes.Status410Gone, new
            {
                code = DeviceCloudCodes.ResultExpired,
                message = "This result was kept for a short time and has been removed. Start the job again."
            });
        }

        string fileName = job.Capability switch
        {
            DeviceCloudCapabilities.Video => "clip.mp4",
            DeviceCloudCapabilities.Image => DeviceCloudImages.FileNameFor(job.ContentType),
            _ => "speech.wav"
        };
        ServedContent served = SafeContentPolicy.Decide(job.ContentType, fileName);
        SafeContentPolicy.ApplySecurityHeaders(Response);
        Response.Headers.CacheControl = "no-store";
        Response.Headers["Content-Disposition"] = SafeContentPolicy.BuildContentDisposition(false, fileName);
        return File(content, served.ContentType);
    }

    [HttpPost("jobs/{jobId:guid}/cancel")]
    public async Task<IActionResult> Cancel(Guid jobId, CancellationToken ct)
    {
        if (!await access.PairingUserMayEditAsync(Device, ct)) return OwnerLacksAccess();
        DeviceCloudJob? job = await cloud.FindAsync(Device, jobId, ct);
        if (job is null) return JobNotFound();
        return Ok(DeviceCloudService.Describe(await cloud.CancelAsync(job, ct)));
    }

    private IActionResult Answer<T>(DeviceCloudOutcome<T> outcome, int successStatus)
    {
        if (outcome.Refusal is not { } refusal) return StatusCode(successStatus, outcome.Value);
        if (refusal.Extra is not null && refusal.Extra.TryGetValue("retryAfterSec", out object? retry) && retry is int seconds)
            Response.Headers.RetryAfter = seconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return StatusCode(refusal.Status, refusal.Body());
    }

    private ObjectResult JobNotFound() => StatusCode(StatusCodes.Status404NotFound, new
    {
        code = DeviceCloudCodes.JobNotFound,
        message = "This job does not exist on this computer."
    });

    private ObjectResult OwnerLacksAccess() => StatusCode(StatusCodes.Status403Forbidden, new
    {
        error = "device_owner_lacks_access",
        message = "The person who connected this computer can no longer change projects in this workspace. Connect the computer again with an account that can."
    });
}
