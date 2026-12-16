using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using ReelBolt.Engine.Host.Local;
using ReelBolt.Engine.Local;
using Xunit;

namespace ReelBolt.Engine.Local.Tests;

public sealed class AiStdinServeProcessTests
{
    private const string Fish = """{"kind":"fish-audio","endpoint":"https://api.fish.example/","model":null,"apiKey":"k"}""";

    [Theory]
    [InlineData("voice", """{"voice":{"mode":"key","provider":{"kind":"fish-audio","endpoint":"","model":null,"apiKey":"k"}}}""")]
    [InlineData("video-generation", """{"video":{"mode":"key","provider":{"kind":"minimax","endpoint":"https://api.minimax.example/","model":"","apiKey":"k"}}}""")]
    [InlineData("voice", """{"voice":{"mode":"key","provider":{"kind":"fish-audio","endpoint":"https://api.fish.example/","model":null,"apiKey":""}}}""")]
    [InlineData("voice", """{"voice":{"mode":"key","provider":null,"capUsd":null,"keyUnavailable":true}}""")]
    [InlineData("voice", """{"voice":{"mode":"off","mode":"key"}}""")]
    [InlineData("voice", """{"voice":{"mode":"key","capUsd":1000.01,"provider":""" + Fish + "}}")]
    [InlineData("video-generation", """{"video":{"mode":"key","provider":{"kind":"sora","endpoint":"https://x.example/","model":"m","apiKey":"k"}}}""")]
    public async Task A_bad_ai_stdin_document_keeps_the_real_serve_process_running_with_that_capability_unavailable(string feature, string document)
    {
        var root = Path.Combine(Path.GetTempPath(), "reelbolt-ai-stdin-" + Guid.NewGuid().ToString("N"));
        var ui = root + "-ui";
        Directory.CreateDirectory(ui);
        await File.WriteAllTextAsync(Path.Combine(ui, "index.html"), "<html></html>");
        var errors = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var process = StartServe(root, ui, errors);
        try
        {
            await process.StandardInput.WriteLineAsync(document);
            await process.StandardInput.FlushAsync();

            var line = await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(60));
            line.Should().NotBeNull("serve must not exit on a bad AI document");
            var handshake = JsonSerializer.Deserialize<EngineHandshake>(line!, LocalEngineServer.HandshakeJson)!;
            using var client = new HttpClient { BaseAddress = new Uri(handshake.Url) };
            using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/local/capabilities");
            request.Headers.Add("Cookie", $"{UiCredential.CookieName}={new UiCredential(handshake.Token).Value}");
            using var response = await client.SendAsync(request);
            var features = JsonNode.Parse(await response.Content.ReadAsStringAsync())!["features"]!;

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            process.HasExited.Should().BeFalse();
            features[feature]!["available"]!.GetValue<bool>().Should().BeFalse();
            features[feature]!["reason"]!.GetValue<string>().Should().NotBeNullOrWhiteSpace();
            SpinWait.SpinUntil(() => errors.Any(), TimeSpan.FromSeconds(5));
            errors.Should().ContainSingle(line => line.StartsWith("serve: AI is degraded")).Which.Should().NotContain("\"k\"");
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }

            await process.WaitForExitAsync();
            SqliteConnection.ClearAllPools();
            TryDelete(root);
            TryDelete(ui);
        }
    }

    private static Process StartServe(string root, string ui, System.Collections.Concurrent.ConcurrentQueue<string> errors)
    {
        var info = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardInput = true, RedirectStandardError = true, UseShellExecute = false };
        info.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "reelbolt-engine.dll"));
        foreach (var arg in new[] { "serve", "--root", root, "--ui", ui, "--port", "0" })
        {
            info.ArgumentList.Add(arg);
        }

        info.Environment[AiConfig.StdinVariable] = "1";
        var process = Process.Start(info)!;
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null)
            {
                errors.Enqueue(e.Data);
            }
        };
        process.BeginErrorReadLine();
        return process;
    }

    private static void TryDelete(string path)
    {
        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}
