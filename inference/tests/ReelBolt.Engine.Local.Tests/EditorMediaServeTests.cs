using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using ReelBolt.Engine.Host.Local;
using ReelBolt.Engine.Local;
using Xunit;

namespace ReelBolt.Engine.Local.Tests;

public sealed class EditorMediaServeTests : IAsyncLifetime
{
    private const string UiName = "reelbolt_engine_token";
    private const int Size = 1000;
    private readonly string _base = Path.Combine(Path.GetTempPath(), "reelbolt-media-" + Guid.NewGuid().ToString("N"));
    private readonly FakeClock _clock = new();
    private readonly object _gate = new();
    private readonly List<(int Count, TaskCompletionSource Source)> _countWaiters = [];
    private int _open;
    private string _root = null!;
    private LocalEngineServer _server = null!;
    private HttpClient _bearer = null!;
    private HttpClient _cookie = null!;
    private string _projectId = null!;
    private string _otherProjectId = null!;
    private string _clip1 = null!;
    private string _clip2 = null!;
    private string _song = null!;
    private string _pic = null!;
    private string _notes = null!;
    private string _foreign = null!;

    private string Project => $"/api/v1/projects/{_projectId}";

    private LocalStore Local => new(_root);

    public async Task InitializeAsync()
    {
        _root = Path.Combine(_base, "root");
        var ui = Path.Combine(_base, "export");
        Directory.CreateDirectory(Path.Combine(ui, "editor", "local"));
        await File.WriteAllTextAsync(Path.Combine(ui, "editor", "local", "index.html"), "<html></html>");
        var trip = Path.Combine(_root, "trip");
        var other = Path.Combine(_root, "other");
        Directory.CreateDirectory(trip);
        Directory.CreateDirectory(other);
        foreach (var name in new[] { "clip1.mp4", "clip2.mp4", "song.mp3", "pic.png", "notes.txt" })
        {
            await File.WriteAllBytesAsync(Path.Combine(trip, name), name switch { "clip2.mp4" => Content(1), "song.mp3" => Content(0, HeadFor(name)), "pic.png" => Content(0, HeadFor(name)), _ => Content() });
        }

        await File.WriteAllBytesAsync(Path.Combine(other, "clip1.mp4"), Content(2));
        _server = await LocalEngineServer.StartAsync(
            _root, 0, new FixtureProbe(), CancellationToken.None, uiDirectory: ui, watch: new WatchOptions(StreamClock: _clock, StreamsOpen: OnOpen));
        _bearer = new HttpClient { BaseAddress = new Uri(_server.Handshake.Url) };
        _bearer.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _server.Handshake.Token);
        _cookie = new HttpClient(new HttpClientHandler { UseCookies = false }) { BaseAddress = new Uri(_server.Handshake.Url), Timeout = TimeSpan.FromSeconds(30) };
        _cookie.DefaultRequestHeaders.Add("Cookie", $"{UiName}={_server.UiCookieValue}");
        var projects = JsonNode.Parse(await _bearer.GetStringAsync("/api/public/v1/projects"))!["data"]!.AsArray();
        _projectId = projects.Single(p => p!["name"]!.GetValue<string>() == "trip")!["id"]!.GetValue<string>();
        _otherProjectId = projects.Single(p => p!["name"]!.GetValue<string>() == "other")!["id"]!.GetValue<string>();
        var files = Local.ListFiles(Guid.Parse(_projectId));
        _clip1 = files.Single(f => f.RelPath == "clip1.mp4").Id.ToString("D");
        _clip2 = files.Single(f => f.RelPath == "clip2.mp4").Id.ToString("D");
        _song = files.Single(f => f.RelPath == "song.mp3").Id.ToString("D");
        _pic = files.Single(f => f.RelPath == "pic.png").Id.ToString("D");
        _notes = files.Single(f => f.RelPath == "notes.txt").Id.ToString("D");
        _foreign = Local.ListFiles(Guid.Parse(_otherProjectId)).Single().Id.ToString("D");
    }

    public async Task DisposeAsync()
    {
        _bearer.Dispose();
        _cookie.Dispose();
        await _server.DisposeAsync();
        SqliteConnection.ClearAllPools();
        Directory.Delete(_base, recursive: true);
    }

    [Fact]
    public async Task The_media_pool_answers_the_fixture_shape_for_video_audio_and_image_only()
    {
        var response = await _cookie.GetAsync($"{Project}/media");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsArray();
        body.Select(i => i!["fileName"]!.GetValue<string>()).Should().Equal("clip1.mp4", "clip2.mp4", "pic.png", "song.mp3");
        var fixture = Fixture("media-pool.json").AsArray();
        AssertShape(body[0]!, fixture[0]!);
        AssertShape(body[1]!, fixture[1]!);
        var first = body[0]!.AsObject();
        first["mediaRef"]!.GetValue<string>().Should().Be($"file:{_clip1}");
        first["kind"]!.GetValue<string>().Should().Be("video");
        first["mimeType"]!.GetValue<string>().Should().Be("video/mp4");
        first["sizeBytes"]!.GetValue<long>().Should().Be(Size);
        first["category"]!.GetValue<string>().Should().Be("userFiles");
        first["bins"]!.AsArray().Should().BeEmpty();
        first["filmstripUrl"]!.GetValue<string>().Should().Be($"{Project}/media/file:{_clip1}/filmstrip");
        first["probe"]!["hasAudio"]!.GetValue<bool>().Should().BeTrue();
        first["probe"]!["durationSec"]!.GetValue<double>().Should().Be(2);
        body[1]!["probe"]!["hasAudio"]!.GetValue<bool>().Should().BeFalse();
        body[1]!["probe"]!["audioCodec"].Should().BeNull();
        body[2]!["kind"]!.GetValue<string>().Should().Be("image");
        body[2]!["probe"].Should().BeNull();
        body[3]!["kind"]!.GetValue<string>().Should().Be("audio");
        body[3]!["mimeType"]!.GetValue<string>().Should().Be("audio/mpeg");
        first["probe"]!.AsObject().Select(p => p.Key).Should().BeEquivalentTo(fixture[0]!["probe"]!.AsObject().Select(p => p.Key));
    }

    [Fact]
    public async Task A_file_whose_probe_failed_is_in_the_pool_with_a_null_probe_and_never_a_5xx()
    {
        SetProbe(_clip1, "{\"error\":\"FFPROBE_FAILED\"}");
        SetProbe(_clip2, "not json");

        var response = await _cookie.GetAsync($"{Project}/media");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsArray();
        body[0]!["probe"].Should().BeNull();
        body[1]!["probe"].Should().BeNull();
    }

    [Fact]
    public async Task The_probe_copies_only_known_typed_fields()
    {
        SetProbe(_clip1, "{\"durationSec\":\"long\",\"width\":320,\"secret\":\"x\",\"hasAudio\":true,\"container\":\"mp4\"}");

        var body = JsonNode.Parse(await _cookie.GetStringAsync($"{Project}/media"))!.AsArray();

        var probe = body[0]!["probe"]!.AsObject();
        probe.ContainsKey("secret").Should().BeFalse();
        probe["durationSec"].Should().BeNull();
        probe["width"]!.GetValue<int>().Should().Be(320);
        probe["container"]!.GetValue<string>().Should().Be("mp4");
    }

    [Fact]
    public async Task The_file_list_answers_the_fixture_shape_with_every_file_of_the_project()
    {
        var response = await _cookie.GetAsync($"{Project}/files");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsArray();
        body.Select(i => i!["id"]!.GetValue<string>()).Should().BeEquivalentTo([_clip1, _clip2, _song, _pic, _notes]);
        AssertShape(body[0]!, Fixture("files.json").AsArray()[0]!);
        body.Single(i => i!["id"]!.GetValue<string>() == _notes)!["category"]!.GetValue<string>().Should().Be("userFiles");
    }

    [Theory]
    [InlineData("media")]
    [InlineData("content")]
    [InlineData("download")]
    public async Task Without_a_range_a_file_is_200_whole_with_the_real_type_and_nosniff(string route)
    {
        var response = await _cookie.GetAsync($"{Project}/files/{_clip1}/{route}");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsByteArrayAsync()).Should().Equal(Content());
        response.Content.Headers.ContentType!.MediaType.Should().Be("video/mp4");
        response.Content.Headers.ContentLength.Should().Be(Size);
        response.Headers.AcceptRanges.Should().ContainSingle().Which.Should().Be("bytes");
        response.Headers.GetValues("X-Content-Type-Options").Should().ContainSingle().Which.Should().Be("nosniff");
        response.Headers.Contains("Access-Control-Allow-Origin").Should().BeFalse();
        response.Content.Headers.ContentDisposition!.DispositionType.Should().Be(route == "download" ? "attachment" : "inline");
    }

    [Theory]
    [InlineData("a.svg")]
    [InlineData("a.html")]
    [InlineData("a.htm")]
    [InlineData("a.xml")]
    [InlineData("a.xhtml")]
    [InlineData("a.pdf")]
    [InlineData("a.txt")]
    [InlineData("a.js")]
    [InlineData("a.unknownext")]
    public async Task Active_types_are_served_as_octet_stream_attachments_on_every_route(string name)
    {
        var id = AddFile(name, "<svg xmlns='http://www.w3.org/2000/svg' onload='alert(1)'/>"u8.ToArray());

        foreach (var route in new[] { "media", "content", "download" })
        {
            var response = await _cookie.GetAsync($"{Project}/files/{id}/{route}");

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            response.Content.Headers.ContentType!.MediaType.Should().Be("application/octet-stream", route);
            response.Content.Headers.ContentDisposition!.DispositionType.Should().Be("attachment", route);
            AssertPassiveHeaders(response);
        }
    }

    [Theory]
    [InlineData("a.mp4", "video/mp4")]
    [InlineData("a.webm", "video/webm")]
    [InlineData("a.mp3", "audio/mpeg")]
    [InlineData("a.wav", "audio/wav")]
    [InlineData("a.png", "image/png")]
    [InlineData("a.jpg", "image/jpeg")]
    [InlineData("a.gif", "image/gif")]
    [InlineData("a.webp", "image/webp")]
    [InlineData("a.avif", "image/avif")]
    [InlineData("a.bmp", "image/bmp")]
    public async Task Passive_types_are_inline_with_their_type_and_the_download_route_is_an_attachment(string name, string type)
    {
        var id = AddFile(name, Content(0, HeadFor(name)));

        var inline = await _cookie.GetAsync($"{Project}/files/{id}/media");
        var download = await _cookie.GetAsync($"{Project}/files/{id}/download");

        inline.Content.Headers.ContentType!.MediaType.Should().Be(type);
        inline.Content.Headers.ContentDisposition!.DispositionType.Should().Be("inline");
        download.Content.Headers.ContentDisposition!.DispositionType.Should().Be("attachment");
        AssertPassiveHeaders(inline);
        AssertPassiveHeaders(download);
    }

    [Theory]
    [InlineData("a.mp4", "<svg xmlns='http://www.w3.org/2000/svg' onload='alert(1)'/>")]
    [InlineData("a.mov", "<!doctype html><script>alert(1)</script>")]
    [InlineData("a.mp3", "<?xml version='1.0'?><x/>")]
    [InlineData("a.webm", "<html><body onload=alert(1)>")]
    [InlineData("a.png", "<svg onload='alert(1)'/>")]
    [InlineData("a.jpg", "<html></html>")]
    [InlineData("a.gif", "<?xml version='1.0'?><svg/>")]
    [InlineData("a.webp", "<svg/>")]
    [InlineData("a.png", "")]
    [InlineData("a.mp4", "")]
    [InlineData("a.mp4", "\0\0")]
    public async Task Bytes_that_are_not_the_named_media_are_an_octet_stream_attachment_and_never_crash(string name, string text)
    {
        var id = AddFile(name, Encoding.UTF8.GetBytes(text));

        foreach (var route in new[] { "media", "content" })
        {
            var response = await _cookie.GetAsync($"{Project}/files/{id}/{route}");

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            response.Content.Headers.ContentType!.MediaType.Should().Be("application/octet-stream");
            response.Content.Headers.ContentDisposition!.DispositionType.Should().Be("attachment");
            (await response.Content.ReadAsStringAsync()).Should().Be(text);
            AssertPassiveHeaders(response);
        }
    }

    [Theory]
    [InlineData("cam.mov", "wide", "video/quicktime")]
    [InlineData("cam2.mov", "mdat", "video/quicktime")]
    [InlineData("cam.m4v", "free", "video/mp4")]
    [InlineData("cam.mp4", "junk", "video/mp4")]
    public async Task Camera_footage_whose_first_box_is_not_ftyp_stays_inline_video(string name, string box, string type)
    {
        var bytes = Content(0, [0, 0, 0, 0x20, .. Encoding.ASCII.GetBytes(box)]);
        var id = AddFile(name, bytes);

        var response = await _cookie.GetAsync($"{Project}/files/{id}/media");

        response.Content.Headers.ContentType!.MediaType.Should().Be(type);
        response.Content.Headers.ContentDisposition!.DispositionType.Should().Be("inline");
        (await response.Content.ReadAsByteArrayAsync()).Should().Equal(bytes);
    }

    [Theory]
    [InlineData("cam.ts", 188, 0)]
    [InlineData("cam.mts", 188, 0)]
    [InlineData("cam.m2ts", 192, 4)]
    public async Task Transport_stream_footage_stays_inline_video_and_text_named_ts_does_not(string name, int stride, int offset)
    {
        var bytes = new byte[offset + (stride * 5)];
        for (var index = 0; index < 5; index++)
        {
            bytes[offset + (index * stride)] = 0x47;
        }

        var stream = AddFile(name, bytes);
        var text = AddFile("source-" + name, Encoding.UTF8.GetBytes("export const x = 1;\n"));

        var video = await _cookie.GetAsync($"{Project}/files/{stream}/media");
        var source = await _cookie.GetAsync($"{Project}/files/{text}/media");

        video.Content.Headers.ContentType!.MediaType.Should().Be("video/mp2t");
        video.Content.Headers.ContentDisposition!.DispositionType.Should().Be("inline");
        source.Content.Headers.ContentType!.MediaType.Should().Be("application/octet-stream");
        source.Content.Headers.ContentDisposition!.DispositionType.Should().Be("attachment");
    }

    [Theory]
    [InlineData("a.mp4", "<svg onload='alert(1)'/>", "application/octet-stream")]
    [InlineData("a.svg", "<svg onload='alert(1)'/>", "application/octet-stream")]
    [InlineData("a.html", "<script>alert(1)</script>", "application/octet-stream")]
    [InlineData("a.txt", "plain", "application/octet-stream")]
    public async Task The_public_files_route_never_serves_unsniffed_or_active_content_as_its_name_claims(string name, string text, string type)
    {
        var id = AddFile(name, Encoding.UTF8.GetBytes(text));

        var response = await _bearer.GetAsync($"/api/public/v1/projects/{_projectId}/files/{id}/content");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be(type);
        response.Content.Headers.ContentDisposition!.DispositionType.Should().Be("attachment");
        AssertPassiveHeaders(response);
    }

    [Fact]
    public async Task The_public_files_route_types_real_media_and_always_sends_the_sandbox_headers()
    {
        var real = await _bearer.GetAsync($"/api/public/v1/projects/{_projectId}/files/{_clip1}/content");
        var missing = await _bearer.GetAsync($"/api/public/v1/projects/{_projectId}/files/{Guid.NewGuid()}/content");
        var foreign = await _bearer.GetAsync($"/api/public/v1/projects/{_projectId}/files/{_foreign}/content");

        real.Content.Headers.ContentType!.MediaType.Should().Be("video/mp4");
        real.Content.Headers.ContentDisposition!.DispositionType.Should().Be("attachment");
        missing.StatusCode.Should().Be(HttpStatusCode.NotFound);
        foreign.StatusCode.Should().Be(HttpStatusCode.NotFound);
        foreach (var response in new[] { real, missing, foreign })
        {
            AssertPassiveHeaders(response);
        }
    }

    [Fact]
    public async Task A_real_ftyp_box_followed_by_html_is_inline_media_under_the_sandbox_headers()
    {
        var id = AddFile("a.mp4", [.. Mp4Head, .. "<html><script>alert(1)</script></html>"u8.ToArray()]);

        var response = await _cookie.GetAsync($"{Project}/files/{id}/media");

        response.Content.Headers.ContentType!.MediaType.Should().Be("video/mp4");
        AssertPassiveHeaders(response);
    }

    [Fact]
    public async Task Html_bytes_named_html_are_an_octet_stream_attachment_on_the_public_route_too()
    {
        var id = AddFile("page.html", "<html><script>alert(1)</script></html>"u8.ToArray());

        var response = await _bearer.GetAsync($"/api/public/v1/projects/{_projectId}/files/{id}/content");

        response.Content.Headers.ContentType!.MediaType.Should().Be("application/octet-stream");
        response.Content.Headers.ContentDisposition!.DispositionType.Should().Be("attachment");
        AssertPassiveHeaders(response);
    }

    [Theory]
    [InlineData("sub/../clip2.mp4")]
    [InlineData("./../trip/clip2.mp4")]
    [InlineData("sub\\..\\clip2.mp4")]
    public async Task A_dot_dot_segment_even_inside_the_project_is_refused(string stored)
    {
        SetPath(_clip1, stored);

        await AssertFlat(await _cookie.GetAsync($"{Project}/files/{_clip1}/media"), HttpStatusCode.NotFound, "path_outside_project");
    }

    [Fact]
    public async Task An_opus_file_is_served_inline_with_an_audio_type()
    {
        var id = AddFile("voice.opus", [.. "OggS"u8.ToArray(), 0, 2, .. new byte[20], .. "OpusHead"u8.ToArray(), .. new byte[100]]);

        var response = await _cookie.GetAsync($"{Project}/files/{id}/media");

        response.Content.Headers.ContentType!.MediaType.Should().Be("audio/ogg");
        response.Content.Headers.ContentDisposition!.DispositionType.Should().Be("inline");
    }

    [Theory]
    [InlineData("null")]
    [InlineData("\"true\"")]
    [InlineData("1")]
    [InlineData("0")]
    [InlineData("\"yes\"")]
    [InlineData("[true]")]
    [InlineData("false")]
    public async Task A_probe_has_audio_that_is_not_the_boolean_true_answers_false(string value)
    {
        SetProbe(_clip1, "{\"durationSec\":2,\"width\":10,\"hasAudio\":" + value + "}");

        var body = JsonNode.Parse(await _cookie.GetStringAsync($"{Project}/media"))!.AsArray();

        body[0]!["probe"]!["hasAudio"]!.GetValue<bool>().Should().BeFalse();
    }

    [Fact]
    public async Task A_probe_has_audio_true_answers_true()
    {
        SetProbe(_clip1, "{\"durationSec\":2,\"width\":10,\"hasAudio\":true}");

        var body = JsonNode.Parse(await _cookie.GetStringAsync($"{Project}/media"))!.AsArray();

        body[0]!["probe"]!["hasAudio"]!.GetValue<bool>().Should().BeTrue();
    }

    [Fact]
    public async Task Real_media_bytes_named_html_are_an_octet_stream_attachment_on_the_editor_route()
    {
        var id = AddFile("page.html", Content());

        var response = await _cookie.GetAsync($"{Project}/files/{id}/media");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/octet-stream");
        response.Content.Headers.ContentDisposition!.DispositionType.Should().Be("attachment");
        AssertPassiveHeaders(response);
    }

    [Fact]
    public async Task The_probe_without_has_audio_answers_has_audio_false_as_a_boolean()
    {
        SetProbe(_clip1, "{\"durationSec\":2,\"width\":10}");

        var body = JsonNode.Parse(await _cookie.GetStringAsync($"{Project}/media"))!.AsArray();

        body[0]!["probe"]!["hasAudio"]!.GetValue<bool>().Should().BeFalse();
    }

    [Fact]
    public async Task Every_media_response_status_carries_the_sandbox_policy_and_nosniff()
    {
        var path = $"{Project}/files/{_clip1}/media";
        using var partial = new HttpRequestMessage(HttpMethod.Get, path);
        partial.Headers.Range = new RangeHeaderValue(0, 9);
        using var past = new HttpRequestMessage(HttpMethod.Get, path);
        past.Headers.Range = new RangeHeaderValue(5000, null);

        var responses = new[]
        {
            await _cookie.GetAsync(path),
            await _cookie.SendAsync(partial),
            await _cookie.SendAsync(past),
            await _cookie.GetAsync($"{Project}/files/{Guid.NewGuid()}/media"),
            await _cookie.GetAsync($"{Project}/files/{_foreign}/media"),
            await _cookie.GetAsync($"{Project}/media/derivatives/{Guid.NewGuid()}/content"),
            await _cookie.SendAsync(new HttpRequestMessage(HttpMethod.Head, path)),
        };

        responses.Select(r => (int)r.StatusCode).Should().Equal(200, 206, 416, 404, 404, 404, 200);
        responses.ToList().ForEach(AssertPassiveHeaders);
    }

    private static void AssertPassiveHeaders(HttpResponseMessage response)
    {
        response.Headers.GetValues("Content-Security-Policy").Should().ContainSingle().Which.Should().Be("default-src 'none'; sandbox");
        response.Headers.GetValues("X-Content-Type-Options").Should().ContainSingle().Which.Should().Be("nosniff");
    }

    private string AddFile(string name, byte[] bytes)
    {
        File.WriteAllBytes(Path.Combine(_root, "trip", name), bytes);
        var id = Guid.NewGuid();
        Local.InsertFile(new FileRecord(id, Guid.Parse(_projectId), name, bytes.Length, 1, Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"), FileKinds.Other, null, FileStates.Indexed, DateTimeOffset.UtcNow));
        return id.ToString("D");
    }

    [Fact]
    public async Task An_audio_file_has_an_audio_type()
    {
        var response = await _cookie.GetAsync($"{Project}/files/{_song}/media");

        response.Content.Headers.ContentType!.MediaType.Should().Be("audio/mpeg");
    }

    [Theory]
    [InlineData("bytes=0-", 206, "bytes 0-999/1000", 0, 1000)]
    [InlineData("bytes=0-0", 206, "bytes 0-0/1000", 0, 1)]
    [InlineData("bytes=10-19", 206, "bytes 10-19/1000", 10, 10)]
    [InlineData("bytes=990-5000", 206, "bytes 990-999/1000", 990, 10)]
    [InlineData("bytes=-10", 206, "bytes 990-999/1000", 990, 10)]
    [InlineData("bytes=-5000", 206, "bytes 0-999/1000", 0, 1000)]
    [InlineData("bytes=1000-", 416, "bytes */1000", 0, 0)]
    [InlineData("bytes=5000-6000", 416, "bytes */1000", 0, 0)]
    [InlineData("bytes=9-3", 416, "bytes */1000", 0, 0)]
    [InlineData("bytes=5-4", 416, "bytes */1000", 0, 0)]
    [InlineData("bytes=-0", 416, "bytes */1000", 0, 0)]
    [InlineData("bytes=0-1,5-9", 416, "bytes */1000", 0, 0)]
    [InlineData("bytes=abc", 416, "bytes */1000", 0, 0)]
    [InlineData("items=0-3", 200, null, 0, 1000)]
    public async Task The_range_matrix_holds_on_every_media_route(string range, int status, string? contentRange, int start, int length)
    {
        foreach (var route in new[] { "media", "content", "download" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{Project}/files/{_clip1}/{route}");
            request.Headers.TryAddWithoutValidation("Range", range);

            var response = await _cookie.SendAsync(request);

            ((int)response.StatusCode).Should().Be(status, route);
            response.Content.Headers.ContentRange?.ToString().Should().Be(contentRange, route);
            response.Headers.AcceptRanges.Should().ContainSingle().Which.Should().Be("bytes");
            AssertPassiveHeaders(response);
            var bytes = await response.Content.ReadAsByteArrayAsync();
            bytes.Should().Equal(Content().Skip(start).Take(length), route);
            response.Content.Headers.ContentLength.Should().Be(length, route);
        }
    }

    [Fact]
    public async Task A_416_has_content_range_star_and_an_empty_body()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{Project}/files/{_clip1}/media");
        request.Headers.Range = new RangeHeaderValue(5000, null);

        var response = await _cookie.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.RequestedRangeNotSatisfiable);
        response.Content.Headers.ContentRange!.ToString().Should().Be("bytes */1000");
        (await response.Content.ReadAsByteArrayAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task Many_small_ranges_of_one_file_are_each_exact()
    {
        var assembled = new List<byte>();
        for (var offset = 0; offset < Size; offset += 10)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{Project}/files/{_clip1}/media");
            request.Headers.Range = new RangeHeaderValue(offset, offset + 9);
            var response = await _cookie.SendAsync(request);
            response.StatusCode.Should().Be(HttpStatusCode.PartialContent);
            assembled.AddRange(await response.Content.ReadAsByteArrayAsync());
        }

        assembled.Should().Equal(Content());
    }

    [Fact]
    public async Task Head_answers_the_same_headers_without_a_body_for_whole_and_range()
    {
        var whole = await _cookie.SendAsync(new HttpRequestMessage(HttpMethod.Head, $"{Project}/files/{_clip1}/media"));
        using var ranged = new HttpRequestMessage(HttpMethod.Head, $"{Project}/files/{_clip1}/content");
        ranged.Headers.Range = new RangeHeaderValue(10, 19);
        var partial = await _cookie.SendAsync(ranged);
        using var past = new HttpRequestMessage(HttpMethod.Head, $"{Project}/files/{_clip1}/download");
        past.Headers.Range = new RangeHeaderValue(5000, null);
        var unsatisfiable = await _cookie.SendAsync(past);

        whole.StatusCode.Should().Be(HttpStatusCode.OK);
        whole.Content.Headers.ContentLength.Should().Be(Size);
        whole.Content.Headers.ContentType!.MediaType.Should().Be("video/mp4");
        whole.Headers.AcceptRanges.Should().ContainSingle().Which.Should().Be("bytes");
        (await whole.Content.ReadAsByteArrayAsync()).Should().BeEmpty();
        partial.StatusCode.Should().Be(HttpStatusCode.PartialContent);
        partial.Content.Headers.ContentRange!.ToString().Should().Be("bytes 10-19/1000");
        partial.Content.Headers.ContentLength.Should().Be(10);
        (await partial.Content.ReadAsByteArrayAsync()).Should().BeEmpty();
        unsatisfiable.StatusCode.Should().Be(HttpStatusCode.RequestedRangeNotSatisfiable);
        unsatisfiable.Content.Headers.ContentRange!.ToString().Should().Be("bytes */1000");
    }

    [Fact]
    public async Task An_if_range_header_ignores_the_range_and_serves_the_whole_file()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{Project}/files/{_clip1}/media");
        request.Headers.Range = new RangeHeaderValue(10, 19);
        request.Headers.TryAddWithoutValidation("If-Range", "\"other\"");

        var response = await _cookie.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsByteArrayAsync()).Should().Equal(Content());
    }

    [Fact]
    public async Task The_public_files_route_answers_ranges_with_the_same_arithmetic()
    {
        foreach (var (range, status, contentRange) in new[]
        {
            ("bytes=-10", 206, "bytes 990-999/1000"),
            ("bytes=990-5000", 206, "bytes 990-999/1000"),
            ("bytes=1000-", 416, "bytes */1000"),
            ("bytes=0-1,5-9", 416, "bytes */1000"),
        })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/public/v1/projects/{_projectId}/files/{_clip1}/content");
            request.Headers.TryAddWithoutValidation("Range", range);

            var response = await _bearer.SendAsync(request);

            ((int)response.StatusCode).Should().Be(status, range);
            response.Content.Headers.ContentRange!.ToString().Should().Be(contentRange, range);
            response.Headers.AcceptRanges.Should().ContainSingle().Which.Should().Be("bytes");
            AssertPassiveHeaders(response);
            response.Content.Headers.ContentDisposition?.DispositionType.Should().Be(status == 206 ? "attachment" : null);
        }
    }

    [Fact]
    public async Task Every_editor_media_route_refuses_a_bearer_and_a_missing_cookie_with_a_flat_401()
    {
        var paths = new[]
        {
            $"{Project}/media", $"{Project}/files", $"{Project}/files/{_clip1}/media", $"{Project}/files/{_clip1}/content",
            $"{Project}/files/{_clip1}/download", $"{Project}/media/file:{_clip1}/derivatives", $"{Project}/media/file:{_clip1}/filmstrip",
            $"{Project}/media/file:{_clip1}/analysis", $"{Project}/media/derivatives/{Guid.NewGuid()}/content",
            $"{Project}/media/derivatives/{Guid.NewGuid()}/sheet/0/content", $"{Project}/media/bins", $"{Project}/media/annotations",
            "/api/v1/workflows/events",
        };
        using var anonymous = new HttpClient { BaseAddress = new Uri(_server.Handshake.Url) };
        foreach (var path in paths)
        {
            var withBearer = await _bearer.GetAsync(path);
            var bare = await anonymous.GetAsync(path);
            using var wrong = new HttpRequestMessage(HttpMethod.Get, path);
            wrong.Headers.Add("Cookie", $"{UiName}=nope");
            var withWrong = await anonymous.SendAsync(wrong);

            foreach (var response in new[] { withBearer, bare, withWrong })
            {
                await AssertFlat(response, HttpStatusCode.Unauthorized, "unauthorized");
            }
        }
    }

    [Fact]
    public async Task A_file_of_another_project_is_a_flat_404_on_every_route_and_never_its_bytes()
    {
        foreach (var path in new[]
        {
            $"{Project}/files/{_foreign}/media", $"{Project}/files/{_foreign}/content", $"{Project}/files/{_foreign}/download",
            $"{Project}/media/file:{_foreign}/derivatives", $"{Project}/media/file:{_foreign}/filmstrip", $"{Project}/media/file:{_foreign}/analysis",
        })
        {
            var response = await _cookie.GetAsync(path);

            await AssertFlat(response, HttpStatusCode.NotFound, "not_found");
        }

        var head = await _cookie.SendAsync(new HttpRequestMessage(HttpMethod.Head, $"{Project}/files/{_foreign}/media"));
        head.StatusCode.Should().Be(HttpStatusCode.NotFound);
        var bytes = await _cookie.GetAsync($"{Project}/files/{_foreign}/content");
        (await bytes.Content.ReadAsByteArrayAsync()).Should().NotEqual(Content());
        var pool = JsonNode.Parse(await _cookie.GetStringAsync($"{Project}/media"))!.AsArray();
        pool.Select(i => i!["mediaRef"]!.GetValue<string>()).Should().NotContain($"file:{_foreign}");
    }

    [Fact]
    public async Task An_unknown_project_is_a_flat_404_on_every_route()
    {
        var unknown = $"/api/v1/projects/{Guid.NewGuid()}";
        foreach (var path in new[]
        {
            $"{unknown}/media", $"{unknown}/files", $"{unknown}/files/{_clip1}/media", $"{unknown}/media/file:{_clip1}/derivatives",
            $"{unknown}/media/file:{_clip1}/filmstrip", $"{unknown}/media/file:{_clip1}/analysis", $"{unknown}/media/bins", $"{unknown}/media/annotations",
        })
        {
            await AssertFlat(await _cookie.GetAsync(path), HttpStatusCode.NotFound, "not_found");
        }
    }

    [Fact]
    public async Task A_stored_path_that_climbs_out_of_the_project_is_404_path_outside_project()
    {
        File.WriteAllText(Path.Combine(_root, "secret.txt"), "top secret");
        SetPath(_clip1, "../secret.txt");

        foreach (var route in new[] { "media", "content", "download" })
        {
            var response = await _cookie.GetAsync($"{Project}/files/{_clip1}/{route}");

            await AssertFlat(response, HttpStatusCode.NotFound, "path_outside_project");
        }
    }

    [Fact]
    public async Task A_stored_absolute_path_is_404_path_outside_project()
    {
        var outside = Path.Combine(_base, "outside.bin");
        File.WriteAllText(outside, "outside");
        SetPath(_clip1, outside);

        await AssertFlat(await _cookie.GetAsync($"{Project}/files/{_clip1}/media"), HttpStatusCode.NotFound, "path_outside_project");
    }

    [SymlinkFact]
    public async Task A_symlinked_folder_that_leaves_the_project_is_404_path_outside_project()
    {
        var outside = Path.Combine(_base, "elsewhere");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "data.mp4"), "outside bytes");
        Directory.CreateSymbolicLink(Path.Combine(_root, "trip", "escape"), outside);
        SetPath(_clip1, "escape/data.mp4");

        var response = await _cookie.GetAsync($"{Project}/files/{_clip1}/media");

        await AssertFlat(response, HttpStatusCode.NotFound, "path_outside_project");
    }

    [SymlinkFact]
    public async Task A_symlinked_file_that_leaves_the_project_is_404_path_outside_project()
    {
        var outside = Path.Combine(_base, "target.mp4");
        File.WriteAllText(outside, "outside bytes");
        File.CreateSymbolicLink(Path.Combine(_root, "trip", "link.mp4"), outside);
        SetPath(_clip1, "link.mp4");

        var response = await _cookie.GetAsync($"{Project}/files/{_clip1}/media");

        await AssertFlat(response, HttpStatusCode.NotFound, "path_outside_project");
    }

    [Fact]
    public async Task A_missing_file_is_a_flat_404_not_found_and_a_folder_is_never_served()
    {
        File.Delete(Path.Combine(_root, "trip", "clip1.mp4"));
        Directory.CreateDirectory(Path.Combine(_root, "trip", "folder.mp4"));
        SetPath(_clip2, "folder.mp4");

        var missing = await _cookie.GetAsync($"{Project}/files/{_clip1}/media");
        var folder = await _cookie.GetAsync($"{Project}/files/{_clip2}/media");

        await AssertFlat(missing, HttpStatusCode.NotFound, "not_found");
        folder.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [ToolFact("mkfifo")]
    public async Task A_fifo_in_place_of_a_file_is_404_not_regular_file_and_never_blocks()
    {
        var path = Path.Combine(_root, "trip", "clip1.mp4");
        File.Delete(path);
        using (var process = System.Diagnostics.Process.Start("mkfifo", path)!)
        {
            process.WaitForExit();
            process.ExitCode.Should().Be(0);
        }

        var read = _cookie.GetAsync($"{Project}/files/{_clip1}/media");
        var finished = await Task.WhenAny(read, Task.Delay(TimeSpan.FromSeconds(10)));

        finished.Should().BeSameAs(read);
        await AssertFlat(await read, HttpStatusCode.NotFound, "not_regular_file");
    }

    [Fact]
    public async Task Derivatives_filmstrip_bins_and_annotations_answer_empty_in_the_fixture_shape()
    {
        var derivatives = await _cookie.GetAsync($"{Project}/media/file:{_clip1}/derivatives");
        var encoded = await _cookie.GetAsync($"{Project}/media/file%3A{_clip1}/derivatives");
        var filmstrip = await _cookie.GetAsync($"{Project}/media/file:{_clip1}/filmstrip");
        var bins = await _cookie.GetAsync($"{Project}/media/bins");
        var annotations = await _cookie.GetAsync($"{Project}/media/annotations");

        foreach (var response in new[] { derivatives, encoded, filmstrip, bins, annotations })
        {
            response.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        JsonNode.Parse(await derivatives.Content.ReadAsStringAsync())!.ToJsonString().Should().Be(Fixture("media-derivatives.json").ToJsonString());
        JsonNode.Parse(await encoded.Content.ReadAsStringAsync())!.ToJsonString().Should().Be("[]");
        JsonNode.Parse(await filmstrip.Content.ReadAsStringAsync())!.ToJsonString().Should().Be(Fixture("media-filmstrip.json").ToJsonString());
        JsonNode.Parse(await bins.Content.ReadAsStringAsync())!.ToJsonString().Should().Be("[]");
        JsonNode.Parse(await annotations.Content.ReadAsStringAsync())!.ToJsonString().Should().Be("[]");
    }

    [Fact]
    public async Task A_malformed_media_ref_is_a_flat_400_and_an_unknown_one_a_flat_404()
    {
        await AssertFlat(await _cookie.GetAsync($"{Project}/media/not-a-ref/derivatives"), HttpStatusCode.BadRequest, "invalid_request");
        await AssertFlat(await _cookie.GetAsync($"{Project}/media/file:{Guid.NewGuid()}/filmstrip"), HttpStatusCode.NotFound, "not_found");
        await AssertFlat(await _cookie.GetAsync($"{Project}/media/file:{Guid.NewGuid()}/analysis"), HttpStatusCode.NotFound, "not_found");
    }

    [Fact]
    public async Task Derivative_content_and_sheets_are_flat_404_until_they_are_produced()
    {
        var id = Guid.NewGuid();
        foreach (var path in new[] { $"{Project}/media/derivatives/{id}/content", $"{Project}/media/derivatives/{id}/sheet/0/content", $"{Project}/media/derivatives/not-an-id/content" })
        {
            await AssertFlat(await _cookie.GetAsync(path), HttpStatusCode.NotFound, "not_found");
        }

        var head = await _cookie.SendAsync(new HttpRequestMessage(HttpMethod.Head, $"{Project}/media/derivatives/{id}/content"));
        head.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Analysis_is_the_fixture_shape_with_six_kinds_and_transcript_not_applicable()
    {
        var response = await _cookie.GetAsync($"{Project}/media/file:{_clip1}/analysis");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
        var fixture = Fixture("media-analysis.json");
        AssertShape(body, fixture);
        body["mediaRef"]!.GetValue<string>().Should().Be($"file:{_clip1}");
        body["kinds"]!.AsObject().Select(p => p.Key).Should().BeEquivalentTo("silence", "shots", "motion", "transcript", "beats", "events");
        foreach (var (kind, status) in body["kinds"]!.AsObject())
        {
            AssertShape(status!, fixture["kinds"]![kind]!);
        }

        State(body, "transcript").Should().Be("not_applicable");
        body["kinds"]!["transcript"]!["reason"]!.GetValue<string>().Should().NotBeNullOrWhiteSpace();
        State(body, "silence").Should().Be("none");
        State(body, "shots").Should().Be("none");
        State(body, "motion").Should().Be("none");
        State(body, "events").Should().Be("none");
        State(body, "beats").Should().Be("not_applicable");
    }

    [Fact]
    public async Task Analysis_states_follow_the_stored_rows()
    {
        var store = Local;
        var clip = store.ListFiles(Guid.Parse(_projectId)).Single(f => f.Id.ToString("D") == _clip1);
        var stamp = new DateTimeOffset(2026, 3, 4, 5, 6, 7, TimeSpan.Zero);
        store.SaveAnalysis(new AnalysisRecord(clip.Sha256, "shots", "none", "{\"shots\":[]}", null, stamp));
        store.SaveAnalysis(new AnalysisRecord(clip.Sha256, "motion", "none", "{}", FootageErrorCodes.PassFailed, stamp));
        store.SaveAnalysis(new AnalysisRecord(clip.Sha256, "events", "none", "{}", FootageErrorCodes.NotApplicable, stamp));
        store.SetFileState(Guid.Parse(_clip2), FileStates.New);

        var ready = JsonNode.Parse(await _cookie.GetStringAsync($"{Project}/media/file:{_clip1}/analysis"))!;
        var queued = JsonNode.Parse(await _cookie.GetStringAsync($"{Project}/media/file:{_clip2}/analysis"))!;

        State(ready, "shots").Should().Be("ready");
        ready["kinds"]!["shots"]!["updatedAt"]!.GetValue<string>().Should().Be("2026-03-04T05:06:07Z");
        State(ready, "motion").Should().Be("failed");
        ready["kinds"]!["motion"]!["reason"]!.GetValue<string>().Should().NotBeNullOrWhiteSpace();
        State(ready, "events").Should().Be("not_applicable");
        State(ready, "silence").Should().Be("none");
        State(queued, "shots").Should().Be("none");
        State(queued, "motion").Should().Be("none");
        State(queued, "silence").Should().Be("not_applicable");
        State(queued, "transcript").Should().Be("not_applicable");
    }

    [Fact]
    public async Task Analysis_of_audio_and_of_a_file_that_cannot_be_analysed_is_not_applicable_where_it_cannot_apply()
    {
        var audio = JsonNode.Parse(await _cookie.GetStringAsync($"{Project}/media/file:{_song}/analysis"))!;
        var image = JsonNode.Parse(await _cookie.GetStringAsync($"{Project}/media/file:{_pic}/analysis"))!;
        var text = JsonNode.Parse(await _cookie.GetStringAsync($"{Project}/media/file:{_notes}/analysis"))!;

        State(audio, "silence").Should().Be("none");
        State(audio, "beats").Should().Be("none");
        State(audio, "shots").Should().Be("not_applicable");
        State(audio, "motion").Should().Be("not_applicable");
        State(audio, "events").Should().Be("not_applicable");
        foreach (var kind in new[] { "silence", "shots", "motion", "transcript", "beats", "events" })
        {
            State(image, kind).Should().Be("not_applicable");
            State(text, kind).Should().Be("not_applicable");
        }
    }

    [Fact]
    public async Task A_file_whose_probe_failed_reports_failed_not_a_5xx()
    {
        SetProbe(_clip1, "{\"error\":\"FFPROBE_FAILED\"}");
        Local.SetFileState(Guid.Parse(_clip1), FileStates.ProbeFailed);

        var response = await _cookie.GetAsync($"{Project}/media/file:{_clip1}/analysis");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        State(body, "shots").Should().Be("failed");
        State(body, "transcript").Should().Be("not_applicable");
    }

    [Fact]
    public async Task A_derivative_request_is_202_in_the_fixture_shape_and_is_recorded_once_per_source_and_kind()
    {
        var first = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Project}/media/derivatives/request", $"{{\"mediaRef\":\"file:{_clip1}\",\"requestedBy\":\"timeline-open\"}}"));
        var again = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Project}/media/derivatives/request", $"{{\"mediaRef\":\"file:{_clip1}\",\"requestedBy\":\"preview-retry\"}}"));

        first.StatusCode.Should().Be(HttpStatusCode.Accepted);
        again.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var fixture = Fixture("derivatives-request.json");
        var body = JsonNode.Parse(await first.Content.ReadAsStringAsync())!;
        AssertShape(body, fixture);
        body["mediaRef"]!.GetValue<string>().Should().Be($"file:{_clip1}");
        body["kinds"]!.AsArray().Select(k => k!.GetValue<string>()).Should().Equal(fixture["kinds"]!.AsArray().Select(k => k!.GetValue<string>()));
        body["requestedBy"]!.GetValue<string>().Should().Be("timeline-open");
        JsonNode.Parse(await again.Content.ReadAsStringAsync())!["requestedBy"]!.GetValue<string>().Should().Be("preview-retry");
        var rows = RequestRows();
        rows.Should().HaveCount(7);
        rows.Select(r => r.RequestedBy).Distinct().Should().Equal("timeline-open");
        rows.Select(r => r.File).Distinct().Should().Equal(_clip1);
    }

    [Fact]
    public async Task A_derivative_request_for_chosen_kinds_adds_only_the_new_kinds_and_starts_nothing()
    {
        await _cookie.SendAsync(Write(HttpMethod.Post, $"{Project}/media/derivatives/request", $"{{\"mediaRef\":\"file:{_clip1}\",\"kinds\":[\"proxy\"]}}"));

        var response = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Project}/media/derivatives/request", $"{{\"mediaRef\":\"file:{_clip1}\",\"kinds\":[\"proxy\",\"stabilizedProxy\",\"proxy\"],\"cameraProfile\":\"gopro\"}}"));

        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        body["kinds"]!.AsArray().Select(k => k!.GetValue<string>()).Should().Equal("proxy", "stabilizedProxy");
        body["requestedBy"]!.GetValue<string>().Should().Be("editor-open");
        RequestRows().Select(r => r.Kind).Should().BeEquivalentTo("proxy", "stabilizedProxy");
        Directory.Exists(Path.Combine(_root, LocalStore.StateDirectoryName, "cache")).Should().BeFalse();
        Directory.Exists(Path.Combine(_root, "trip", ".reelbolt")).Should().BeFalse();
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"mediaRef\":\"nope\"}")]
    [InlineData("{\"mediaRef\":5}")]
    [InlineData("[1]")]
    [InlineData("not json")]
    public async Task A_derivative_request_without_a_valid_media_ref_is_a_flat_400(string body)
    {
        var response = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Project}/media/derivatives/request", body));

        await AssertFlat(response, HttpStatusCode.BadRequest, "invalid_request");
        RequestRows().Should().BeEmpty();
    }

    [Theory]
    [InlineData("\"kinds\":[\"proxy\",\"bogus\"]")]
    [InlineData("\"kinds\":\"proxy\"")]
    [InlineData("\"kinds\":[5]")]
    [InlineData("\"kinds\":[]")]
    [InlineData("\"requestedBy\":\"has space\"")]
    [InlineData("\"requestedBy\":\"x-xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx\"")]
    public async Task A_derivative_request_with_a_bad_kind_or_requester_is_a_flat_400_and_records_nothing(string field)
    {
        var response = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Project}/media/derivatives/request", $"{{\"mediaRef\":\"file:{_clip1}\",{field}}}"));

        await AssertFlat(response, HttpStatusCode.BadRequest, "invalid_request");
        RequestRows().Should().BeEmpty();
    }

    [Fact]
    public async Task A_derivative_request_for_a_file_of_another_project_or_an_unknown_one_is_a_flat_404_and_records_nothing()
    {
        var foreign = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Project}/media/derivatives/request", $"{{\"mediaRef\":\"file:{_foreign}\"}}"));
        var unknown = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Project}/media/derivatives/request", $"{{\"mediaRef\":\"file:{Guid.NewGuid()}\"}}"));
        var noProject = await _cookie.SendAsync(Write(HttpMethod.Post, $"/api/v1/projects/{Guid.NewGuid()}/media/derivatives/request", $"{{\"mediaRef\":\"file:{_clip1}\"}}"));

        await AssertFlat(foreign, HttpStatusCode.NotFound, "not_found");
        await AssertFlat(unknown, HttpStatusCode.NotFound, "not_found");
        await AssertFlat(noProject, HttpStatusCode.NotFound, "not_found");
        RequestRows().Should().BeEmpty();
    }

    [Fact]
    public async Task A_derivative_request_needs_the_cookie_a_same_origin_and_json()
    {
        var path = $"{Project}/media/derivatives/request";
        var body = $"{{\"mediaRef\":\"file:{_clip1}\"}}";
        var bearer = Write(HttpMethod.Post, path, body);
        var crossOrigin = Write(HttpMethod.Post, path, body, "http://evil.example");
        var noOrigin = Write(HttpMethod.Post, path, body, null);
        var plain = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(body, Encoding.UTF8, "text/plain") };
        plain.Headers.Add("Origin", _server.Handshake.Url);

        await AssertFlat(await _bearer.SendAsync(bearer), HttpStatusCode.Unauthorized, "unauthorized");
        await AssertFlat(await _cookie.SendAsync(crossOrigin), HttpStatusCode.Forbidden, "forbidden_origin");
        await AssertFlat(await _cookie.SendAsync(noOrigin), HttpStatusCode.Forbidden, "forbidden_origin");
        await AssertFlat(await _cookie.SendAsync(plain), HttpStatusCode.Forbidden, "forbidden_origin");
        RequestRows().Should().BeEmpty();
    }

    [Fact]
    public async Task Everything_else_the_editor_calls_stays_not_available_locally()
    {
        var put = await _cookie.SendAsync(Write(HttpMethod.Put, $"{Project}/media/bins", "[]"));
        var post = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Project}/media/file:{_clip1}/analysis", "{}"));
        var objects = await _cookie.GetAsync($"{Project}/media/file:{_clip1}/objects");
        var slot = await _cookie.GetAsync($"{Project}/media/file:{_clip1}/analysis/shots");

        await AssertFlat(put, HttpStatusCode.NotFound, "not_available_locally");
        await AssertFlat(post, HttpStatusCode.NotFound, "not_available_locally");
        await AssertFlat(objects, HttpStatusCode.NotFound, "not_available_locally");
        await AssertFlat(slot, HttpStatusCode.NotFound, "not_available_locally");
    }

    [Fact]
    public async Task The_event_stream_is_an_open_text_event_stream_with_only_comments_and_a_keep_alive_every_15_seconds()
    {
        using var response = await _cookie.GetAsync("/api/v1/workflows/events", HttpCompletionOption.ResponseHeadersRead);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync());

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be("text/event-stream");
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        response.Headers.Contains("Access-Control-Allow-Origin").Should().BeFalse();
        (await ReadLineAsync(reader)).Should().StartWith(":");
        (await ReadLineAsync(reader)).Should().BeEmpty();

        await _clock.WhenPendingAsync(1);
        _clock.Advance(TimeSpan.FromSeconds(14));
        _clock.Pending.Should().Be(1);
        _clock.Advance(TimeSpan.FromSeconds(1));
        (await ReadLineAsync(reader)).Should().StartWith(":");
        (await ReadLineAsync(reader)).Should().BeEmpty();
        await _clock.WhenPendingAsync(1);
        _clock.Advance(TimeSpan.FromSeconds(15));
        (await ReadLineAsync(reader)).Should().StartWith(":");
    }

    [Fact]
    public async Task The_event_stream_serves_at_most_eight_at_once_and_frees_a_slot_when_one_closes()
    {
        var streams = new List<HttpResponseMessage>();
        for (var index = 0; index < 8; index++)
        {
            var open = await _cookie.GetAsync("/api/v1/workflows/events", HttpCompletionOption.ResponseHeadersRead);
            open.StatusCode.Should().Be(HttpStatusCode.OK);
            streams.Add(open);
        }

        await WhenOpenAsync(8);

        var ninth = await _cookie.GetAsync("/api/v1/workflows/events");

        await AssertFlat(ninth, HttpStatusCode.TooManyRequests, "too_many_streams");
        streams[0].Dispose();
        await WhenOpenAsync(7);
        using var tenth = await _cookie.GetAsync("/api/v1/workflows/events", HttpCompletionOption.ResponseHeadersRead);
        tenth.StatusCode.Should().Be(HttpStatusCode.OK);
        streams.ForEach(s => s.Dispose());
    }

    [Fact]
    public async Task Closing_the_engine_ends_open_streams_and_returns()
    {
        var one = await _cookie.GetAsync("/api/v1/workflows/events", HttpCompletionOption.ResponseHeadersRead);
        var two = await _cookie.GetAsync("/api/v1/workflows/events", HttpCompletionOption.ResponseHeadersRead);
        using var readerOne = new StreamReader(await one.Content.ReadAsStreamAsync());
        using var readerTwo = new StreamReader(await two.Content.ReadAsStreamAsync());
        await ReadLineAsync(readerOne);
        await ReadLineAsync(readerTwo);
        await WhenOpenAsync(2);

        var closing = _server.DisposeAsync().AsTask();

        await closing.WaitAsync(TimeSpan.FromSeconds(20));
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (await readerOne.ReadLineAsync(cancel.Token) is not null)
        {
        }

        while (await readerTwo.ReadLineAsync(cancel.Token) is not null)
        {
        }

        _server = await LocalEngineServer.StartAsync(_root, 0, new FixtureProbe(), CancellationToken.None);
    }

    private static async Task<string> ReadLineAsync(StreamReader reader)
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        return await reader.ReadLineAsync(cancel.Token) ?? throw new InvalidOperationException("The stream ended.");
    }

    private void OnOpen(int count)
    {
        List<TaskCompletionSource> reached;
        lock (_gate)
        {
            _open = count;
            reached = _countWaiters.Where(w => w.Count == count).Select(w => w.Source).ToList();
            _countWaiters.RemoveAll(w => w.Count == count);
        }

        reached.ForEach(s => s.TrySetResult());
    }

    private Task WhenOpenAsync(int count)
    {
        lock (_gate)
        {
            if (_open == count)
            {
                return Task.CompletedTask;
            }

            var source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _countWaiters.Add((count, source));
            return source.Task.WaitAsync(TimeSpan.FromSeconds(20));
        }
    }

    private static string State(JsonNode body, string kind) => body["kinds"]![kind]!["state"]!.GetValue<string>();

    private static readonly byte[] Mp4Head = [0, 0, 0, 0x18, 0x66, 0x74, 0x79, 0x70, 0x6D, 0x70, 0x34, 0x32];

    private static byte[] Content(int seed = 0, byte[]? head = null)
    {
        var start = head ?? Mp4Head;
        return [.. start, .. Enumerable.Range(start.Length, Size - start.Length).Select(i => (byte)((i + seed) % 251))];
    }

    private static byte[] HeadFor(string name) => Path.GetExtension(name) switch
    {
        ".webm" => [0x1A, 0x45, 0xDF, 0xA3],
        ".mp3" => "ID3\u0003\0\0\0"u8.ToArray(),
        ".wav" => "RIFF\0\0\0\0WAVEfmt "u8.ToArray(),
        ".png" => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A],
        ".jpg" => [0xFF, 0xD8, 0xFF, 0xE0],
        ".gif" => "GIF89a"u8.ToArray(),
        ".webp" => "RIFF\0\0\0\0WEBPVP8 "u8.ToArray(),
        ".avif" => "\0\0\0\u0018ftypavif"u8.ToArray(),
        ".bmp" => [0x42, 0x4D, 0, 0, 0, 0, 0, 0, 0, 0, 0x36, 0, 0, 0, 0x28, 0, 0, 0],
        _ => Mp4Head,
    };

    private void SetProbe(string fileId, string json) => Execute("UPDATE files SET probe_json = $v WHERE id = $id", json, fileId);

    private void SetPath(string fileId, string relPath) => Execute("UPDATE files SET rel_path = $v WHERE id = $id", relPath, fileId);

    private void Execute(string sql, string value, string id)
    {
        using var connection = Local.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$v", value);
        command.Parameters.AddWithValue("$id", id);
        command.ExecuteNonQuery();
    }

    private List<(string File, string Kind, string RequestedBy)> RequestRows()
    {
        using var connection = Local.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT file_id, kind, requested_by FROM derivative_requests ORDER BY file_id, kind";
        using var reader = command.ExecuteReader();
        var rows = new List<(string, string, string)>();
        while (reader.Read())
        {
            rows.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2)));
        }

        return rows;
    }

    private HttpRequestMessage Write(HttpMethod method, string path, string body, string? origin = "self")
    {
        var request = new HttpRequestMessage(method, path) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        if (origin is not null)
        {
            request.Headers.Add("Origin", origin == "self" ? _server.Handshake.Url : origin);
        }

        return request;
    }

    private static async Task AssertFlat(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        response.StatusCode.Should().Be(status);
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
        body.ContainsKey("error").Should().BeFalse();
        body["code"]!.GetValue<string>().Should().Be(code);
        body["message"]!.GetValue<string>().Should().NotBeNullOrWhiteSpace();
    }

    private static void AssertShape(JsonNode body, JsonNode fixture)
    {
        body.GetValueKind().Should().Be(fixture.GetValueKind());
        if (body is not JsonObject bodyObject || fixture is not JsonObject fixtureObject)
        {
            return;
        }

        foreach (var key in fixtureObject.Select(p => p.Key))
        {
            bodyObject.ContainsKey(key).Should().BeTrue($"the fixture key '{key}' must be answered");
        }

        foreach (var (key, value) in bodyObject)
        {
            fixtureObject.ContainsKey(key).Should().BeTrue($"the answer key '{key}' is not in the fixture");
            var expected = fixtureObject[key];
            if (value is null || expected is null)
            {
                continue;
            }

            if (value is JsonArray array && expected is JsonArray expectedArray)
            {
                if (array.Count > 0 && expectedArray.Count > 0)
                {
                    AssertShape(array[0]!, expectedArray[0]!);
                }

                continue;
            }

            AssertShape(value, expected);
        }
    }

    private static JsonNode Fixture(string name) =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(RepositoryRoot(), "web", "lib", "editing", "local", "__fixtures__", "contract", name)))!;

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "docs", "design", "local-editor-contract.md")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new DirectoryNotFoundException("repository root");
    }

    private sealed class FixtureProbe : IFootageProbe
    {
        public Task<FootageProbeOutcome> ProbeAsync(string path, CancellationToken cancellationToken)
        {
            var name = Path.GetFileName(path);
            const string Video = "\"durationSec\":2,\"fpsNum\":30,\"fpsDen\":1,\"width\":320,\"height\":180,\"videoCodec\":\"h264\",\"container\":\"mov,mp4,m4a,3gp,3g2,mj2\",\"bitrateBps\":120000";
            return Task.FromResult(name switch
            {
                "clip1.mp4" => new FootageProbeOutcome(true, null, "{" + Video + ",\"audioCodec\":\"aac\",\"audioChannels\":1,\"audioSampleRateHz\":44100,\"hasAudio\":true}", true, true),
                "song.mp3" => new FootageProbeOutcome(true, null, "{\"durationSec\":3,\"audioCodec\":\"mp3\",\"audioChannels\":2,\"audioSampleRateHz\":44100,\"hasAudio\":true}", false, true),
                _ => new FootageProbeOutcome(true, null, "{" + Video + ",\"audioCodec\":null,\"audioChannels\":null,\"audioSampleRateHz\":null,\"hasAudio\":false}", true, false),
            });
        }
    }
}
