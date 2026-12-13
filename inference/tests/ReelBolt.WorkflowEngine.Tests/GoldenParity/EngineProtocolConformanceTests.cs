#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Video;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>
/// The acceptance gate for moving a render behind the engine binary: every document the golden-parity harness renders is rendered
/// in process and through a spawned <c>reelbolt-engine rpc</c> over stdio, and the two must agree on the ffmpeg argv and on the
/// bytes of the output file.
/// </summary>
/// <remarks>
/// The suite lives in this project because the harness, its fixture generator and the in-process seam adapter are test code
/// here; a separate project would have to reference this one. The binary is built by the project reference to the engine host
/// (build order only) and started as <c>dotnet reelbolt-engine.dll rpc</c>, the same entry the published single file runs.
/// </remarks>
[Collection(GoldenParityCollection.Name)]
public sealed class EngineProtocolConformanceTests(GoldenParityTestEnvironment environment)
{
    [FfmpegToolsFact]
    public async Task Every_golden_parity_render_has_the_same_argv_and_output_hash_through_the_binary()
    {
        string? dll = EngineProcess.LocateHostDll();
        bool published = Environment.GetEnvironmentVariable(EngineProcess.PublishedEngineVariable) is { Length: > 0 } exe && File.Exists(exe);
        Assert.True(published || (dll is not null && File.Exists(dll)), "the engine host was not built next to the tests: build ReelBolt.sln first");

        string root = Directory.CreateTempSubdirectory("engine-conformance-").FullName;
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        try
        {
            string fonts = Directory.CreateDirectory(Path.Combine(root, "fonts")).FullName;
            string font = Path.Combine(fonts, "a.ttf");
            File.WriteAllText(font, "font");
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(fonts, (UnixFileMode)0x1ED);
                File.SetUnixFileMode(font, (UnixFileMode)0x1A4);
            }

            string workingDirectory = Path.Combine(root, "golden");
            string measurements = Path.Combine(root, "measurements.json");

            RecordingSeam inProcess = null!;
            GoldenParityRequest inProcessRequest = environment.BuildRequest(environment.Runner, workingDirectory, measurements);
            inProcess = new RecordingSeam(new TimelineRenderSeamAdapter(
                environment.Runner,
                path => GoldenParityAssets.ResolvePath(path, GoldenParityHarness.FixtureDirectoryFor(workingDirectory)),
                Path.Combine(workingDirectory, "timeline-render-scratch"),
                environment.ToolTimeout,
                font));
            await GoldenParityHarness.RunAsync(inProcessRequest with { TimelineRenderPath = inProcess });

            await using EngineProcess engine = await EngineProcess.StartAsync(dll!, root, font, fonts, environment.FfmpegPath, environment.FfprobePath);
            RecordingSeam viaBinary = new(new RpcTimelineRenderSeam(
                engine,
                path => GoldenParityAssets.ResolvePath(path, GoldenParityHarness.FixtureDirectoryFor(workingDirectory)),
                engine.OutputRoot));
            await GoldenParityHarness.RunAsync(environment.BuildRequest(environment.Runner, workingDirectory, measurements) with { TimelineRenderPath = viaBinary });

            inProcess.Renders.Select(r => Path.GetFileName(r.OutputPath)).Should().Equal(
                ["p1-timeline-render-a.mp4", "p1-timeline-render-b.mp4", "p3-shifted.mp4"],
                "these are exactly the renders the golden harness sends through the timeline render path; a new golden case must be added here on purpose");
            inProcess.Renders.Should().OnlyContain(r => r.Invocations.Count > 0);
            viaBinary.Renders.Count.Should().Be(inProcess.Renders.Count);
            string ffmpegVersion = FfmpegVersionLine(environment.FfmpegPath);
            if (Environment.GetEnvironmentVariable(RecordVariable) is { Length: > 0 } recordPath)
            {
                File.WriteAllText(recordPath, JsonSerializer.Serialize(
                    new LinuxRecording(ffmpegVersion, inProcess.Renders.Select(r => new LinuxRender(r.DocumentId, r.Sha256, Normalise(r.Invocations, r.OutputPath, null))).ToList()),
                    new JsonSerializerOptions { WriteIndented = true }));
            }

            LinuxRecording recorded = JsonSerializer.Deserialize<LinuxRecording>(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "TestData", "engine-conformance.linux.json")))!;
            recorded.Renders.Count.Should().Be(inProcess.Renders.Count, "the committed Linux recording must list every render the harness sends");
            for (int i = 0; i < viaBinary.Renders.Count; i++)
            {
                RecordedRender actual = viaBinary.Renders[i];
                LinuxRender linux = recorded.Renders[i];
                actual.DocumentId.Should().Be(linux.DocumentId, $"render {i} against the Linux recording");
                Normalise(actual.Invocations, actual.OutputPath, engine).Should().Equal(linux.Argv, $"argv of render {i} against the Linux recording");
                if (ffmpegVersion == recorded.FfmpegVersion)
                {
                    actual.Sha256.Should().Be(linux.Sha256, $"output hash of render {i} against the Linux recording, same ffmpeg build");
                }
            }

            for (int i = 0; i < inProcess.Renders.Count; i++)
            {
                RecordedRender expected = inProcess.Renders[i];
                RecordedRender actual = viaBinary.Renders[i];
                actual.DocumentId.Should().Be(expected.DocumentId, $"render {i}");
                Normalise(actual.Invocations, actual.OutputPath, engine).Should().Equal(Normalise(expected.Invocations, expected.OutputPath, null), $"argv of render {i}");
                actual.Sha256.Should().Be(expected.Sha256, $"output hash of render {i}");
            }
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    private static List<string> Normalise(IReadOnlyList<IReadOnlyList<string>> invocations, string outputPath, EngineProcess? engine)
    {
        List<string> lines = [];
        foreach (IReadOnlyList<string> argv in invocations)
        {
            string line = string.Join('\u001f', argv).Replace(outputPath, "$OUT", StringComparison.Ordinal);
            line = System.Text.RegularExpressions.Regex.Replace(line, @"[^\u001f]*[/\\]timeline-render-scratch[/\\]work", "$SCRATCH");
            line = System.Text.RegularExpressions.Regex.Replace(line, @"[^\u001f]*[/\\]golden[/\\]fixture[/\\]", "$FIXTURE/");
            if (engine is not null)
            {
                string root = OperatingSystem.IsWindows() ? @"[^\u001f]*" : System.Text.RegularExpressions.Regex.Escape(engine.ScratchRoot);
                line = System.Text.RegularExpressions.Regex.Replace(line, root + @"[/\\]work[/\\]render-[0-9a-f]{32}", "$SCRATCH");
            }
            line = System.Text.RegularExpressions.Regex.Replace(line, @"\$(SCRATCH|FIXTURE)[/\\][^\u001f]*", m => m.Value.Replace('\\', '/'));
            line = System.Text.RegularExpressions.Regex.Replace(line, @"region-(\d{4})-[0-9a-f]{16}", "region-$1-$HASH");
            lines.Add(line);
        }

        return lines;
    }

    private const string RecordVariable = "REELBOLT_RECORD_ENGINE_CONFORMANCE";

    private sealed record LinuxRender(Guid DocumentId, string Sha256, List<string> Argv);

    private sealed record LinuxRecording(string FfmpegVersion, List<LinuxRender> Renders);

    private static string FfmpegVersionLine(string ffmpegPath)
    {
        using Process process = Process.Start(new ProcessStartInfo(ffmpegPath, "-version") { RedirectStandardOutput = true, UseShellExecute = false })!;
        string first = process.StandardOutput.ReadLine() ?? string.Empty;
        process.WaitForExit();
        return first.Split(" Copyright", 2)[0];
    }

    private sealed record RecordedRender(Guid DocumentId, string OutputPath, IReadOnlyList<IReadOnlyList<string>> Invocations, string Sha256);

    private sealed class RecordingSeam(ITimelineRenderSeam inner) : ITimelineRenderSeam
    {
        public List<RecordedRender> Renders { get; } = [];

        public async Task<TimelineRenderProduct> RenderAsync(EditTimeline document, string outputPath, CancellationToken cancellationToken = default)
        {
            TimelineRenderProduct product = await inner.RenderAsync(document, outputPath, cancellationToken).ConfigureAwait(false);
            string hash = Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(product.OutputPath, cancellationToken).ConfigureAwait(false)));
            Renders.Add(new RecordedRender(document.Id, outputPath, product.Invocations, hash));
            return product;
        }
    }

    private sealed class RpcTimelineRenderSeam(EngineProcess engine, Func<AssetRef, string> resolveAssetPath, string outputRoot) : ITimelineRenderSeam
    {
        private int _renders;

        public async Task<TimelineRenderProduct> RenderAsync(EditTimeline document, string outputPath, CancellationToken cancellationToken = default)
        {
            JsonObject assets = [];
            foreach (AssetRef reference in document.Tracks.SelectMany(t => t.Items).OfType<MediaClip>().Select(c => c.AssetRef).Distinct())
            {
                string path = resolveAssetPath(reference);
                JsonNode probe = await engine.CallAsync("media.probe", new JsonObject { ["path"] = path }, cancellationToken).ConfigureAwait(false) ?? throw new InvalidOperationException("no probe");
                string key = reference.Kind == AssetRefKind.ProjectFile ? $"projectFile:{reference.ProjectFileId}" : $"stepResult:{reference.StepResultId}";
                assets[key] = new JsonObject
                {
                    ["localPath"] = path,
                    ["fingerprint"] = $"{Path.GetFileName(path)}|{new FileInfo(path).Length}",
                    ["probe"] = probe.DeepClone(),
                };
            }

            string produced = Path.Combine(outputRoot, $"render-{Interlocked.Increment(ref _renders)}.mp4");
            JsonNode result = await engine.CallAsync("render.timeline", new JsonObject
            {
                ["document"] = JsonSerializer.SerializeToNode(document, EditTimelineJson.Options),
                ["config"] = JsonSerializer.SerializeToNode(TimelineRenderSeamAdapter.ParityConfig(document.Id), TimelineRenderStepExecutor.ConfigJsonOptions),
                ["assets"] = assets,
                ["outputPath"] = produced,
                ["clearance"] = new JsonObject { ["kind"] = "stored", ["documentId"] = document.Id.ToString("D") },
            }, cancellationToken).ConfigureAwait(false) ?? throw new InvalidOperationException("no render result");

            File.Copy(produced, outputPath, overwrite: true);
            IReadOnlyList<IReadOnlyList<string>> invocations = [.. result["invocations"]!.AsArray().Select(a => (IReadOnlyList<string>)[.. a!.AsArray().Select(x => x!.GetValue<string>())])];
            return new TimelineRenderProduct(outputPath, invocations.Select(argv => (IReadOnlyList<string>)[.. argv.Select(x => x.Replace(produced, outputPath, StringComparison.Ordinal))]).ToList());
        }
    }

    private sealed class EngineProcess : IAsyncDisposable
    {
        private readonly Process _process;
        private int _nextId;

        private EngineProcess(Process process, string scratchRoot, string outputRoot)
        {
            _process = process;
            ScratchRoot = scratchRoot;
            OutputRoot = outputRoot;
        }

        public string ScratchRoot { get; }

        public string OutputRoot { get; }

        public static string DotnetHost()
        {
            string? current = Environment.ProcessPath;
            if (current is not null && string.Equals(Path.GetFileNameWithoutExtension(current), "dotnet", StringComparison.OrdinalIgnoreCase))
                return current;

            string? fromCli = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
            if (!string.IsNullOrEmpty(fromCli) && File.Exists(fromCli))
                return fromCli;

            string runtimeDirectory = System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string installRoot = Path.GetFullPath(Path.Combine(runtimeDirectory, "..", "..", ".."));
            string executable = Path.Combine(installRoot, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
            return File.Exists(executable) ? executable : throw new FileNotFoundException("the dotnet host was not found", executable);
        }

        public const string PublishedEngineVariable = "REELBOLT_ENGINE_EXE";

        public static string CreatePrivateDirectory(string path)
        {
            if (OperatingSystem.IsWindows())
            {
                System.Security.Principal.SecurityIdentifier user = System.Security.Principal.WindowsIdentity.GetCurrent().User!;
                System.Security.AccessControl.DirectorySecurity security = new();
                security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
                foreach (System.Security.Principal.SecurityIdentifier principal in new[] { user, new("S-1-5-18"), new("S-1-5-32-544") })
                {
                    security.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
                        principal,
                        System.Security.AccessControl.FileSystemRights.FullControl,
                        System.Security.AccessControl.InheritanceFlags.ContainerInherit | System.Security.AccessControl.InheritanceFlags.ObjectInherit,
                        System.Security.AccessControl.PropagationFlags.None,
                        System.Security.AccessControl.AccessControlType.Allow));
                }

                DirectoryInfo info = new(path);
                info.Create(security);
                return info.FullName;
            }

            string created = Directory.CreateDirectory(path).FullName;
            File.SetUnixFileMode(created, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            return created;
        }

        public static string? LocateHostDll()
        {
            string? dir = AppContext.BaseDirectory;
            while (dir is not null && !File.Exists(Path.Combine(dir, "inference", "ReelBolt.sln")))
                dir = Path.GetDirectoryName(dir);
            if (dir is null) return null;
            string configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
            return Path.Combine(dir, "inference", "src", "ReelBolt.Engine.Host", "bin", configuration, "net10.0", "reelbolt-engine.dll");
        }

        public static async Task<EngineProcess> StartAsync(string dll, string root, string font, string fontsDir, string ffmpeg, string ffprobe)
        {
            string scratch = CreatePrivateDirectory(Path.Combine(root, "scratch"));
            string outputs = CreatePrivateDirectory(Path.Combine(root, "outputs"));
            string? publishedExecutable = Environment.GetEnvironmentVariable(PublishedEngineVariable);
            ProcessStartInfo info = publishedExecutable is { Length: > 0 } ? new(publishedExecutable) : new(DotnetHost());
            info.RedirectStandardInput = true;
            info.RedirectStandardOutput = true;
            info.RedirectStandardError = true;
            if (publishedExecutable is not { Length: > 0 })
            {
                info.ArgumentList.Add(dll);
            }

            info.ArgumentList.Add("rpc");
            Process process = Process.Start(info)!;
            _ = process.StandardError.ReadToEndAsync();
            EngineProcess engine = new(process, scratch, outputs);
            try
            {
                await engine.CallAsync("initialize", new JsonObject
                {
                    ["hostName"] = "conformance",
                    ["scratchRoot"] = scratch,
                    ["outputRoot"] = outputs,
                    ["fontFile"] = font,
                    ["captionFontsDir"] = fontsDir,
                    ["threads"] = 2,
                    ["ffmpegPath"] = ffmpeg,
                    ["ffprobePath"] = ffprobe,
                }, CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                await engine.DisposeAsync().ConfigureAwait(false);
                throw;
            }

            return engine;
        }

        public async Task<JsonNode?> CallAsync(string method, JsonNode? parameters, CancellationToken cancellationToken)
        {
            int id = Interlocked.Increment(ref _nextId);
            await WriteAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = parameters }, cancellationToken).ConfigureAwait(false);
            while (true)
            {
                JsonObject message = await ReadAsync(cancellationToken).ConfigureAwait(false);
                if (message["method"] is JsonValue name)
                {
                    if (message["id"] is not null)
                    {
                        JsonObject reply = new() { ["jsonrpc"] = "2.0", ["id"] = message["id"]!.DeepClone() };
                        switch (name.GetValue<string>())
                        {
                            case "cache.fetch":
                                reply["result"] = new JsonObject { ["hit"] = false };
                                break;
                            case "text.screen":
                                reply["result"] = new JsonObject { ["action"] = "allow" };
                                break;
                            default:
                                reply["result"] = null;
                                break;
                        }

                        await WriteAsync(reply, cancellationToken).ConfigureAwait(false);
                    }

                    continue;
                }

                if (message["id"]?.GetValue<int>() != id) continue;
                if (message["error"] is JsonNode error) throw new InvalidOperationException($"{method} failed: {error.ToJsonString()}");
                return message["result"];
            }
        }

        private async Task WriteAsync(JsonObject message, CancellationToken cancellationToken)
        {
            byte[] body = Encoding.UTF8.GetBytes(message.ToJsonString());
            Stream input = _process.StandardInput.BaseStream;
            await input.WriteAsync(Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\n\r\n"), cancellationToken).ConfigureAwait(false);
            await input.WriteAsync(body, cancellationToken).ConfigureAwait(false);
            await input.FlushAsync(cancellationToken).ConfigureAwait(false);
        }

        private async Task<JsonObject> ReadAsync(CancellationToken cancellationToken)
        {
            Stream output = _process.StandardOutput.BaseStream;
            int length = 0;
            while (true)
            {
                StringBuilder line = new();
                while (true)
                {
                    byte[] one = new byte[1];
                    if (await output.ReadAsync(one, cancellationToken).ConfigureAwait(false) == 0) throw new EndOfStreamException();
                    if (one[0] == '\n') break;
                    if (one[0] != '\r') line.Append((char)one[0]);
                }

                if (line.Length == 0) break;
                string text = line.ToString();
                if (text.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) length = int.Parse(text[15..].Trim());
            }

            byte[] body = new byte[length];
            int read = 0;
            while (read < length)
            {
                int n = await output.ReadAsync(body.AsMemory(read), cancellationToken).ConfigureAwait(false);
                if (n == 0) throw new EndOfStreamException();
                read += n;
            }

            return JsonNode.Parse(body)!.AsObject();
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await CallAsync("shutdown", null, new CancellationTokenSource(TimeSpan.FromSeconds(20)).Token).ConfigureAwait(false);
                await _process.WaitForExitAsync(new CancellationTokenSource(TimeSpan.FromSeconds(20)).Token).ConfigureAwait(false);
            }
            catch (Exception) when (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
            }
            catch (Exception)
            {
            }
            finally
            {
                _process.Dispose();
            }
        }
    }
}
