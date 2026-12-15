using System.Collections.Concurrent;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ReelBolt.Engine.Local.Tests;

internal sealed record ProviderRequest(string? Authorization, string? Model, long AudioBytes);

internal sealed class FakeTranscriptionProvider : IAsyncDisposable
{
    public const string OneWordSpeech =
        "{\"text\":\"hello world\",\"language\":\"en\",\"segments\":[{\"text\":\"hello world\",\"start\":0.5,\"end\":2.0}],"
        + "\"words\":[{\"word\":\"hello\",\"start\":1.0,\"end\":1.4,\"probability\":0.9},{\"word\":\"world\",\"start\":1.5,\"end\":2.0}]}";

    private readonly WebApplication _app;
    private readonly ConcurrentQueue<ProviderRequest> _requests = [];

    private FakeTranscriptionProvider(WebApplication app, string endpoint)
    {
        _app = app;
        Endpoint = endpoint;
    }

    public string Endpoint { get; }

    public IReadOnlyCollection<ProviderRequest> Requests => _requests;

    public static async Task<FakeTranscriptionProvider> StartAsync(Func<int, (int Status, string Body)>? responder = null)
    {
        var respond = responder ?? (_ => (200, OneWordSpeech));
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        var app = builder.Build();
        var holder = new FakeTranscriptionProvider[1];
        app.MapPost("/v1/audio/transcriptions", async (HttpContext context) =>
        {
            var form = await context.Request.ReadFormAsync();
            var received = new ProviderRequest(context.Request.Headers.Authorization.ToString(), form["model"].ToString(), form.Files.Sum(f => f.Length));
            holder[0]._requests.Enqueue(received);
            var (status, body) = respond(holder[0]._requests.Count);
            if (status == 307)
            {
                context.Response.Headers.Location = body;
                return Results.StatusCode(status);
            }

            return Results.Content(body, "application/json", statusCode: status);
        });
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        var provider = new FakeTranscriptionProvider(app, $"http://127.0.0.1:{new Uri(address).Port}/v1");
        holder[0] = provider;
        return provider;
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}
