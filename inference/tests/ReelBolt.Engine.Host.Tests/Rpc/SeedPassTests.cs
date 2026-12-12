using System.Text.Json.Nodes;
using AwesomeAssertions;
using Xunit;

namespace ReelBolt.Engine.Host.Tests.Rpc;

/// <summary>
/// The two seeded passes of <c>analysis.run</c>. A seed is the host's input — a plate colour for
/// chroma, a placed region for feature — and the same seed on the same file must produce the same
/// tracks every time. See docs/engine-binary.md.
/// </summary>
public sealed class SeedPassTests
{
    private static async Task<RpcHarness> Initialized(int budgetSeconds = 180)
    {
        var harness = new RpcHarness(budgetSeconds: budgetSeconds);
        var response = await harness.CallAsync(0, "initialize", RpcHarness.InitializeParams());
        response["result"].Should().NotBeNull();
        return harness;
    }

    private static string ErrorCode(JsonObject response) => response["error"]!["data"]!["code"]!.GetValue<string>();

    private static string ErrorField(JsonObject response) => response["error"]!["data"]!["field"]!.GetValue<string>();

    private static JsonObject ChromaOptions(params (string Key, JsonNode Value)[] extra)
    {
        var options = new JsonObject { ["color"] = "green" };
        foreach ((string key, JsonNode value) in extra)
        {
            options[key] = value;
        }

        return new JsonObject { ["chroma"] = options };
    }

    private static JsonObject FeatureOptions(string label = "object", double atSec = 0.5)
    {
        var region = new JsonObject
        {
            ["x0"] = 0.2,
            ["y0"] = 0.2,
            ["x1"] = 0.6,
            ["y1"] = 0.2,
            ["x2"] = 0.2,
            ["y2"] = 0.6,
            ["x3"] = 0.6,
            ["y3"] = 0.6,
        };
        return new JsonObject
        {
            ["feature"] = new JsonObject
            {
                ["seeds"] = new JsonArray(new JsonObject { ["label"] = label, ["atSec"] = atSec, ["region"] = region }),
                ["sampleFps"] = 10,
                ["maxSide"] = 480,
            },
        };
    }

    [FfmpegUnixFact]
    public async Task Chroma_tracks_the_green_plate_from_its_colour_seed()
    {
        await using var harness = await Initialized();
        var clip = RpcFixtures.MakePlateClip("plate.mp4", 2);

        var response = await harness.CallAsync(1, "analysis.run", new JsonObject
        {
            ["path"] = clip,
            ["passes"] = new JsonArray("shots", "chroma"),
            ["options"] = ChromaOptions(("maxSampleFrames", 400)),
        });

        var chroma = response["result"]!["passes"]!["chroma"]!;
        chroma["ok"]!.GetValue<bool>().Should().BeTrue(chroma.ToJsonString());
        chroma["version"]!.GetValue<string>().Should().Be("chroma-1");
        var regions = chroma["result"]!["regions"]!.AsArray();
        regions.Should().NotBeEmpty();
        regions[0]!["method"]!.GetValue<string>().Should().Be("chroma");
        regions[0]!["colorName"]!.GetValue<string>().Should().Be("green");
        regions[0]!["id"]!.GetValue<string>().Should().Be("r0");
        regions[0]!["shotId"]!.GetValue<string>().Should().Be("s0");
        regions[0]!["sourceIndex"]!.GetValue<int>().Should().Be(0);
        regions[0]!["keyframes"]!.AsArray().Should().NotBeEmpty();
    }

    [FfmpegUnixFact]
    public async Task Feature_follows_a_placed_region_and_calls_it_by_its_label()
    {
        await using var harness = await Initialized();
        var clip = RpcFixtures.MakeStaticClip("static.mp4", 2);

        var response = await harness.CallAsync(1, "analysis.run", new JsonObject
        {
            ["path"] = clip,
            ["passes"] = new JsonArray("feature"),
            ["options"] = FeatureOptions("licence plate"),
        });

        response["error"].Should().BeNull(response.ToJsonString());
        var feature = response["result"]!["passes"]!["feature"]!;
        feature["ok"]!.GetValue<bool>().Should().BeTrue(feature.ToJsonString());
        feature["version"]!.GetValue<string>().Should().Be("feature-1");
        var regions = feature["result"]!["regions"]!.AsArray();
        regions.Should().NotBeEmpty();
        regions[0]!["method"]!.GetValue<string>().Should().Be("feature");
        regions[0]!["label"]!.GetValue<string>().Should().Be("licence plate");
        regions[0]!["id"]!.GetValue<string>().Should().Be("r0");
        regions[0]!["sourceIndex"]!.GetValue<int>().Should().Be(0);
        regions[0]!["keyframes"]!.AsArray().Should().NotBeEmpty();
    }

    [FfmpegUnixFact]
    public async Task Chroma_and_feature_are_deterministic_for_the_same_seed()
    {
        await using var harness = await Initialized();
        var plate = RpcFixtures.MakePlateClip("plate.mp4", 2);
        var still = RpcFixtures.MakeStaticClip("static.mp4", 2);
        var request = new JsonObject
        {
            ["path"] = plate,
            ["passes"] = new JsonArray("chroma"),
            ["options"] = ChromaOptions(("maxSampleFrames", 400)),
        };

        var first = await harness.CallAsync(1, "analysis.run", request.DeepClone());
        var second = await harness.CallAsync(2, "analysis.run", request.DeepClone());
        first["result"]!.ToJsonString().Should().Be(second["result"]!.ToJsonString());

        var featureRequest = new JsonObject
        {
            ["path"] = still,
            ["passes"] = new JsonArray("feature"),
            ["options"] = FeatureOptions(),
        };
        var featureFirst = await harness.CallAsync(3, "analysis.run", featureRequest.DeepClone());
        var featureSecond = await harness.CallAsync(4, "analysis.run", featureRequest.DeepClone());
        featureFirst["result"]!.ToJsonString().Should().Be(featureSecond["result"]!.ToJsonString());
    }

    [FfmpegUnixFact]
    public async Task A_seeded_pass_asked_for_without_a_seed_answers_pass_not_available()
    {
        await using var harness = await Initialized();
        var plate = RpcFixtures.MakePlateClip("plate.mp4", 1);
        var still = RpcFixtures.MakeStaticClip("static.mp4", 1);

        var chroma = await harness.CallAsync(1, "analysis.run", new JsonObject { ["path"] = plate, ["passes"] = new JsonArray("chroma") });
        chroma["result"]!["passes"]!["chroma"]!["ok"]!.GetValue<bool>().Should().BeFalse();
        chroma["result"]!["passes"]!["chroma"]!["code"]!.GetValue<string>().Should().Be("PASS_NOT_AVAILABLE");

        var feature = await harness.CallAsync(2, "analysis.run", new JsonObject { ["path"] = still, ["passes"] = new JsonArray("feature") });
        feature["result"]!["passes"]!["feature"]!["ok"]!.GetValue<bool>().Should().BeFalse();
        feature["result"]!["passes"]!["feature"]!["code"]!.GetValue<string>().Should().Be("PASS_NOT_AVAILABLE");
    }

    [FfmpegUnixFact]
    public async Task A_bad_chroma_seed_is_refused_by_field()
    {
        await using var harness = await Initialized();
        var plate = RpcFixtures.MakePlateClip("plate.mp4", 1);

        var colour = await harness.CallAsync(1, "analysis.run", new JsonObject
        {
            ["path"] = plate,
            ["passes"] = new JsonArray("chroma"),
            ["options"] = new JsonObject { ["chroma"] = new JsonObject { ["color"] = "red" } },
        });
        ErrorCode(colour).Should().Be("ENGINE_INVALID_PARAMS");
        ErrorField(colour).Should().Be("chroma.color");

        var missing = await harness.CallAsync(2, "analysis.run", new JsonObject
        {
            ["path"] = plate,
            ["passes"] = new JsonArray("chroma"),
            ["options"] = new JsonObject { ["chroma"] = new JsonObject() },
        });
        ErrorCode(missing).Should().Be("ENGINE_INVALID_PARAMS");
        ErrorField(missing).Should().Be("chroma.color");

        var frames = await harness.CallAsync(3, "analysis.run", new JsonObject
        {
            ["path"] = plate,
            ["passes"] = new JsonArray("chroma"),
            ["options"] = ChromaOptions(("maxSampleFrames", 5)),
        });
        ErrorCode(frames).Should().Be("ENGINE_INVALID_PARAMS");
        ErrorField(frames).Should().Be("chroma.maxSampleFrames");
    }

    [FfmpegUnixFact]
    public async Task A_bad_feature_seed_is_refused_by_field()
    {
        await using var harness = await Initialized();
        var still = RpcFixtures.MakeStaticClip("static.mp4", 1);

        var empty = await harness.CallAsync(1, "analysis.run", new JsonObject
        {
            ["path"] = still,
            ["passes"] = new JsonArray("feature"),
            ["options"] = new JsonObject { ["feature"] = new JsonObject { ["seeds"] = new JsonArray() } },
        });
        ErrorCode(empty).Should().Be("ENGINE_INVALID_PARAMS");
        ErrorField(empty).Should().Be("feature.seeds");

        var outside = await harness.CallAsync(2, "analysis.run", new JsonObject
        {
            ["path"] = still,
            ["passes"] = new JsonArray("feature"),
            ["options"] = new JsonObject
            {
                ["feature"] = new JsonObject
                {
                    ["seeds"] = new JsonArray(new JsonObject
                    {
                        ["region"] = new JsonObject { ["x0"] = 2.0, ["y0"] = 0.0, ["x1"] = 1.0, ["y1"] = 0.0, ["x2"] = 0.0, ["y2"] = 1.0, ["x3"] = 1.0, ["y3"] = 1.0 },
                    }),
                },
            },
        });
        ErrorCode(outside).Should().Be("ENGINE_INVALID_PARAMS");
        ErrorField(outside).Should().Be("feature.seeds[0].x0");
    }

    [FfmpegUnixFact]
    public async Task An_option_for_a_pass_that_was_not_requested_is_refused()
    {
        await using var harness = await Initialized();
        var plate = RpcFixtures.MakePlateClip("plate.mp4", 1);

        var response = await harness.CallAsync(1, "analysis.run", new JsonObject
        {
            ["path"] = plate,
            ["passes"] = new JsonArray("shots"),
            ["options"] = ChromaOptions(),
        });

        ErrorCode(response).Should().Be("ENGINE_INVALID_PARAMS");
        ErrorField(response).Should().Be("options.chroma");
    }

    [FfmpegUnixFact]
    public async Task An_unknown_option_is_refused()
    {
        await using var harness = await Initialized();
        var plate = RpcFixtures.MakePlateClip("plate.mp4", 1);

        var response = await harness.CallAsync(1, "analysis.run", new JsonObject
        {
            ["path"] = plate,
            ["passes"] = new JsonArray("chroma"),
            ["options"] = new JsonObject { ["transcript"] = new JsonObject() },
        });

        ErrorCode(response).Should().Be("ENGINE_INVALID_PARAMS");
        ErrorField(response).Should().Be("options.transcript");
    }

    [FfmpegUnixFact]
    public async Task Chroma_grid_and_sample_rate_bounds_are_refused_not_clamped()
    {
        await using var harness = await Initialized();
        var plate = RpcFixtures.MakePlateClip("plate.mp4", 1);

        foreach ((string key, JsonNode value) in new (string, JsonNode)[]
                 {
                     ("gridWidth", 10), ("gridWidth", 4096), ("gridHeight", 10), ("sampleFps", 0.2), ("sampleFps", 31),
                 })
        {
            var response = await harness.CallAsync(1, "analysis.run", new JsonObject
            {
                ["path"] = plate,
                ["passes"] = new JsonArray("chroma"),
                ["options"] = ChromaOptions((key, value)),
            });

            ErrorCode(response).Should().Be("ENGINE_INVALID_PARAMS", $"{key}={value}");
            ErrorField(response).Should().Be($"chroma.{key}");
        }
    }

    [FfmpegUnixFact]
    public async Task A_too_long_feature_label_is_refused_by_seed_field()
    {
        await using var harness = await Initialized();
        var still = RpcFixtures.MakeStaticClip("static.mp4", 1);
        var region = new JsonObject
        {
            ["x0"] = 0.2,
            ["y0"] = 0.2,
            ["x1"] = 0.6,
            ["y1"] = 0.2,
            ["x2"] = 0.2,
            ["y2"] = 0.6,
            ["x3"] = 0.6,
            ["y3"] = 0.6,
        };

        var response = await harness.CallAsync(1, "analysis.run", new JsonObject
        {
            ["path"] = still,
            ["passes"] = new JsonArray("feature"),
            ["options"] = new JsonObject
            {
                ["feature"] = new JsonObject
                {
                    ["seeds"] = new JsonArray(new JsonObject
                    {
                        ["label"] = new string('x', 201),
                        ["atSec"] = 0.5,
                        ["region"] = region,
                    }),
                },
            },
        });

        ErrorCode(response).Should().Be("ENGINE_INVALID_PARAMS");
        ErrorField(response).Should().Be("feature.seeds[0].label");
    }

    [FfmpegUnixFact]
    public async Task A_concurrent_non_seeded_analysis_does_not_clear_a_seeded_pass_scratch()
    {
        string root = RpcFixtures.NewScratchRoot();
        await using var harness = new RpcHarness(budgetSeconds: 240);
        var init = RpcHarness.InitializeParams();
        init["scratchRoot"] = root;
        (await harness.CallAsync(0, "initialize", init))["result"].Should().NotBeNull();
        var plate = RpcFixtures.MakePlateClip("plate.mp4", 4);

        await harness.SendRequestAsync(10, "analysis.run", new JsonObject
        {
            ["path"] = plate,
            ["passes"] = new JsonArray("chroma"),
            ["options"] = ChromaOptions(("maxSampleFrames", 3000)),
        });

        string analysisRoot = Path.Combine(root, "analysis");
        var deadline = DateTime.UtcNow.AddSeconds(20);
        bool started;
        do
        {
            started = Directory.Exists(analysisRoot) && Directory.EnumerateDirectories(analysisRoot).Any();
            if (!started)
            {
                await Task.Delay(50);
            }
        }
        while (!started && DateTime.UtcNow < deadline);
        started.Should().BeTrue("the seeded pass should create its scratch under analysis/");

        await harness.SendRequestAsync(11, "analysis.run", new JsonObject
        {
            ["path"] = plate,
            ["passes"] = new JsonArray("shots"),
        });
        var first = await harness.ReadAsync();
        var second = await harness.ReadAsync();
        var byId = new[] { first, second }.ToDictionary(r => r["id"]!.GetValue<int>());
        byId[10]["result"]!["passes"]!["chroma"]!["ok"]!.GetValue<bool>().Should().BeTrue(byId[10].ToJsonString());
        byId[11]["result"]!["passes"]!["shots"]!["ok"]!.GetValue<bool>().Should().BeTrue();
    }

    [FfmpegUnixFact]
    public async Task Seeded_ids_are_chroma_first_whatever_order_the_passes_are_requested_in()
    {
        await using var harness = await Initialized();
        var clip = RpcFixtures.MakeMixedClip("mixed.mp4", 2);
        var region = new JsonObject
        {
            ["x0"] = 0.05,
            ["y0"] = 0.4,
            ["x1"] = 0.35,
            ["y1"] = 0.4,
            ["x2"] = 0.05,
            ["y2"] = 0.9,
            ["x3"] = 0.35,
            ["y3"] = 0.9,
        };
        var chromaSeed = new JsonObject { ["color"] = "green", ["maxSampleFrames"] = 1000 };
        var featureSeed = new JsonObject
        {
            ["seeds"] = new JsonArray(new JsonObject { ["label"] = "object", ["atSec"] = 0.5, ["region"] = region }),
            ["sampleFps"] = 10,
            ["maxSide"] = 480,
        };

        async Task<(JsonArray Chroma, JsonArray Feature)> RunAsync(string[] passes)
        {
            var array = new JsonArray();
            var options = new JsonObject();
            foreach (string pass in passes)
            {
                array.Add(pass);
                options[pass] = pass == "chroma" ? chromaSeed.DeepClone() : featureSeed.DeepClone();
            }

            var response = await harness.CallAsync(1, "analysis.run", new JsonObject
            {
                ["path"] = clip,
                ["passes"] = array,
                ["options"] = options,
            });
            var passNodes = response["result"]!["passes"]!;
            passNodes["chroma"]!["ok"]!.GetValue<bool>().Should().BeTrue(passNodes["chroma"]!.ToJsonString());
            passNodes["feature"]!["ok"]!.GetValue<bool>().Should().BeTrue(passNodes["feature"]!.ToJsonString());
            return (passNodes["chroma"]!["result"]!["regions"]!.AsArray(), passNodes["feature"]!["result"]!["regions"]!.AsArray());
        }

        var reversed = await RunAsync(["feature", "chroma"]);
        var ordered = await RunAsync(["chroma", "feature"]);

        reversed.Chroma.Count.Should().BePositive();
        reversed.Feature.Count.Should().BePositive();
        reversed.Chroma[0]!["id"]!.GetValue<string>().Should().Be("r0");
        reversed.Feature[0]!["id"]!.GetValue<string>().Should().Be($"r{reversed.Chroma.Count}");
        ordered.Chroma[0]!["id"]!.GetValue<string>().Should().Be("r0");
        ordered.Feature[0]!["id"]!.GetValue<string>().Should().Be($"r{ordered.Chroma.Count}");
    }
}
