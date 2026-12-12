using System.Diagnostics;
using System.Text.Json.Nodes;
using ReelBolt.Engine.Host.Local;
using ReelBolt.WorkflowEngine.Services.Video;

namespace ReelBolt.Engine.Host.Rpc;

internal static class DoctorCommand
{
    private const int MaxToolOutputChars = 1024 * 1024;
    private static readonly TimeSpan DefaultToolTimeout = TimeSpan.FromSeconds(15);

    public static async Task<int> RunAsync(string[] args, TextWriter output, CancellationToken stop, TimeSpan? toolTimeout = null)
    {
        var timeoutValue = toolTimeout ?? DefaultToolTimeout;
        var ffmpegPath = ResolveTool("ffmpeg", OptionValue(args, "--ffmpeg"));
        var ffprobePath = ResolveTool("ffprobe", OptionValue(args, "--ffprobe"));

        var ffmpeg = await DescribeAsync(ffmpegPath, timeoutValue, stop).ConfigureAwait(false);
        var ffprobe = await DescribeAsync(ffprobePath, timeoutValue, stop).ConfigureAwait(false);
        var filters = ffmpeg["found"]!.GetValue<bool>() ? await ListFiltersAsync(ffmpegPath!, timeoutValue, stop).ConfigureAwait(false) : [];

        var report = new JsonObject
        {
            ["engineVersion"] = EngineVersion.Current,
            ["protocolVersion"] = EngineProtocol.Version,
            ["rendererVersion"] = EngineProtocol.RendererVersion,
            ["ffmpeg"] = ffmpeg,
            ["ffprobe"] = ffprobe,
            ["filters"] = new JsonObject
            {
                ["zscale"] = filters.Contains("zscale"),
                ["tonemap"] = filters.Contains("tonemap"),
            },
        };
        await output.WriteLineAsync(report.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true })).ConfigureAwait(false);
        return ffmpeg["found"]!.GetValue<bool>() ? 0 : 1;
    }

    private static string? OptionValue(string[] args, string name)
    {
        var index = Array.IndexOf(args, name);
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }

    private static string? ResolveTool(string name, string? explicitPath)
    {
        if (explicitPath is not null)
        {
            return File.Exists(explicitPath) ? Path.GetFullPath(explicitPath) : null;
        }

        var fileName = OperatingSystem.IsWindows() ? name + ".exe" : name;
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(directory, fileName);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    private static async Task<JsonObject> DescribeAsync(string? path, TimeSpan timeout, CancellationToken stop)
    {
        if (path is null)
        {
            return new JsonObject { ["found"] = false, ["path"] = null, ["version"] = null };
        }

        var text = await RunToolAsync(path, ["-hide_banner", "-version"], timeout, stop).ConfigureAwait(false);
        var version = text?.Split('\n', 2)[0].Trim();
        return new JsonObject { ["found"] = text is not null, ["path"] = path, ["version"] = version };
    }

    private static async Task<HashSet<string>> ListFiltersAsync(string ffmpegPath, TimeSpan timeout, CancellationToken stop)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        var text = await RunToolAsync(ffmpegPath, ["-hide_banner", "-filters"], timeout, stop).ConfigureAwait(false);
        foreach (var line in (text ?? string.Empty).Split('\n'))
        {
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2 && parts[0].Length == 3)
            {
                names.Add(parts[1]);
            }
        }

        return names;
    }

    private static async Task<string?> RunToolAsync(string path, string[] arguments, TimeSpan timeout, CancellationToken stop)
    {
        var info = new ProcessStartInfo(path) { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true };
        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
        limit.CancelAfter(timeout);
        Process? process = null;
        ProcessTreeJob? tree = null;
        CancellationTokenRegistration killOnLimit = default;
        try
        {
            process = Process.Start(info);
            if (process is null)
            {
                return null;
            }

            var started = process;
            tree = ProcessTreeJob.TryAttach(started, out var fallbackReason);
            if (fallbackReason is not null)
            {
                await Console.Error.WriteLineAsync($"doctor: tree-kill=fallback for {path}: {fallbackReason}").ConfigureAwait(false);
            }

            killOnLimit = limit.Token.Register(() => KillTree(started, tree));
            process.StandardInput.Close();
            var errors = ReadCappedAsync(process.StandardError, limit.Token);
            var text = await ReadCappedAsync(process.StandardOutput, limit.Token).ConfigureAwait(false);
            await errors.ConfigureAwait(false);
            limit.Token.ThrowIfCancellationRequested();
            await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
            limit.Token.ThrowIfCancellationRequested();
            return process.ExitCode == 0 ? text : null;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or OperationCanceledException or IOException or InvalidDataException)
        {
            KillTree(process, tree);
            return null;
        }
        finally
        {
            await killOnLimit.DisposeAsync().ConfigureAwait(false);
            tree?.Dispose();
            process?.Dispose();
        }
    }

    private static async Task<string> ReadCappedAsync(StreamReader reader, CancellationToken cancellationToken)
    {
        var text = new System.Text.StringBuilder();
        var buffer = new char[4096];
        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false)) > 0)
        {
            text.Append(buffer, 0, read);
            if (text.Length > MaxToolOutputChars)
            {
                throw new InvalidDataException("tool output exceeds the size limit");
            }
        }

        return text.ToString();
    }

    private static void KillTree(Process? process, ProcessTreeJob? tree)
    {
        tree?.Terminate();
        try
        {
            if (process is { HasExited: false })
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
        }
    }
}
