using System.Globalization;
using System.Text.Json.Nodes;
using ReelBolt.Engine.Local;

namespace ReelBolt.Engine.Host.Local;

internal static class DerivativeRoutes
{
    private const string Base = "/projects/{projectId:guid}";
    private static readonly string[] ReadMethods = ["GET", "HEAD"];

    public static void Map(RouteGroupBuilder app)
    {
        app.MapGet(Base + "/media/{mediaRef}/derivatives", List);
        app.MapGet(Base + "/media/{mediaRef}/derivatives/state", State);
        app.MapGet(Base + "/media/{mediaRef}/filmstrip", Filmstrip);
        app.MapMethods(Base + "/media/derivatives/{derivativeId}/content", ReadMethods, Content);
        app.MapMethods(Base + "/media/derivatives/{derivativeId}/sheet/{sheet}/content", ReadMethods, Sheet);
    }

    private static IResult List(LocalStore store, DerivativeScheduler scheduler, Guid projectId, string mediaRef)
    {
        if (MediaRoutes.Source(store, projectId, mediaRef, out var file) is { } failure)
        {
            return failure;
        }

        return Results.Json(new JsonArray([.. scheduler.ReadyRows(file!).Select(row => RowJson(projectId, row))]));
    }

    private static IResult State(LocalStore store, DerivativeScheduler scheduler, Guid projectId, string mediaRef)
    {
        if (MediaRoutes.Source(store, projectId, mediaRef, out var file) is { } failure)
        {
            return failure;
        }

        var kinds = new JsonObject();
        foreach (var kind in ProducedDerivativeKinds.InOrder)
        {
            var state = scheduler.StateOf(file!, kind);
            kinds[kind] = new JsonObject
            {
                ["state"] = state.State,
                ["code"] = state.Code,
                ["message"] = state.Message,
                ["updatedAt"] = state.State == DerivativeStates.Idle ? null : state.UpdatedAt.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", CultureInfo.InvariantCulture),
            };
        }

        return Results.Json(new JsonObject { ["mediaRef"] = MediaRef.Of(file!.Id), ["kinds"] = kinds });
    }

    private static IResult Filmstrip(LocalStore store, DerivativeScheduler scheduler, Guid projectId, string mediaRef)
    {
        if (MediaRoutes.Source(store, projectId, mediaRef, out var file) is { } failure)
        {
            return failure;
        }

        var densities = scheduler.ReadyRows(file!)
            .Where(row => row.Kind == ProducedDerivativeKinds.Filmstrip && row.Sheets is { Count: > 0 })
            .OrderBy(row => row.DensitySec)
            .Select(row => DensityJson(projectId, row));
        return Results.Json(new JsonObject { ["filmstrip"] = new JsonObject { ["densities"] = new JsonArray([.. densities]) } });
    }

    private static IResult Content(LocalStore store, DerivativeScheduler scheduler, DerivativeLibrary library, Guid projectId, string derivativeId)
    {
        if (Find(store, scheduler, projectId, derivativeId, out var file, out var row) is { } failure)
        {
            return failure;
        }

        var name = row!.Kind == ProducedDerivativeKinds.Filmstrip ? row.Sheets![0].FileName : row.FileName;
        return Serve(library, file!, name, row.MimeType);
    }

    private static IResult Sheet(LocalStore store, DerivativeScheduler scheduler, DerivativeLibrary library, Guid projectId, string derivativeId, string sheet)
    {
        if (Find(store, scheduler, projectId, derivativeId, out var file, out var row) is { } failure)
        {
            return failure;
        }

        if (row!.Sheets is not { } sheets
            || !int.TryParse(sheet, NumberStyles.None, CultureInfo.InvariantCulture, out var index)
            || index >= sheets.Count)
        {
            return MediaRoutes.DerivativeNotFound();
        }

        return Serve(library, file!, sheets[index].FileName, row.MimeType);
    }

    private static IResult? Find(LocalStore store, DerivativeScheduler scheduler, Guid projectId, string derivativeId, out FileRecord? file, out DerivativeFileRow? row)
    {
        file = null;
        row = null;
        if (MediaRoutes.FindProject(store, projectId) is null)
        {
            return MediaRoutes.ProjectNotFound();
        }

        if (!DerivativeIds.TryParse(derivativeId, out var fileId, out _, out _))
        {
            return MediaRoutes.DerivativeNotFound();
        }

        file = store.ListFiles(projectId).FirstOrDefault(f => f.Id == fileId);
        row = file is null ? null : scheduler.ReadyRows(file).FirstOrDefault(r => r.Id == derivativeId);
        return row is null ? MediaRoutes.DerivativeNotFound() : null;
    }

    private static IResult Serve(DerivativeLibrary library, FileRecord file, string fileName, string mimeType)
    {
        if (library.PathOf(file.ProjectId, file.Id, fileName) is not { } path)
        {
            return MediaRoutes.DerivativeNotFound();
        }

        try
        {
            var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024, useAsync: true);
            return new MediaFileResult(stream, mimeType, fileName, attachment: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return MediaRoutes.DerivativeNotFound();
        }
    }

    private static string ContentUrl(Guid projectId, string id) => $"/api/v1/projects/{projectId:D}/media/derivatives/{id}/content";

    private static JsonNode RowJson(Guid projectId, DerivativeFileRow row) => new JsonObject
    {
        ["id"] = row.Id,
        ["kind"] = row.Kind,
        ["mimeType"] = row.MimeType,
        ["sizeBytes"] = row.SizeBytes,
        ["durationSec"] = row.DurationSec,
        ["width"] = row.Width,
        ["height"] = row.Height,
        ["contentUrl"] = ContentUrl(projectId, row.Id),
        ["cameraProfile"] = null,
    };

    private static JsonNode DensityJson(Guid projectId, DerivativeFileRow row) => new JsonObject
    {
        ["densitySec"] = row.DensitySec,
        ["thumbWidth"] = row.Width,
        ["thumbHeight"] = row.Height,
        ["cols"] = row.Cols,
        ["rows"] = row.Rows,
        ["sheetCount"] = row.Sheets!.Count,
        ["sheets"] = new JsonArray([.. row.Sheets.Select((sheet, index) => (JsonNode)new JsonObject
        {
            ["firstThumbIndex"] = sheet.FirstThumbIndex,
            ["thumbCount"] = sheet.ThumbCount,
            ["firstTimeSec"] = sheet.FirstTimeSec,
            ["contentUrl"] = $"/api/v1/projects/{projectId:D}/media/derivatives/{row.Id}/sheet/{index}/content",
        })]),
    };
}
