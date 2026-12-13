using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.StaticFiles;
using ReelBolt.Engine.Local;

namespace ReelBolt.Engine.Host.Local;

internal sealed partial class StaticEditor
{
    private const string BaseSources = "default-src 'self'; img-src 'self' data: blob:; media-src 'self' blob:; worker-src 'self' blob:; style-src 'self' 'unsafe-inline'; ";
    private const string TailSources = "; connect-src 'self'; frame-ancestors 'none'; object-src 'none'; base-uri 'none'; form-action 'self'";
    private static readonly FileExtensionContentTypeProvider ContentTypes = new();
    private static readonly HashSet<string> MarkupExtensions = new(StringComparer.OrdinalIgnoreCase) { ".html", ".htm", ".xhtml" };

    private readonly string _root;
    private readonly string _stateDirectory;
    private readonly Dictionary<string, string> _policies;

    private StaticEditor(string root, string stateDirectory, Dictionary<string, string> policies)
    {
        _root = root;
        _stateDirectory = stateDirectory;
        _policies = policies;
    }

    public static StaticEditor Create(string directory, string stateDirectory)
    {
        var full = Path.GetFullPath(directory);
        if (!Directory.Exists(full) || ResolvedPath.TryOf(full) is not { } root)
        {
            throw new DirectoryNotFoundException("The --ui directory does not exist.");
        }

        var editor = new StaticEditor(root, stateDirectory, new Dictionary<string, string>(StringComparer.Ordinal));
        foreach (var page in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Where(file => MarkupExtensions.Contains(Path.GetExtension(file))))
        {
            if (editor.Resolve(page) is { } real)
            {
                editor._policies[real] = Policy(File.ReadAllText(real, Encoding.UTF8));
            }
        }

        return editor;
    }

    public static string Policy(string html)
    {
        var hashes = new SortedSet<string>(StringComparer.Ordinal);
        foreach (Match script in InlineScript().Matches(html))
        {
            if (!HasSource().IsMatch(script.Groups["attributes"].Value))
            {
                var digest = SHA256.HashData(Encoding.UTF8.GetBytes(script.Groups["body"].Value));
                hashes.Add($"'sha256-{Convert.ToBase64String(digest)}'");
            }
        }

        var sources = hashes.Count == 0 ? "'self'" : "'self' " + string.Join(' ', hashes);
        return BaseSources + "script-src " + sources + TailSources;
    }

    public static void ApplyBaselineHeaders(HttpContext context)
    {
        context.Response.Headers.XContentTypeOptions = "nosniff";
        context.Response.Headers.ContentSecurityPolicy = Policy(string.Empty);
    }

    public async Task ServeAsync(HttpContext context)
    {
        var request = context.Request;
        ApplyBaselineHeaders(context);
        if (!HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method))
        {
            context.Response.Headers.Allow = "GET, HEAD";
            await ApiResults.WriteFlatAsync(context, StatusCodes.Status405MethodNotAllowed, "method_not_allowed", "Only GET and HEAD are served here.").ConfigureAwait(false);
            return;
        }

        var value = request.Path.Value ?? string.Empty;
        if (!value.StartsWith("/app", StringComparison.Ordinal))
        {
            await NotFound(context).ConfigureAwait(false);
            return;
        }

        if (value == "/app")
        {
            Redirect(context, "/app/", request.QueryString.Value);
            return;
        }

        var relative = value["/app/".Length..];
        var trailing = relative.Length == 0 || relative.EndsWith('/');
        var segments = relative.Split('/').ToList();
        if (trailing)
        {
            segments.RemoveAt(segments.Count - 1);
        }

        if (segments.Any(IsUnsafeSegment))
        {
            await NotFound(context).ConfigureAwait(false);
            return;
        }

        var real = segments.Count == 0 ? _root : Resolve(Path.Combine([_root, .. segments]));
        if (real is null)
        {
            await NotFound(context).ConfigureAwait(false);
            return;
        }

        if (Directory.Exists(real))
        {
            if (!trailing)
            {
                Redirect(context, value + "/", request.QueryString.Value);
                return;
            }

            real = Resolve(Path.Combine(real, "index.html"));
        }
        else if (trailing)
        {
            real = null;
        }

        if (real is null || OpenInside(real) is not { } stream)
        {
            await NotFound(context).ConfigureAwait(false);
            return;
        }

        await using (stream.ConfigureAwait(false))
        {
            await WriteAsync(context, real, segments, stream).ConfigureAwait(false);
        }
    }

    private static bool IsUnsafeSegment(string segment) =>
        segment.Length == 0 || segment[0] == '.' || segment.IndexOfAny(['\\', '\0', ':']) >= 0 || ShortName().IsMatch(segment);

    [GeneratedRegex(@"~\d", RegexOptions.CultureInvariant)]
    private static partial Regex ShortName();

    private static Task NotFound(HttpContext context) =>
        ApiResults.WriteFlatAsync(context, StatusCodes.Status404NotFound, "not_found", "Nothing is served at this path.");

    private static void Redirect(HttpContext context, string path, string? query)
    {
        context.Response.StatusCode = StatusCodes.Status308PermanentRedirect;
        context.Response.Headers.Location = EncodeLocation(path, query);
    }

    private static string EncodeLocation(string path, string? query) =>
        string.Join('/', path.Split('/').Select(Uri.EscapeDataString)) + EncodeQuery(query);

    private static string EncodeQuery(string? query)
    {
        if (string.IsNullOrEmpty(query))
        {
            return string.Empty;
        }

        var encoded = new StringBuilder(query.Length);
        foreach (var value in Encoding.UTF8.GetBytes(query))
        {
            if (value is > 0x20 and < 0x7f && value is not (byte)'"' and not (byte)'<' and not (byte)'>' and not (byte)'\\' and not (byte)'^' and not (byte)'`' and not (byte)'{' and not (byte)'|' and not (byte)'}')
            {
                encoded.Append((char)value);
            }
            else
            {
                encoded.Append('%').Append(value.ToString("X2", System.Globalization.CultureInfo.InvariantCulture));
            }
        }

        return encoded.ToString();
    }

    private string? Resolve(string path)
    {
        var real = ResolvedPath.TryOf(path);
        if (real is null || (!string.Equals(real, _root, WindowsPaths.HostComparison) && !ResolvedPath.IsInside(_root, real)))
        {
            return null;
        }

        return InsideState(real, _stateDirectory) ? null : real;
    }

    public static bool AcceptsOpenedPath(string? opened, string root, string stateDirectory) =>
        opened is null
            ? OperatingSystem.IsMacOS()
            : ResolvedPath.IsInside(root, opened) && !InsideState(opened, stateDirectory);

    public static bool InsideState(string path, string stateDirectory)
    {
        var state = (ResolvedPath.TryOf(stateDirectory) ?? Path.GetFullPath(stateDirectory)).TrimEnd(Path.DirectorySeparatorChar);
        var real = ResolvedPath.TryOf(path) ?? Path.GetFullPath(path);
        return real.Equals(state, StringComparison.OrdinalIgnoreCase)
            || real.StartsWith(state + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    public static bool HostIsCaseInsensitive => OperatingSystem.IsMacOS() || OperatingSystem.IsWindows();

    public static void RefuseOverlap(string uiDirectory, string root, string stateDirectory) =>
        RefuseOverlap(uiDirectory, root, stateDirectory, VolumeComparison(HostIsCaseInsensitive));

    public static StringComparison VolumeComparison(bool caseInsensitiveOperatingSystem) =>
        caseInsensitiveOperatingSystem ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public static void RefuseOverlap(string uiDirectory, string root, string stateDirectory, bool caseInsensitiveOperatingSystem) =>
        RefuseOverlap(uiDirectory, root, stateDirectory, VolumeComparison(caseInsensitiveOperatingSystem));

    public static void RefuseOverlap(string uiDirectory, string root, string stateDirectory, StringComparison comparison)
    {
        var ui = ResolvedPath.TryOf(Path.GetFullPath(uiDirectory));
        var engine = ResolvedPath.TryOf(Path.GetFullPath(root));
        if (ui is null || engine is null)
        {
            return;
        }

        var holdsRoot = ResolvedPath.Same(ui, engine, comparison) || ResolvedPath.IsInside(ui, engine, comparison);
        if (holdsRoot || InsideState(ui, stateDirectory))
        {
            throw new UiDirectoryOverlapsEngineException();
        }
    }

    private FileStream? OpenInside(string real)
    {
        if (!RegularFile.Is(real))
        {
            return null;
        }

        FileStream stream;
        try
        {
            stream = new FileStream(real, FileMode.Open, FileAccess.Read, FileShare.Read);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        if (RegularFile.LinkCount(stream) == 1 && AcceptsOpenedPath(HandlePath.Of(stream.SafeFileHandle), _root, _stateDirectory))
        {
            return stream;
        }

        stream.Dispose();
        return null;
    }

    private async Task WriteAsync(HttpContext context, string real, List<string> segments, FileStream stream)
    {
        var response = context.Response;
        var extension = Path.GetExtension(real);
        var isHtml = string.Equals(extension, ".html", StringComparison.OrdinalIgnoreCase);
        response.ContentType = isHtml
            ? "text/html; charset=utf-8"
            : ContentTypes.TryGetContentType(real, out var type) ? type : "application/octet-stream";
        response.ContentLength = stream.Length;
        response.Headers.CacheControl = segments.Count > 2 && segments[0] == "_next" && segments[1] == "static"
            ? "public, max-age=31536000, immutable"
            : "no-store";
        if (_policies.TryGetValue(real, out var policy))
        {
            response.Headers.ContentSecurityPolicy = policy;
        }

        if (!HttpMethods.IsHead(context.Request.Method))
        {
            await stream.CopyToAsync(response.Body, context.RequestAborted).ConfigureAwait(false);
        }
    }

    [GeneratedRegex(@"<script\b(?<attributes>[^>]*)>(?<body>.*?)</script\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex InlineScript();

    [GeneratedRegex(@"(^|\s)src\s*=", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HasSource();
}

/// <summary>Raised when the <c>--ui</c> directory holds or sits inside the engine root's state folder.</summary>
public sealed class UiDirectoryOverlapsEngineException : IOException
{
    public UiDirectoryOverlapsEngineException()
        : base("The --ui directory must not contain the engine root or sit inside its state folder.")
    {
    }

    public string Code => "ui_overlaps_engine_root";
}
