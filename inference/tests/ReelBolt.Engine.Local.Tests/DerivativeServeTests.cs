using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using ReelBolt.Engine.Host.Local;
using Xunit;

namespace ReelBolt.Engine.Local.Tests;

public sealed class DerivativeServeTests : IAsyncLifetime
{
    private const string UiName = "reelbolt_engine_token";
    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(2);

    private readonly string _base = Path.Combine(Path.GetTempPath(), "reelbolt-derivatives-" + Guid.NewGuid().ToString("N"));
    private string _root = null!;
    private string _ui = null!;
    private LocalEngineServer? _server;
    private HttpClient _cookie = null!;
    private string _projectId = null!;

    private string Project => $"/api/v1/projects/{_projectId}";

    public async Task InitializeAsync()
    {
        _root = Path.Combine(_base, "root");
        _ui = Path.Combine(_base, "export");
        Directory.CreateDirectory(Path.Combine(_ui, "editor", "local"));
        await File.WriteAllTextAsync(Path.Combine(_ui, "editor", "local", "index.html"), "<html></html>");
        Directory.CreateDirectory(Path.Combine(_root, "trip"));
    }

    public async Task DisposeAsync()
    {
        await StopAsync();
        SqliteConnection.ClearAllPools();
        Directory.Delete(_base, recursive: true);
    }

    [ToolFact("ffmpeg", "ffprobe")]
    public async Task Every_kind_of_file_ends_each_derivative_in_ready_or_a_named_state_within_two_minutes()
    {
        var folder = Path.Combine(_root, "trip");
        await Ffmpeg("-f", "lavfi", "-i", "testsrc=size=640x360:rate=25:duration=3", "-f", "lavfi", "-i", "sine=frequency=440:duration=3", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-c:a", "aac", "-shortest", Path.Combine(folder, "clip.mp4"));
        await Ffmpeg("-f", "lavfi", "-i", "testsrc=size=640x360:rate=25:duration=3", "-c:v", "libx264", "-pix_fmt", "yuv420p10le", "-color_primaries", "bt2020", "-color_trc", "arib-std-b67", "-colorspace", "bt2020nc", Path.Combine(folder, "hdr.mp4"));
        await Ffmpeg("-f", "lavfi", "-i", "testsrc=size=320x240:rate=25:duration=3", "-f", "lavfi", "-i", "sine=frequency=330:duration=3", "-c:v", "mpeg4", "-c:a", "pcm_s16le", "-shortest", Path.Combine(folder, "odd.avi"));
        await Ffmpeg("-f", "lavfi", "-i", "sine=frequency=220:duration=3", Path.Combine(folder, "song.wav"));
        await Ffmpeg("-f", "lavfi", "-i", "testsrc=size=64x64:rate=1:duration=1", "-frames:v", "1", Path.Combine(folder, "pic.png"));
        await StartAsync();
        var ids = await FileIds();

        var begun = DateTime.UtcNow;
        foreach (var id in ids.Values)
        {
            (await _cookie.SendAsync(Post($"{Project}/media/derivatives/request", $"{{\"mediaRef\":\"file:{id}\",\"kinds\":[\"proxy\",\"waveformPeaks\",\"filmstrip\"],\"requestedBy\":\"timeline-open\"}}"))).StatusCode.Should().Be(HttpStatusCode.Accepted);
        }

        var states = new Dictionary<string, JsonNode>();
        foreach (var (name, id) in ids)
        {
            states[name] = await SettledStates(id);
        }

        (DateTime.UtcNow - begun).Should().BeLessThan(Limit);
        foreach (var name in new[] { "clip.mp4", "hdr.mp4", "odd.avi" })
        {
            State(states[name], "proxy").Should().Be("ready", name);
            State(states[name], "filmstrip").Should().Be("ready", name);
        }

        State(states["clip.mp4"], "waveformPeaks").Should().Be("ready");
        State(states["odd.avi"], "waveformPeaks").Should().Be("ready");
        State(states["hdr.mp4"], "waveformPeaks").Should().Be("not_needed");
        Code(states["hdr.mp4"], "waveformPeaks").Should().Be("NO_AUDIO_STREAM");
        State(states["song.wav"], "waveformPeaks").Should().Be("ready");
        Code(states["song.wav"], "proxy").Should().Be("NO_VIDEO_STREAM");
        Code(states["song.wav"], "filmstrip").Should().Be("NO_VIDEO_STREAM");
        foreach (var kind in new[] { "proxy", "waveformPeaks", "filmstrip" })
        {
            Code(states["pic.png"], kind).Should().Be("STILL_IMAGE");
        }
    }

    [ToolFact("ffmpeg", "ffprobe")]
    public async Task The_proxy_plays_by_range_is_a_small_h264_file_and_the_waveform_and_filmstrip_are_served()
    {
        var clip = Path.Combine(_root, "trip", "clip.mp4");
        await Ffmpeg("-f", "lavfi", "-i", "testsrc=size=1280x720:rate=25:duration=3", "-f", "lavfi", "-i", "sine=frequency=440:duration=3", "-c:v", "libx264", "-pix_fmt", "yuv420p10le", "-c:a", "aac", "-shortest", clip);
        await StartAsync();
        var id = (await FileIds())["clip.mp4"];
        await Request(id);
        await SettledStates(id);

        var rows = JsonNode.Parse(await _cookie.GetStringAsync($"{Project}/media/file:{id}/derivatives"))!.AsArray();
        var proxy = rows.Single(r => r!["kind"]!.GetValue<string>() == "proxy")!;
        var proxyUrl = proxy["contentUrl"]!.GetValue<string>();
        var whole = await _cookie.GetAsync(proxyUrl);
        var ranged = await _cookie.SendAsync(new HttpRequestMessage(HttpMethod.Get, proxyUrl) { Headers = { Range = new RangeHeaderValue(0, 99) } });
        var head = await _cookie.SendAsync(new HttpRequestMessage(HttpMethod.Head, proxyUrl));

        whole.StatusCode.Should().Be(HttpStatusCode.OK);
        whole.Content.Headers.ContentType!.MediaType.Should().Be("video/mp4");
        ranged.StatusCode.Should().Be(HttpStatusCode.PartialContent);
        (await ranged.Content.ReadAsByteArrayAsync()).Should().HaveCount(100);
        head.StatusCode.Should().Be(HttpStatusCode.OK);
        var proxyPath = Path.Combine(_base, "proxy.mp4");
        await File.WriteAllBytesAsync(proxyPath, await whole.Content.ReadAsByteArrayAsync());
        var facts = await Ffprobe(proxyPath);
        facts.Should().Contain("codec_name=h264").And.Contain("pix_fmt=yuv420p");
        proxy["height"]!.GetValue<int>().Should().BeGreaterThan(0);
        new FileInfo(proxyPath).Length.Should().BeLessThan(new FileInfo(clip).Length * 2);

        var peaks = rows.Where(r => r!["kind"]!.GetValue<string>() == "waveformPeaks").ToList();
        peaks.Should().HaveCount(3);
        foreach (var peak in peaks)
        {
            var bytes = await _cookie.GetByteArrayAsync(peak!["contentUrl"]!.GetValue<string>());
            bytes.Length.Should().Be(peak["sizeBytes"]!.GetValue<int>()).And.BeGreaterThan(0);
        }

        var filmstrip = JsonNode.Parse(await _cookie.GetStringAsync($"{Project}/media/file:{id}/filmstrip"))!["filmstrip"]!["densities"]!.AsArray();
        filmstrip.Should().NotBeEmpty();
        var first = filmstrip[0]!;
        first["densitySec"]!.GetValue<int>().Should().Be(1);
        first["thumbWidth"]!.GetValue<int>().Should().BeGreaterThan(0);
        var sheet = first["sheets"]![0]!;
        sheet["thumbCount"]!.GetValue<int>().Should().BeGreaterThan(0);
        var image = await _cookie.GetAsync(sheet["contentUrl"]!.GetValue<string>());
        image.StatusCode.Should().Be(HttpStatusCode.OK);
        image.Content.Headers.ContentType!.MediaType.Should().Be("image/jpeg");
        (await image.Content.ReadAsByteArrayAsync()).Take(2).Should().Equal(0xFF, 0xD8);
    }

    [ToolFact("ffmpeg", "ffprobe")]
    public async Task A_restart_reuses_the_copies_and_a_changed_file_is_made_again()
    {
        var clip = Path.Combine(_root, "trip", "clip.mp4");
        await Ffmpeg("-f", "lavfi", "-i", "testsrc=size=320x240:rate=25:duration=2", "-c:v", "libx264", "-pix_fmt", "yuv420p", clip);
        await StartAsync();
        var id = (await FileIds())["clip.mp4"];
        await Request(id);
        var firstStates = await SettledStates(id);
        var proxyFile = Directory.GetFiles(Path.Combine(_root, LocalStore.StateDirectoryName, "derivatives"), "proxy.mp4", SearchOption.AllDirectories).Single();
        var madeAt = File.GetLastWriteTimeUtc(proxyFile);
        var madeBytes = new FileInfo(proxyFile).Length;

        await StopAsync();
        await Task.Delay(50);
        await StartAsync();
        await Request(id);
        var reused = JsonNode.Parse(await _cookie.GetStringAsync($"{Project}/media/file:{id}/derivatives/state"))!;

        State(reused, "proxy").Should().Be("ready");
        reused["kinds"]!["proxy"]!["updatedAt"]!.GetValue<string>().Should().Be(firstStates["kinds"]!["proxy"]!["updatedAt"]!.GetValue<string>());
        File.GetLastWriteTimeUtc(proxyFile).Should().Be(madeAt);

        await StopAsync();
        File.Delete(clip);
        await Ffmpeg("-f", "lavfi", "-i", "testsrc2=size=480x270:rate=25:duration=4", "-c:v", "libx264", "-pix_fmt", "yuv420p", clip);
        await StartAsync();
        var newId = (await FileIds())["clip.mp4"];
        await Request(newId);
        await SettledStates(newId);

        var rebuilt = Directory.GetFiles(Path.Combine(_root, LocalStore.StateDirectoryName, "derivatives"), "proxy.mp4", SearchOption.AllDirectories).Single();
        new FileInfo(rebuilt).Length.Should().NotBe(madeBytes);
    }

    [ToolFact("ffmpeg", "ffprobe")]
    public async Task A_deleted_file_has_its_copies_removed_and_answers_a_named_not_found()
    {
        var clip = Path.Combine(_root, "trip", "clip.mp4");
        await Ffmpeg("-f", "lavfi", "-i", "testsrc=size=320x240:rate=25:duration=2", "-c:v", "libx264", "-pix_fmt", "yuv420p", clip);
        await StartAsync();
        var id = (await FileIds())["clip.mp4"];
        await Request(id);
        await SettledStates(id);
        var library = Path.Combine(_root, LocalStore.StateDirectoryName, "derivatives");
        Directory.GetFiles(library, "proxy.mp4", SearchOption.AllDirectories).Should().HaveCount(1);

        await StopAsync();
        File.Delete(clip);
        await StartAsync();

        Directory.GetFiles(library, "*", SearchOption.AllDirectories).Should().BeEmpty();
        var state = await _cookie.GetAsync($"{Project}/media/file:{id}/derivatives/state");
        state.StatusCode.Should().Be(HttpStatusCode.NotFound);
        JsonNode.Parse(await state.Content.ReadAsStringAsync())!["code"]!.GetValue<string>().Should().Be("not_found");
    }

    [ToolFact("ffmpeg", "ffprobe")]
    public async Task A_file_ffmpeg_cannot_read_ends_in_a_named_failure_not_in_waiting()
    {
        await File.WriteAllBytesAsync(Path.Combine(_root, "trip", "broken.mp4"), new byte[2048]);
        await StartAsync();
        var id = (await FileIds())["broken.mp4"];

        await Request(id);
        var states = await SettledStates(id);

        State(states, "proxy").Should().Be("failed");
        Code(states, "proxy").Should().StartWith("DERIVATIVE_");
        states["kinds"]!["proxy"]!["message"]!.GetValue<string>().Should().NotBeNullOrWhiteSpace();
    }

    private async Task StartAsync()
    {
        _server = await LocalEngineServer.StartAsync(_root, 0, new FfprobeFootageProbe(), CancellationToken.None, TextWriter.Null, uiDirectory: _ui);
        _cookie = new HttpClient(new HttpClientHandler { UseCookies = false }) { BaseAddress = new Uri(_server.Handshake.Url), Timeout = TimeSpan.FromSeconds(60) };
        _cookie.DefaultRequestHeaders.Add("Cookie", $"{UiName}={_server.UiCookieValue}");
        using var bearer = new HttpClient { BaseAddress = new Uri(_server.Handshake.Url) };
        bearer.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _server.Handshake.Token);
        var projects = JsonNode.Parse(await bearer.GetStringAsync("/api/public/v1/projects"))!["data"]!.AsArray();
        _projectId = projects.Single(p => p!["name"]!.GetValue<string>() == "trip")!["id"]!.GetValue<string>();
    }

    private async Task StopAsync()
    {
        _cookie?.Dispose();
        if (_server is not null)
        {
            await _server.DisposeAsync();
            _server = null;
        }

        SqliteConnection.ClearAllPools();
    }

    private async Task<Dictionary<string, string>> FileIds()
    {
        var files = JsonNode.Parse(await _cookie.GetStringAsync($"{Project}/files"))!.AsArray();
        return files.ToDictionary(f => f!["fileName"]!.GetValue<string>(), f => f!["id"]!.GetValue<string>());
    }

    private async Task Request(string id) =>
        (await _cookie.SendAsync(Post($"{Project}/media/derivatives/request", $"{{\"mediaRef\":\"file:{id}\",\"kinds\":[\"proxy\",\"waveformPeaks\",\"filmstrip\"],\"requestedBy\":\"timeline-open\"}}"))).StatusCode.Should().Be(HttpStatusCode.Accepted);

    private async Task<JsonNode> SettledStates(string id)
    {
        var deadline = DateTime.UtcNow + Limit;
        while (DateTime.UtcNow < deadline)
        {
            var body = JsonNode.Parse(await _cookie.GetStringAsync($"{Project}/media/file:{id}/derivatives/state"))!;
            if (body["kinds"]!.AsObject().All(kind => kind.Value!["state"]!.GetValue<string>() is "ready" or "failed" or "not_needed"))
            {
                return body;
            }

            await Task.Delay(100);
        }

        throw new TimeoutException("a derivative stayed pending or running");
    }

    private static string State(JsonNode states, string kind) => states["kinds"]![kind]!["state"]!.GetValue<string>();

    private static string? Code(JsonNode states, string kind) => states["kinds"]![kind]!["code"]?.GetValue<string>();

    private HttpRequestMessage Post(string url, string body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };
        request.Headers.Add("Origin", _server!.Handshake.Url);
        return request;
    }

    private static async Task Ffmpeg(params string[] arguments)
    {
        var info = new ProcessStartInfo("ffmpeg") { RedirectStandardError = true };
        foreach (var argument in new[] { "-v", "error", "-y" }.Concat(arguments))
        {
            info.ArgumentList.Add(argument);
        }

        using var process = Process.Start(info)!;
        var errors = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        process.ExitCode.Should().Be(0, errors);
    }

    private static async Task<string> Ffprobe(string path)
    {
        var info = new ProcessStartInfo("ffprobe") { RedirectStandardOutput = true };
        foreach (var argument in new[] { "-v", "error", "-select_streams", "v:0", "-show_entries", "stream=codec_name,pix_fmt", "-of", "default=nw=1", path })
        {
            info.ArgumentList.Add(argument);
        }

        using var process = Process.Start(info)!;
        var output = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        return output;
    }
}
