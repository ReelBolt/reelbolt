using System.Text.Json;
using ReelBolt.Engine.Local;
using ReelBolt.Engine.Local.Bridge;

namespace ReelBolt.Engine.Host.Local;

/// <summary><c>reelbolt-engine serve --root &lt;dir&gt; [--port 0] [--ui &lt;dir&gt;]</c>.</summary>
public static class ServeCommand
{
    public static async Task<int> RunAsync(string[] args, TextWriter output, CancellationToken stop)
    {
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "ReelBolt");
        var port = 0;
        string? ui = null;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--root" when i + 1 < args.Length:
                    root = args[++i];
                    break;
                case "--port" when i + 1 < args.Length && int.TryParse(args[i + 1], out var parsed) && parsed is >= 0 and <= 65535:
                    port = parsed;
                    i++;
                    break;
                case "--ui" when i + 1 < args.Length:
                    ui = args[++i];
                    break;
                default:
                    Console.Error.WriteLine("usage: reelbolt-engine serve [--root <dir>] [--port <0-65535>] [--ui <dir>]");
                    return 2;
            }
        }

        if (ui is not null && !Directory.Exists(ui))
        {
            Console.Error.WriteLine("serve: the --ui directory does not exist");
            return 2;
        }

        FootageToolPaths packaged;
        try
        {
            var tools = PackagedTools.ForThisProcess();
            packaged = new FootageToolPaths(tools.Bundled("ffmpeg"), tools.Bundled("ffprobe"));
        }
        catch (PackagedToolMissingException ex)
        {
            Console.Error.WriteLine($"serve: {ex.Code}: {ex.Message}");
            return 2;
        }

        TranscriptionSettings? transcription;
        AiConfig? ai = null;
        var keyUnavailable = Environment.GetEnvironmentVariable(TranscriptionSettings.KeyUnavailableVariable) == "1";
        try
        {
            string? stdinKey = null;
            if (Environment.GetEnvironmentVariable(AiConfig.StdinVariable) == "1")
            {
                try
                {
                    var line = await TranscriptionKeyInput.ReadFirstLineAsync(Console.OpenStandardInput(), TimeSpan.FromSeconds(10), stop, AiConfig.MaxChars).ConfigureAwait(false);
                    ai = line is null ? AiConfig.Unreadable("No AI configuration arrived on stdin.") : AiConfig.ParseLenient(line);
                }
                catch (TranscriptionSettingsException ex)
                {
                    ai = AiConfig.Unreadable(ex.Message);
                }
            }
            else if (Environment.GetEnvironmentVariable(TranscriptionSettings.KeyStdinVariable) == "1")
            {
                stdinKey = await TranscriptionKeyInput.ReadFirstLineAsync(Console.OpenStandardInput(), TimeSpan.FromSeconds(10), stop).ConfigureAwait(false)
                    ?? throw new TranscriptionSettingsException("transcription_key_stdin_missing", "No transcription key arrived on stdin.");
            }

            if (ai?.DegradedSummary() is { } degraded)
            {
                Console.Error.WriteLine($"serve: AI is degraded, serving without it: {degraded}");
            }

            var hasKey = stdinKey is not null || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(TranscriptionSettings.ApiKeyVariable));
            if (keyUnavailable && hasKey)
            {
                throw new TranscriptionSettingsException("transcription_config_conflict", "A transcription key was given and also reported unreadable.");
            }

            transcription = ai is not null
                ? ai.Transcription
                : keyUnavailable
                ? null
                : TranscriptionSettings.FromEnvironment(name =>
                    name == TranscriptionSettings.ApiKeyVariable && stdinKey is not null ? stdinKey : Environment.GetEnvironmentVariable(name));
        }
        catch (TranscriptionSettingsException ex)
        {
            Console.Error.WriteLine($"serve: {ex.Code}: {ex.Message}");
            return 2;
        }
        catch (AiConfigException ex)
        {
            Console.Error.WriteLine($"serve: {ex.Code}: {ex.Message}");
            return 2;
        }

        Environment.SetEnvironmentVariable(TranscriptionSettings.ApiKeyVariable, null);

        var render = new LocalRenderOptions();
        render.Editing.FfmpegPath = packaged.Ffmpeg ?? render.Editing.FfmpegPath;
        render.Editing.FfprobePath = packaged.Ffprobe ?? render.Editing.FfprobePath;

        var screeningEnabled = ReelBolt.Shared.Analysis.ScreeningOptions.EnabledInEnvironment();
        Directory.CreateDirectory(root);
        LocalEngineServer server;
        try
        {
            server = await LocalEngineServer.StartAsync(root, port, new MediaAnalysisFootageProbe(packaged), stop, null, new MediaAnalysisFootagePasses(packaged, Path.Combine(root, ".reelbolt", "scratch"), transcription: transcription, screeningEnabled: screeningEnabled), null, ui, renderOptions: render, transcription: transcription, transcriptionKeyUnavailable: keyUnavailable, ai: ai, screeningEnabled: screeningEnabled).ConfigureAwait(false);
        }
        catch (UiDirectoryOverlapsEngineException ex)
        {
            Console.Error.WriteLine($"serve: {ex.Code}: {ex.Message}");
            return 2;
        }

        await using var _ = server.ConfigureAwait(false);
        await output.WriteLineAsync(JsonSerializer.Serialize(server.Handshake, LocalEngineServer.HandshakeJson)).ConfigureAwait(false);
        await output.FlushAsync(stop).ConfigureAwait(false);
        try
        {
            await Task.Delay(Timeout.Infinite, stop).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        return 0;
    }
}
