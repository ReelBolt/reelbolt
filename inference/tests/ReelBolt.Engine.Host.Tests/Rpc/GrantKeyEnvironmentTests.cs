using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using ReelBolt.Engine.Host.Rpc;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using Xunit;

namespace ReelBolt.Engine.Host.Tests.Rpc;

[CollectionDefinition("grant-key-env", DisableParallelization = true)]
public sealed class GrantKeyEnvironmentCollection
{
}

/// <summary>
/// The production key path end to end: ENGINE_GRANT_PUBLIC_KEY carries a P-256 SPKI DER, the engine reads it
/// at initialize, and a grant signed with the matching private key renders. No test seam is used here.
/// </summary>
[Collection("grant-key-env")]
public sealed class GrantKeyEnvironmentTests
{
    private static readonly Guid ProjectId = Guid.Parse("77777777-7777-4777-8777-777777777777");
    private static readonly Guid FileId = Guid.Parse("88888888-8888-4888-8888-888888888888");

    private static EditTimeline Document() => new(
        Guid.NewGuid(),
        ProjectId,
        "doc",
        new EditTimelineSettings(320, 180, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0),
        [new Track(Guid.NewGuid(), TrackKind.Video, "V", null, 64, false, true, false, false, null,
            [new MediaClip(Guid.NewGuid(), "clip", 0, 45, new AssetRef(AssetRefKind.ProjectFile, FileId, null), 0)])],
        []);

    private static JsonNode NotAvailable() => new JsonObject
    {
        ["error"] = new JsonObject { ["code"] = -32000, ["message"] = "not available", ["data"] = new JsonObject { ["code"] = "not_available" } },
    };

    [FfmpegFact]
    public async Task A_grant_signed_with_the_env_key_renders_end_to_end()
    {
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Environment.SetEnvironmentVariable("ENGINE_GRANT_PUBLIC_KEY", Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()));
        try
        {
            await using var harness = new RpcHarness(budgetSeconds: 180);
            string outputRoot = RpcFixtures.NewScratchRoot();
            JsonObject init = RpcHarness.InitializeParams();
            init["outputRoot"] = outputRoot;
            (await harness.CallAsync(0, "initialize", init))["result"].Should().NotBeNull();
            string clip = RpcFixtures.MakeClip("env-clip.mp4", "320x180", 2, withAudio: true);
            JsonObject probe = (await harness.CallAsync(1, "media.probe", new JsonObject { ["path"] = clip }))["result"]!.AsObject();

            EditTimeline document = Document();
            var source = new AssetRef(AssetRefKind.ProjectFile, FileId, null);
            IReadOnlyList<CensorWindow> windows = [new(0, 0, 1)];
            DateTimeOffset now = DateTimeOffset.UtcNow;
            var grant = new CensorGrant(
                CensorGrantEncoding.Version,
                document.Id,
                CensorGrantEncoding.DocumentDigest(document),
                0,
                document.Settings.Width,
                document.Settings.Height,
                windows,
                CensorGrantEncoding.WindowsDigest(windows),
                [],
                CensorGrantEncoding.RegionsDigest([]),
                new Dictionary<string, string> { [CensorGrantEncoding.AssetKey(source)] = CensorGrantEncoding.FileDigest(clip) },
                TextScreened: false,
                now.AddMinutes(-1),
                now.AddMinutes(5),
                Guid.NewGuid().ToString("N"),
                CensorGrantEncoding.RenderScope);
            string signature = Convert.ToBase64String(
                key.SignData(CensorGrantEncoding.Encode(grant), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
            var request = new JsonObject
            {
                ["document"] = JsonSerializer.SerializeToNode(document, EditTimelineJson.Options),
                ["config"] = JsonSerializer.SerializeToNode(
                    new TimelineRenderStepConfig(document.Id, Preset: TimelineRenderPreset.Master, OutputFileName: "out.mp4", RegisterProjectFile: false),
                    TimelineRenderStepExecutor.ConfigJsonOptions),
                ["assets"] = new JsonObject
                {
                    [$"projectFile:{FileId}"] = new JsonObject { ["localPath"] = clip, ["fingerprint"] = "clip|1", ["probe"] = probe.DeepClone() },
                },
                ["outputPath"] = Path.Combine(outputRoot, "env.mp4"),
                ["clearance"] = new JsonObject
                {
                    ["kind"] = "grant",
                    ["grant"] = JsonSerializer.SerializeToNode(grant, JsonSerializerOptions.Web),
                    ["signature"] = signature,
                },
                ["progressToken"] = "env",
            };

            await harness.SendRequestAsync(2, "render.timeline", request);
            JsonObject response;
            while (true)
            {
                JsonObject message = await harness.ReadAsync();
                if (message["method"] is JsonValue)
                {
                    if (message["id"] is not null)
                    {
                        await harness.SendAsync(new JsonObject
                        {
                            ["jsonrpc"] = "2.0",
                            ["id"] = message["id"]!.DeepClone(),
                            ["error"] = NotAvailable()["error"]!.DeepClone(),
                        });
                    }

                    continue;
                }

                response = message;
                break;
            }

            response["error"].Should().BeNull(response.ToJsonString());
            File.Exists(Path.Combine(outputRoot, "env.mp4")).Should().BeTrue();
        }
        finally
        {
            Environment.SetEnvironmentVariable("ENGINE_GRANT_PUBLIC_KEY", null);
        }
    }
}
