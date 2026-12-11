using System.Text;
using System.Text.Json.Nodes;
using ReelBolt.Engine.Local;

namespace ReelBolt.Engine.Host.Local;

/// <summary>Operations of the public API that the local engine serves; names match the hosted verbs.</summary>
public static class ServedOperations
{
    public static readonly IReadOnlyList<(string OperationId, string Method, string Path)> All =
    [
        ("projects.list", "GET", "/api/public/v1/projects"),
        ("projects.get", "GET", "/api/public/v1/projects/{projectId}"),
        ("projects.create", "POST", "/api/public/v1/projects"),
        ("files.list", "GET", "/api/public/v1/projects/{projectId}/files"),
        ("files.get", "GET", "/api/public/v1/projects/{projectId}/files/{fileId}"),
        ("files.content", "GET", "/api/public/v1/projects/{projectId}/files/{fileId}/content"),
        ("media.analysis.get", "GET", "/api/public/v1/projects/{projectId}/media/{mediaRef}/analysis/{kind}"),
        ("media.beats", "GET", "/api/public/v1/projects/{projectId}/media/{mediaRef}/beats"),
        ("media.events.list", "GET", "/api/public/v1/projects/{projectId}/media/video-events"),
        ("media.events.window", "POST", "/api/public/v1/projects/{projectId}/media/video-events/window"),
        ("timelines.create", "POST", "/api/public/v1/projects/{projectId}/timelines"),
        ("timelines.get", "GET", "/api/public/v1/projects/{projectId}/timelines/{timelineId}"),
        ("timelines.update", "PATCH", "/api/public/v1/projects/{projectId}/timelines/{timelineId}"),
        ("timelines.ops.apply", "POST", "/api/public/v1/projects/{projectId}/timelines/{timelineId}/ops"),
        ("timelines.check", "POST", "/api/public/v1/projects/{projectId}/timelines/{timelineId}/check"),
        ("timelines.items.get", "GET", "/api/public/v1/projects/{projectId}/timelines/{timelineId}/items/{itemId}"),
        ("timelines.changes.list", "GET", "/api/public/v1/projects/{projectId}/timelines/{timelineId}/changes"),
        ("timelines.changes.apply", "POST", "/api/public/v1/projects/{projectId}/timelines/{timelineId}/changes/apply"),
        ("timelines.changes.reject", "POST", "/api/public/v1/projects/{projectId}/timelines/{timelineId}/changes/reject"),
        ("timelines.render", "POST", "/api/public/v1/projects/{projectId}/timelines/{timelineId}/render"),
        ("timelines.renders.get", "GET", "/api/public/v1/projects/{projectId}/timelines/{timelineId}/renders/{executionId}"),
        ("timelines.renders.outputLink.create", "POST", "/api/public/v1/projects/{projectId}/timelines/{timelineId}/renders/{executionId}/output/link"),
    ];
}

internal sealed record ProjectView(string Id, string Name, string? Description, DateTime CreatedAt, DateTime UpdatedAt);

internal sealed record FileView(string Id, string Name, string Path, string MimeType, long SizeBytes, DateTime CreatedAt, string Status);

internal sealed record CreateProjectRequest(string? Name, string? Description);

internal sealed record Page<T>(IReadOnlyList<T> Data, string? NextCursor);

internal static class PublicApiRoutes
{
    private const int MaxNameLength = 200;
    private const int DefaultLimit = 50;
    private const int MaxLimit = 200;
    private static readonly char[] ForbiddenNameChars = ['/', '\\', ':', '<', '>', '|', '?', '*', '"'];

    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    public static void Map(WebApplication app, string token)
    {
        app.MapGet(LocalEngineServer.OpenApiPath, (HttpContext context) =>
        {
            if (EngineVersion.Respond(token, context.Request.Headers[EngineVersion.ChallengeHeaderName]) is { } proof)
            {
                context.Response.Headers[EngineVersion.HeaderName] = proof;
            }

            context.Response.Headers[EngineVersion.VersionHeaderName] = EngineVersion.Current;
            return Results.Json(OpenApiDocument());
        });
        app.MapGet("/api/public/v1/projects", ListProjects);
        app.MapGet("/api/public/v1/projects/{projectId:guid}", GetProject);
        app.MapPost("/api/public/v1/projects", CreateProject);
        app.MapGet("/api/public/v1/projects/{projectId:guid}/files", ListFiles);
        app.MapGet("/api/public/v1/projects/{projectId:guid}/files/{fileId:guid}", GetFile);
        app.MapGet("/api/public/v1/projects/{projectId:guid}/files/{fileId:guid}/content", GetContent);
        app.MapPost("/api/public/v1/projects/{projectId:guid}/files/import", NotAvailable);
        AnalysisRoutes.Map(app);
        TimelineRoutes.Map(app);
        app.Map("/api/public/v1/{**rest}", NotAvailable);
    }

    private static IResult NotAvailable() =>
        ApiResults.Error(StatusCodes.Status404NotFound, ApiResults.NotAvailableLocally, "This operation is not available on the local engine.");

    private static IResult ListProjects(LocalStore store, int? limit, string? cursor) =>
        Results.Json(Paginate(store.ListProjects().OrderBy(p => p.Name, StringComparer.Ordinal).ToList(), p => p.Name, ToView, limit, cursor));

    private static IResult GetProject(LocalStore store, Guid projectId) =>
        FindProject(store, projectId) is { } project ? Results.Json(ToView(project)) : ProjectNotFound();

    private static IResult CreateProject(LocalStore store, CreateProjectRequest? body)
    {
        var name = body?.Name?.Trim();
        if (!IsValidName(name))
        {
            return ApiResults.Error(StatusCodes.Status400BadRequest, "invalid_request", "The project name is not valid.");
        }

        var folder = Path.Combine(store.Root, name!);
        if (Directory.Exists(folder) || File.Exists(folder))
        {
            return ApiResults.Error(StatusCodes.Status409Conflict, "conflict", "A folder with that name already exists.");
        }

        Directory.CreateDirectory(folder);
        if (!ProjectFolders.IsAcceptable(store.Root, folder))
        {
            Directory.Delete(folder);
            return ApiResults.Error(StatusCodes.Status400BadRequest, "invalid_request", "The project name is not valid.");
        }

        return Results.Json(ToView(store.UpsertProject(name!, folder)), statusCode: StatusCodes.Status201Created);
    }

    private static IResult ListFiles(LocalStore store, Guid projectId, int? limit, string? cursor, string? pathPrefix)
    {
        if (FindProject(store, projectId) is null)
        {
            return ProjectNotFound();
        }

        var files = store.ListFiles(projectId)
            .Where(f => string.IsNullOrEmpty(pathPrefix) || f.RelPath.StartsWith(pathPrefix, StringComparison.Ordinal))
            .OrderBy(f => f.RelPath, StringComparer.Ordinal)
            .ToList();
        return Results.Json(Paginate(files, f => f.RelPath, ToView, limit, cursor));
    }

    private static IResult GetFile(LocalStore store, Guid projectId, Guid fileId) =>
        FindProject(store, projectId) is null
            ? ProjectNotFound()
            : FindFile(store, projectId, fileId) is { } file ? Results.Json(ToView(file)) : FileNotFound();

    private static IResult GetContent(HttpContext context, LocalStore store, Guid projectId, Guid fileId)
    {
        context.Response.Headers.XContentTypeOptions = "nosniff";
        context.Response.Headers.ContentSecurityPolicy = MediaRoutes.PassiveContentSecurityPolicy;
        if (FindProject(store, projectId) is not { } project)
        {
            return ProjectNotFound();
        }

        if (FindFile(store, projectId, fileId) is not { } file)
        {
            return FileNotFound();
        }

        var opened = ProjectFileOpener.Open(store, project, file);
        if (opened.Stream is null)
        {
            return opened.Failure switch
            {
                OpenFailure.ProjectFolderRefused => ApiResults.Error(StatusCodes.Status404NotFound, "path_outside_project", "The project folder is outside the engine root."),
                OpenFailure.NotRegularFile => ApiResults.Error(StatusCodes.Status404NotFound, "not_regular_file", "The file is not a regular file."),
                _ => FileNotFound(),
            };
        }

        var served = MediaTypes.Serve(file.RelPath, opened.Stream);
        return new MediaFileResult(opened.Stream, served.ContentType, Path.GetFileName(file.RelPath), attachment: true);
    }

    private static ProjectRecord? FindProject(LocalStore store, Guid projectId) =>
        store.ListProjects().FirstOrDefault(p => p.Id == projectId);

    private static FileRecord? FindFile(LocalStore store, Guid projectId, Guid fileId) =>
        store.ListFiles(projectId).FirstOrDefault(f => f.Id == fileId);

    private static IResult ProjectNotFound() =>
        ApiResults.Error(StatusCodes.Status404NotFound, "not_found", "The project was not found.");

    private static IResult FileNotFound() =>
        ApiResults.Error(StatusCodes.Status404NotFound, "not_found", "The file was not found.");

    private static bool IsValidName(string? name) =>
        !string.IsNullOrEmpty(name)
        && name.Length <= MaxNameLength
        && !name.StartsWith('.')
        && !name.EndsWith('.')
        && !name.EndsWith(' ')
        && WindowsNames.IsPortablePart(name)
        && !ReservedDeviceNames.Contains(name.Split('.')[0].TrimEnd(' '))
        && name.All(c => !char.IsControl(c) && !ForbiddenNameChars.Contains(c));

    private static ProjectView ToView(ProjectRecord project) =>
        new(project.Id.ToString("D"), project.Name, null, project.CreatedAt.UtcDateTime, project.CreatedAt.UtcDateTime);

    private static FileView ToView(FileRecord file) =>
        new(file.Id.ToString("D"), Path.GetFileName(file.RelPath), file.RelPath, MimeFor(file.RelPath), file.Size, file.IndexedAt.UtcDateTime, "ready");

    private static string MimeFor(string relPath) => MediaTypes.For(relPath);

    private static Page<TView> Paginate<T, TView>(IReadOnlyList<T> ordered, Func<T, string> key, Func<T, TView> view, int? limit, string? cursor)
    {
        var take = Math.Clamp(limit ?? DefaultLimit, 1, MaxLimit);
        var after = DecodeCursor(cursor);
        var remaining = ordered.Where(item => after is null || string.CompareOrdinal(key(item), after) > 0).ToList();
        var page = remaining.Take(take).ToList();
        var next = remaining.Count > take ? EncodeCursor(key(page[^1])) : null;
        return new Page<TView>(page.Select(view).ToList(), next);
    }

    private static string EncodeCursor(string key) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(key)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string? DecodeCursor(string? cursor)
    {
        if (string.IsNullOrWhiteSpace(cursor))
        {
            return null;
        }

        var padded = cursor.Replace('-', '+').Replace('_', '/');
        padded += new string('=', (4 - padded.Length % 4) % 4);
        try
        {
            return Encoding.UTF8.GetString(Convert.FromBase64String(padded));
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static JsonObject OpenApiDocument()
    {
        var paths = new JsonObject();
        foreach (var (operationId, method, path) in ServedOperations.All)
        {
            var item = paths[path] as JsonObject ?? new JsonObject();
            item[method.ToLowerInvariant()] = new JsonObject
            {
                ["operationId"] = operationId,
                ["responses"] = new JsonObject { ["200"] = new JsonObject { ["description"] = "OK" } },
            };
            paths[path] = item;
        }

        return new JsonObject
        {
            ["openapi"] = "3.0.1",
            ["info"] = new JsonObject { ["title"] = "ReelBolt local engine", ["version"] = "1.0.0" },
            ["paths"] = paths,
            ["components"] = new JsonObject
            {
                ["securitySchemes"] = new JsonObject
                {
                    ["bearer"] = new JsonObject { ["type"] = "http", ["scheme"] = "bearer" },
                },
            },
            ["security"] = new JsonArray(new JsonObject { ["bearer"] = new JsonArray() }),
        };
    }
}

public static class PathGuard
{
    public static string? ResolveInside(string projectFolder, string relPath)
    {
        if (string.IsNullOrWhiteSpace(relPath) || Path.IsPathRooted(relPath)
            || relPath.Split('/', '\\').Any(segment => segment == ".."))
        {
            return null;
        }

        var real = ResolvedPath.TryOf(Path.Combine(projectFolder, relPath));
        return real is not null && ResolvedPath.IsInside(projectFolder, real) ? real : null;
    }

    public static FileStream? OpenRead(string projectFolder, string realPath)
    {
        if (!RegularFile.Is(realPath))
        {
            return null;
        }

        FileStream stream;
        try
        {
            stream = new FileStream(realPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        var opened = HandlePath.Of(stream.SafeFileHandle);
        if (opened is not null && ResolvedPath.IsInside(projectFolder, opened))
        {
            return stream;
        }

        if (opened is null
            && ResolvedPath.TryOf(realPath) is { } again
            && ResolvedPath.IsInside(projectFolder, again))
        {
            return stream;
        }

        stream.Dispose();
        return null;
    }

    public static bool IsInside(string root, string candidate) => ResolvedPath.IsInside(root, candidate);
}

internal static class HandlePath
{
    public static string? Of(Microsoft.Win32.SafeHandles.SafeFileHandle handle)
    {
        if (OperatingSystem.IsLinux())
        {
            return new FileInfo($"/proc/self/fd/{handle.DangerousGetHandle()}").LinkTarget;
        }

        return OperatingSystem.IsWindows() ? WindowsFinalPath(handle) : null;
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static string? WindowsFinalPath(Microsoft.Win32.SafeHandles.SafeFileHandle handle)
    {
        var buffer = new System.Text.StringBuilder(1024);
        var length = NativeMethods.GetFinalPathNameByHandle(handle, buffer, buffer.Capacity, 0);
        if (length == 0 || length >= buffer.Capacity)
        {
            return null;
        }

        var text = buffer.ToString();
        return text.StartsWith(@"\\?\", StringComparison.Ordinal) ? text[4..] : text;
    }

    private static class NativeMethods
    {
        [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
        public static extern int GetFinalPathNameByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle handle, System.Text.StringBuilder path, int pathLength, int flags);
    }
}
