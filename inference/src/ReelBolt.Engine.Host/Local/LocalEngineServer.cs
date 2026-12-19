using System.Net;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ReelBolt.Engine.Local;
using ReelBolt.Engine.Local.Bridge;

namespace ReelBolt.Engine.Host.Local;

/// <summary>The line a client reads to find the running engine.</summary>
public sealed record EngineHandshake(string Url, string Token, int Pid);

/// <summary>Overrides for the folder watcher and indexer: the clock, the quiet period, and signals raised after each rescan and after every indexer pass, including a pass that found nothing to do; for the editor event stream: its keep-alive clock and a signal carrying the number of open streams after each change; and a signal carrying the number of timelines each trash purge removed.</summary>
public sealed record WatchOptions(IClock? Clock = null, TimeSpan? Debounce = null, Action? Rescanned = null, Action? Idle = null, IClock? StreamClock = null, Action<int>? StreamsOpen = null, Action<int>? Purged = null)
{
    internal bool SkipUiGate { get; init; }
}

/// <summary>A loopback-only, token-guarded HTTP server over a <see cref="LocalStore"/>.</summary>
public sealed class LocalEngineServer : IAsyncDisposable
{
    public const string OpenApiPath = "/api/public/v1/openapi.json";
    public const int MaxBodyBytes = 1024 * 1024;

    public static readonly JsonSerializerOptions HandshakeJson = new(JsonSerializerDefaults.Web);

    private readonly WebApplication _app;
    private readonly string _handshakePath;

    private readonly CancellationTokenSource _background;
    private readonly IReadOnlyList<Task> _tasks;
    private readonly LocalRenderWorker _renderWorker;

    private LocalEngineServer(WebApplication app, EngineHandshake handshake, string handshakePath, CancellationTokenSource background, IReadOnlyList<Task> tasks, LocalRenderWorker renderWorker)
    {
        _background = background;
        _tasks = tasks;
        _app = app;
        Handshake = handshake;
        _handshakePath = handshakePath;
        _renderWorker = renderWorker;
    }

    public EngineHandshake Handshake { get; }

    /// <summary>The value of the <c>reelbolt_engine_token</c> cookie the editor needs, or null when the server was started without a UI directory.</summary>
    public string? UiCookieValue { get; private init; }

    public static async Task<LocalEngineServer> StartAsync(
        string root, int port, IFootageProbe probe, CancellationToken cancellationToken, TextWriter? errors = null,
        IFootagePasses? passes = null, WatchOptions? watch = null, string? uiDirectory = null,
        UiBootstrapOptions? bootstrap = null, LocalRenderOptions? renderOptions = null, TranscriptionSettings? transcription = null, bool transcriptionKeyUnavailable = false,
        AiConfig? ai = null, IAiOperations? aiOperations = null, TimeSpan? aiPollInterval = null, IPictureConverter? pictureConverter = null, bool screeningEnabled = false)
    {
        var store = new LocalStore(root);
        var stateDirectory = Path.Combine(store.Root, LocalStore.StateDirectoryName);
        if (uiDirectory is not null)
        {
            StaticEditor.RefuseOverlap(uiDirectory, store.Root, stateDirectory);
        }

        var editor = uiDirectory is null ? null : StaticEditor.Create(uiDirectory, stateDirectory);
        var scanner = new ProjectScanner(store, probe);
        var errorOutput = errors ?? Console.Error;
        var scanned = await scanner.ScanRootAsync(
            cancellationToken,
            (project, code) => errorOutput.WriteLine($"scan failed: project={project} code={code}")).ConfigureAwait(false);
        foreach (var result in scanned)
        {
            foreach (var skipped in result.Refused)
            {
                errorOutput.WriteLine($"scan skipped: project={result.Project.Name} path={skipped.RelPath} code={skipped.Code}");
            }
        }

        var token = Base64Url(RandomNumberGenerator.GetBytes(32));
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        if (bootstrap?.LogSink is { } sink)
        {
            builder.Logging.AddProvider(sink);
            builder.Logging.SetMinimumLevel(LogLevel.Trace);
            builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Trace);
        }

        builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.None);

        builder.WebHost.ConfigureKestrel(options =>
        {
            options.AddServerHeader = false;
            options.AllowHostHeaderOverride = true;
            options.Limits.MaxRequestBodySize = MaxBodyBytes;
            options.Listen(IPAddress.Loopback, port);
        });
        var timelines = new TimelineStore(store);
        var renderJobs = new RenderJobStore(store);
        var localRender = renderOptions ?? new LocalRenderOptions();
        var renderer = new LocalTimelineRender(store, timelines, localRender);
        var derivativeWork = Path.Combine(stateDirectory, "derivative-work");
        var derivatives = new DerivativeScheduler(
            store,
            new DerivativeLibrary(Path.Combine(stateDirectory, "derivatives")),
            localRender.DerivativeProducer ?? new MediaDerivativeProducer(new FootageToolPaths(localRender.Editing.FfmpegPath, localRender.Editing.FfprobePath), derivativeWork),
            derivativeWork);
        var renderWorker = new LocalRenderWorker(renderJobs, renderer);
        renderJobs.FailStaleRunning(RenderJobStore.InterruptedCode, RenderJobStore.InterruptedMessage, DateTimeOffset.UtcNow);
        builder.Services.AddSingleton(store);
        builder.Services.AddSingleton(scanner);
        builder.Services.AddSingleton(timelines);
        builder.Services.AddSingleton(renderJobs);
        builder.Services.AddSingleton(renderer);
        builder.Services.AddSingleton(renderWorker);
        builder.Services.AddSingleton(new EditorPreferencesStore(store));
        builder.Services.AddSingleton(new DerivativeRequestStore(store));
        builder.Services.AddSingleton(derivatives);
        builder.Services.AddSingleton(provider => provider.GetRequiredService<DerivativeScheduler>().Library);
        builder.Services.AddSingleton(new WorkflowStreams(watch?.StreamClock ?? new SystemClock(), watch?.StreamsOpen));
        builder.Services.AddSingleton(provider => new ChangeSetStore(store, provider.GetRequiredService<TimelineStore>()));
        builder.Services.AddSingleton<IChangeSetStore>(provider => provider.GetRequiredService<ChangeSetStore>());
        Func<string, string> versionOf = passes is null ? (_ => "none") : passes.VersionOf;
        var transcriptionAccess = new TranscriptionAccess(transcription, new TranscriptionConsentStore(store), transcriptionKeyUnavailable || ai?.TranscriptionKeyUnavailable == true, ai?.TranscriptionProblem);
        var indexer = passes is null ? null : new FootageIndexer(store, passes, null, line => errorOutput.WriteLine(line), watch?.Idle, transcriptionAccess);
        builder.Services.AddSingleton(transcriptionAccess);
        var aiConfig = ai ?? AiConfig.Empty;
        var aiAccess = new AiAccess(aiConfig, new AiConsentStore(store));
        var aiSet = aiOperations is null ? new AiOperationSet(aiConfig) : null;
        builder.Services.AddSingleton(new AiServices(aiAccess, aiOperations ?? aiSet!, new AiJobs(store, scanner, watch?.Clock, aiPollInterval),
            pictureConverter ?? new FfmpegPictureConverter(localRender.Editing.FfmpegPath, Path.Combine(stateDirectory, "ai-work"), new ReelBolt.Shared.Moderation.SystemProcessRunner())));
        builder.Services.AddSingleton(new AnalysisServices(
            new AnalysisReader(store, versionOf) { IndexerRuns = indexer is not null, IsRequested = id => indexer?.IsRequested(id) == true, TranscriptionConfigured = transcription is not null, ScreeningEnabled = screeningEnabled },
            new FootageViews(store, versionOf),
            indexer,
            transcriptionAccess));
        builder.Services.Configure<JsonOptions>(options =>
        {
            options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
            options.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
        });

        var app = builder.Build();
        app.UseMiddleware<LoopbackHostMiddleware>();
        var credential = editor is null ? null : new UiCredential(token);
        var codes = credential is null ? null : new UiBootstrap(bootstrap?.Clock ?? new SystemClock(), UiBootstrap.ClampTtl(bootstrap?.Ttl));
        app.Use((context, following) => new UiBootstrapMiddleware(following, codes, credential).InvokeAsync(context));
        if (editor is not null && credential is not null && watch?.SkipUiGate != true)
        {
            app.UseMiddleware<UiGateMiddleware>(credential, editor);
        }

        app.UseMiddleware<TokenAuthMiddleware>(token);
        if (codes is not null)
        {
            UiBootstrapRoutes.Map(app, codes);
        }

        PublicApiRoutes.Map(app, token);
        if (editor is not null)
        {
            TimelineRoutes.MapEditor(app);
            MediaRoutes.Map(app, credential!);
            LocalCapabilities.Map(app, transcriptionAccess, aiAccess);
        }

        await app.StartAsync(cancellationToken).ConfigureAwait(false);
        renderWorker.Start();
        derivatives.Start();
        foreach (var executionId in renderJobs.Queued())
        {
            renderWorker.Enqueue(executionId);
        }

        var background = new CancellationTokenSource();
        var tasks = new List<Task>();
        var purger = new TimelineTrashPurger(app.Services.GetRequiredService<TimelineStore>(), watch?.Clock ?? new SystemClock(), watch?.Purged, line => errorOutput.WriteLine(line));
        tasks.Add(purger.RunAsync(background.Token));
        if (indexer is not null)
        {
            var clock = watch?.Clock ?? new SystemClock();
            var source = new FolderChangeSource(store.Root, clock);
            tasks.Add(indexer.RunAsync(background.Token));
            tasks.Add(new FootageWatcher(store.Root, source, scanner, indexer, clock, watch?.Debounce, line => errorOutput.WriteLine(line), watch?.Rescanned).RunAsync(background.Token));
            indexer.Wake();
            background.Token.Register(source.Dispose);
        }

        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        var url = $"http://127.0.0.1:{new Uri(address).Port}";
        var handshake = new EngineHandshake(url, token, Environment.ProcessId);
        var handshakePath = Path.Combine(store.Root, LocalStore.StateDirectoryName, "engine.json");
        WritePrivateFile(handshakePath, JsonSerializer.Serialize(handshake, HandshakeJson));
        return new LocalEngineServer(app, handshake, handshakePath, background, tasks, renderWorker) { UiCookieValue = credential?.Value };
    }

    public async ValueTask DisposeAsync()
    {
        _background.Cancel();
        try
        {
            await Task.WhenAll(_tasks).WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
        }

        var ai = _app.Services.GetRequiredService<AiServices>();
        await ai.Jobs.DisposeAsync().ConfigureAwait(false);
        (ai.Operations as IDisposable)?.Dispose();
        await _app.Services.GetRequiredService<DerivativeScheduler>().DisposeAsync().ConfigureAwait(false);
        await _renderWorker.DisposeAsync().ConfigureAwait(false);
        _background.Dispose();
        await _app.StopAsync().ConfigureAwait(false);
        await _app.DisposeAsync().ConfigureAwait(false);
        try
        {
            File.Delete(_handshakePath);
        }
        catch (IOException)
        {
        }
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static void WritePrivateFile(string path, string content)
    {
        File.Delete(path);
        using var stream = OperatingSystem.IsWindows() ? CreateRestrictedStream(path) : CreateUnixStream(path);
        stream.Write(Encoding.UTF8.GetBytes(content));
    }

    [UnsupportedOSPlatform("windows")]
    private static FileStream CreateUnixStream(string path) =>
        new(path, new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
        });

    [SupportedOSPlatform("windows")]
    private static FileStream CreateRestrictedStream(string path)
    {
        var security = new System.Security.AccessControl.FileSecurity();
        security.SetAccessRuleProtection(true, false);
        security.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
            System.Security.Principal.WindowsIdentity.GetCurrent().User!,
            System.Security.AccessControl.FileSystemRights.FullControl,
            System.Security.AccessControl.AccessControlType.Allow));
        return System.IO.FileSystemAclExtensions.Create(
            new FileInfo(path),
            FileMode.CreateNew,
            System.Security.AccessControl.FileSystemRights.FullControl,
            FileShare.None,
            4096,
            FileOptions.None,
            security);
    }
}

internal sealed class LoopbackHostMiddleware(RequestDelegate next)
{
    public Task InvokeAsync(HttpContext context)
    {
        var host = context.Request.Host;
        var rawTarget = context.Features.Get<IHttpRequestFeature>()?.RawTarget;
        var allowed = context.Request.Headers.Host.Count <= 1
            && !(rawTarget is { Length: > 0 } && rawTarget[0] != '/')
            && host.Port == context.Connection.LocalPort
            && (host.Host == "127.0.0.1" || string.Equals(host.Host, "localhost", StringComparison.OrdinalIgnoreCase));
        return allowed
            ? next(context)
            : ApiResults.WriteAsync(context, StatusCodes.Status421MisdirectedRequest, "misdirected_request", "The Host header does not name this loopback listener.");
    }
}

internal sealed class TokenAuthMiddleware(RequestDelegate next, string token)
{
    private readonly byte[] _expected = Encoding.UTF8.GetBytes(token);

    public Task InvokeAsync(HttpContext context)
    {
        if (context.Items.ContainsKey(UiGateMiddleware.AuthenticatedItem))
        {
            return next(context);
        }

        if (HttpMethods.IsGet(context.Request.Method) && context.Request.Path.Equals(LocalEngineServer.OpenApiPath, StringComparison.Ordinal))
        {
            return next(context);
        }

        var presented = Presented(context.Request);
        if (presented is not null && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(presented), _expected))
        {
            return next(context);
        }

        return ApiResults.WriteAsync(context, StatusCodes.Status401Unauthorized, "unauthorized", "A valid engine token is required.");
    }

    private static string? Presented(HttpRequest request)
    {
        var header = request.Headers.Authorization.ToString();
        const string scheme = "Bearer ";
        return header.StartsWith(scheme, StringComparison.OrdinalIgnoreCase) ? header[scheme.Length..].Trim() : null;
    }
}
