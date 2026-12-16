using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ReelBolt.Engine.Host.Local;
using ReelBolt.Engine.Local.Bridge;
using ReelBolt.Shared.Inference;
using Xunit;

namespace ReelBolt.Engine.Local.Tests;

public sealed class AiImageServeTests : IAsyncLifetime
{
    private const string UiName = "reelbolt_engine_token";
    private const string FakeKey = "test-not-a-key";
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4];
    private static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3, 4];
    private readonly string _base = Path.Combine(Path.GetTempPath(), "reelbolt-ai-image-" + Guid.NewGuid().ToString("N"));
    private readonly List<FakeBroker> _fakes = [];
    private LocalEngineServer? _server;
    private HttpClient _cookie = null!;
    private string _root = null!;
    private string _project = null!;

    private string Ai => $"/api/v1/projects/{_project}/local/ai";

    public Task InitializeAsync()
    {
        _root = Path.Combine(_base, "root");
        Directory.CreateDirectory(Path.Combine(_base, "export", "editor", "local"));
        File.WriteAllText(Path.Combine(_base, "export", "editor", "local", "index.html"), "<html></html>");
        Directory.CreateDirectory(Path.Combine(_root, "trip"));
        File.WriteAllBytes(Path.Combine(_root, "trip", "clip.mp4"), new byte[1000]);
        File.WriteAllBytes(Path.Combine(_root, "trip", "pic.png"), Png);
        File.WriteAllBytes(Path.Combine(_root, "trip", "fake.png"), Encoding.ASCII.GetBytes("this is not a picture"));
        var big = new byte[13 * 1024 * 1024];
        Png.CopyTo(big, 0);
        File.WriteAllBytes(Path.Combine(_root, "trip", "big.png"), big);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        if (_server is not null)
        {
            await _server.DisposeAsync();
        }

        foreach (var fake in _fakes)
        {
            await fake.DisposeAsync();
        }

        SqliteConnection.ClearAllPools();
        Directory.Delete(_base, recursive: true);
    }

    [Fact]
    public void The_configuration_document_accepts_an_image_section_and_names_its_feature()
    {
        var config = AiConfig.Parse("""{"image":{"mode":"key","capUsd":1,"provider":{"kind":"fal","endpoint":"https://queue.fal.example/","model":"fal-ai/test","apiKey":"test-not-a-key"}}}""");

        config.Image.Provider!.Kind.Should().Be("fal");
        config.Image.CapUsd.Should().Be(1m);
        AiCapabilityIds.All.Should().Contain("image");
        AiCapabilityIds.IsKnown("image").Should().BeTrue();
        AiCapabilityIds.FeatureOf("image").Should().Be("image-generation");
        Code("""{"image":{"mode":"key","provider":{"kind":"minimax","endpoint":"https://a.example/","model":"m","apiKey":"k"}}}""").Should().Be("ai_provider_kind_invalid");
        Code("""{"image":{"mode":"key","provider":{"kind":"fal","endpoint":"https://a.example/","apiKey":"k"}}}""").Should().Be("ai_model_invalid");
        Code("""{"image":{"mode":"key","provider":{"kind":"fal","endpoint":"https://a.example/","model":"m"}}}""").Should().Be("ai_key_missing");
        Code("""{"image":{"mode":"key","capUsd":5000}}""").Should().Be("ai_cap_invalid");
    }

    [Fact]
    public async Task Without_setup_the_image_feature_is_unavailable_and_every_action_is_a_named_refusal()
    {
        await StartAsync(AiConfig.Empty);

        var caps = Json(await _cookie.GetAsync("/api/v1/local/capabilities"))["features"]!["image-generation"]!;
        var status = Json(await _cookie.GetAsync($"{Ai}/image"));
        var start = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/image/start", Start("a fox", "provider-usd", "0")));

        caps["available"]!.GetValue<bool>().Should().BeFalse();
        caps["reason"]!.GetValue<string>().Should().Be(Fixture("capabilities.ai-image-unavailable.json")["image-generation"]!["reason"]!.GetValue<string>());
        Keys(caps).Should().BeEquivalentTo(Keys(Fixture("capabilities.ai-image-unavailable.json")["image-generation"]!));
        status["available"]!.GetValue<bool>().Should().BeFalse();
        status["aspectRatios"].Should().BeNull();
        await ExpectRefusal(start, "ai_not_configured");
    }

    [Fact]
    public async Task Own_key_generate_asks_consent_names_the_vendor_and_stores_a_png_project_file()
    {
        var provider = new FakeProvider(Png);
        await StartAsync(AiConfig.Parse(Config("https://api.example.test/v1", "gpt-image-1", 5m)), provider);
        var body = Start("a fox", "provider-usd", "0.04");

        var before = Json(await _cookie.GetAsync($"{Ai}/image"));
        var refused = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/image/start", body));
        var refusedText = await refused.Content.ReadAsStringAsync();
        var consented = Json(await _cookie.SendAsync(Write(HttpMethod.Put, $"{Ai}/image/consent")));

        Keys(before).Should().BeEquivalentTo(Keys(Fixture("ai-image-status.json")));
        before["providerHost"]!.GetValue<string>().Should().Be("api.example.test");
        before["aspectRatios"].Should().BeNull();
        await ExpectRefusal(refused, "ai_consent_required", refusedText);
        refusedText.Should().Contain("api.example.test").And.Contain("picture");
        consented["consent"]!.GetValue<bool>().Should().BeTrue();
        provider.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task An_unpriced_model_has_no_estimate_a_cap_refuses_it_and_without_a_cap_it_still_never_starts()
    {
        var provider = new FakeProvider(Png);
        await StartAsync(AiConfig.Parse(Config("https://api.example.test/v1", "gpt-image-1", 0.5m)), provider);
        (await _cookie.SendAsync(Write(HttpMethod.Put, $"{Ai}/image/consent"))).EnsureSuccessStatusCode();

        var capped = Json(await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/image/estimate", """{"params":{"mode":"generate","prompt":"a fox"}}""")));

        capped["affordable"]!.GetValue<bool>().Should().BeFalse();
        capped["code"]!.GetValue<string>().Should().Be("ai_price_unavailable");
        await StopAsync();

        await StartAsync(AiConfig.Parse(Config("https://api.example.test/v1", "gpt-image-1", null)), provider);
        (await _cookie.SendAsync(Write(HttpMethod.Put, $"{Ai}/image/consent"))).EnsureSuccessStatusCode();
        var open = Json(await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/image/estimate", """{"params":{"mode":"generate","prompt":"a fox"}}""")));

        Keys(open).Should().BeEquivalentTo(Keys(Fixture("ai-image-estimate-unpriced.json")));
        open["estimate"]!["high"].Should().BeNull();
        open["affordable"]!.GetValue<bool>().Should().BeFalse();
        open["code"]!.GetValue<string>().Should().Be("ai_price_unavailable");
        open["message"]!.GetValue<string>().Should().Be(Fixture("ai-image-estimate-unpriced.json")["message"]!.GetValue<string>());
        var start = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/image/start", Start("a fox", "provider-usd", "0")));
        start.StatusCode.Should().Be(HttpStatusCode.Conflict);
        Json(start)["code"]!.GetValue<string>().Should().Be("ai_price_unavailable");
        provider.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task A_loopback_provider_is_free_and_generate_stores_generated_image_png_and_requires_acceptance()
    {
        var provider = new FakeProvider(Png);
        await StartAsync(AiConfig.Parse(Config("http://127.0.0.1:9/v1", "local-model", 0.5m)), provider);
        (await _cookie.SendAsync(Write(HttpMethod.Put, $"{Ai}/image/consent"))).EnsureSuccessStatusCode();

        var estimate = Json(await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/image/estimate", """{"params":{"mode":"generate","prompt":"a fox","aspectRatio":"16:9"}}""")));
        var notAccepted = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/image/start", """{"params":{"mode":"generate","prompt":"a fox"}}"""));
        var started = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/image/start", Start("a fox", "provider-usd", "0")));

        estimate["estimate"]!["high"]!.GetValue<decimal>().Should().Be(0m);
        await ExpectRefusal(notAccepted, "ai_estimate_not_accepted");
        started.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var job = await WaitAsync(Json(started)["jobId"]!.GetValue<string>());
        Keys(job).Should().BeEquivalentTo(Keys(Fixture("ai-image-job.json")));
        job["state"]!.GetValue<string>().Should().Be("succeeded");
        job["capability"]!.GetValue<string>().Should().Be("image");
        var stored = Directory.GetFiles(Path.Combine(_root, "trip", "AI"), "generated-image-*.png").Single();
        File.ReadAllBytes(stored).Should().Equal(Png);
        provider.Requests.Should().ContainSingle().Which.Path.Should().EndWith("/images/generations");
    }

    [Fact]
    public async Task A_jpeg_result_is_stored_with_a_jpg_extension_by_sniff()
    {
        var provider = new FakeProvider(Jpeg);
        await StartAsync(AiConfig.Parse(Config("http://127.0.0.1:9/v1", "local-model", null)), provider);
        (await _cookie.SendAsync(Write(HttpMethod.Put, $"{Ai}/image/consent"))).EnsureSuccessStatusCode();

        var started = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/image/start", Start("a fox", "provider-usd", "0")));
        var job = await WaitAsync(Json(started)["jobId"]!.GetValue<string>());

        job["state"]!.GetValue<string>().Should().Be("succeeded");
        Directory.GetFiles(Path.Combine(_root, "trip", "AI"), "generated-image-*.jpg").Should().ContainSingle();
    }

    private static readonly byte[] Webp = [.. "RIFF"u8.ToArray(), 4, 0, 0, 0, .. "WEBP"u8.ToArray(), 1, 2, 3, 4];

    [Fact]
    public async Task A_webp_result_from_an_own_key_provider_is_stored_as_webp_and_indexed_as_a_picture()
    {
        var provider = new FakeProvider(Webp);
        await StartAsync(AiConfig.Parse(Config("http://127.0.0.1:9/v1", "local-model", null)), provider);
        (await _cookie.SendAsync(Write(HttpMethod.Put, $"{Ai}/image/consent"))).EnsureSuccessStatusCode();

        var started = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/image/start", Start("a fox", "provider-usd", "0")));
        var job = await WaitAsync(Json(started)["jobId"]!.GetValue<string>());

        job["state"]!.GetValue<string>().Should().Be("succeeded");
        job["fileId"]!.GetValue<string>().Should().NotBeNullOrEmpty();
        File.ReadAllBytes(Directory.GetFiles(Path.Combine(_root, "trip", "AI"), "generated-image-*.webp").Single()).Should().Equal(Webp);
    }

    [Fact]
    public async Task A_webp_edit_source_is_converted_to_png_before_the_provider_sees_it()
    {
        var provider = new FakeProvider(Png);
        File.WriteAllBytes(Path.Combine(_root, "trip", "src.webp"), Webp);
        await StartAsync(AiConfig.Parse(Config("http://127.0.0.1:9/v1", "local-model", null)), provider, new FakeConverter(Png));
        (await _cookie.SendAsync(Write(HttpMethod.Put, $"{Ai}/image/consent"))).EnsureSuccessStatusCode();

        var started = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/image/start", Edit(await FileIdAsync("src.webp"), "provider-usd", "0")));
        var job = await WaitAsync(Json(started)["jobId"]!.GetValue<string>());

        job["state"]!.GetValue<string>().Should().Be("succeeded");
        var body = provider.Requests.Should().ContainSingle().Subject.Body;
        body.Should().Contain(Convert.ToBase64String(Png)).And.NotContain(Convert.ToBase64String(Webp));
    }

    [Fact]
    public async Task A_webp_that_cannot_be_converted_is_a_named_source_invalid_refusal()
    {
        var provider = new FakeProvider(Png);
        File.WriteAllBytes(Path.Combine(_root, "trip", "src.webp"), Webp);
        await StartAsync(AiConfig.Parse(Config("http://127.0.0.1:9/v1", "local-model", null)), provider, new FakeConverter(null));
        (await _cookie.SendAsync(Write(HttpMethod.Put, $"{Ai}/image/consent"))).EnsureSuccessStatusCode();

        var response = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/image/estimate", EditEstimate(await FileIdAsync("src.webp"))));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        Json(response)["code"]!.GetValue<string>().Should().Be("ai_image_source_invalid");
        provider.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task The_cloud_cap_is_measured_after_the_webp_is_converted()
    {
        var broker = await FakeBroker.StartAsync(_ => (200, "application/json", Encoding.UTF8.GetBytes("{}")));
        _fakes.Add(broker);
        var bigWebp = new byte[4 * 1024 * 1024];
        Webp.CopyTo(bigWebp, 0);
        File.WriteAllBytes(Path.Combine(_root, "trip", "wide.webp"), bigWebp);
        var cloud = AiConfig.Parse($$$"""{"image":{"mode":"cloud"},"cloud":{"brokerUrl":"{{{broker.Url}}}","brokerToken":"t"}}""");
        await StartAsync(cloud, null, new FakeConverter(Png));
        (await _cookie.SendAsync(Write(HttpMethod.Put, $"{Ai}/image/consent"))).EnsureSuccessStatusCode();

        await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/image/estimate", EditEstimate(await FileIdAsync("wide.webp"))));

        broker.Requests.Should().ContainSingle().Which.Body.Should().Contain(Convert.ToBase64String(Png));
        await StopAsync();
        await StartAsync(cloud, null, new FakeConverter([.. Png, .. new byte[AiImageLimits.CloudSourceBytes]]));
        (await _cookie.SendAsync(Write(HttpMethod.Put, $"{Ai}/image/consent"))).EnsureSuccessStatusCode();

        var over = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/image/estimate", EditEstimate(await FileIdAsync("wide.webp"))));

        Json(over)["code"]!.GetValue<string>().Should().Be("ai_image_source_too_large");
        broker.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task Start_without_an_accepted_estimate_on_an_unpriced_model_names_the_missing_price()
    {
        var provider = new FakeProvider(Png);
        await StartAsync(AiConfig.Parse(Config("https://api.example.test/v1", "gpt-image-1", null)), provider);
        (await _cookie.SendAsync(Write(HttpMethod.Put, $"{Ai}/image/consent"))).EnsureSuccessStatusCode();

        var start = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/image/start", """{"params":{"mode":"generate","prompt":"a fox"}}"""));

        await ExpectRefusal(start, "ai_price_unavailable");
    }

    [Theory]
    [InlineData("GIF89a", ".gif")]
    [InlineData("BM\u0000\u0000\u0000\u0000", ".bmp")]
    [InlineData("\u0000\u0000\u0000\u001cftypavif", ".avif")]
    [InlineData("\u0000\u0000\u0000\u0018ftypheic", ".heic")]
    [InlineData("II*\u0000", ".tif")]
    [InlineData("MM\u0000*", ".tif")]
    public async Task Results_of_other_picture_types_are_stored_with_the_extension_their_bytes_name(string head, string extension)
    {
        var picture = Encoding.Latin1.GetBytes(head).Concat(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }).ToArray();
        var provider = new FakeProvider(picture);
        await StartAsync(AiConfig.Parse(Config("http://127.0.0.1:9/v1", "local-model", null)), provider);
        (await _cookie.SendAsync(Write(HttpMethod.Put, $"{Ai}/image/consent"))).EnsureSuccessStatusCode();

        var started = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/image/start", Start("a fox", "provider-usd", "0")));
        var job = await WaitAsync(Json(started)["jobId"]!.GetValue<string>());

        job["state"]!.GetValue<string>().Should().Be("succeeded");
        job["fileId"]!.GetValue<string>().Should().NotBeNullOrEmpty();
        Directory.GetFiles(Path.Combine(_root, "trip", "AI"), "generated-image-*" + extension).Should().ContainSingle();
    }

    [Fact]
    public async Task A_result_in_an_unrecognised_format_is_kept_as_bin_and_the_job_still_succeeds_with_a_note()
    {
        var provider = new FakeProvider([1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14]);
        await StartAsync(AiConfig.Parse(Config("http://127.0.0.1:9/v1", "local-model", null)), provider);
        (await _cookie.SendAsync(Write(HttpMethod.Put, $"{Ai}/image/consent"))).EnsureSuccessStatusCode();

        var started = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/image/start", Start("a fox", "provider-usd", "0")));
        var job = await WaitAsync(Json(started)["jobId"]!.GetValue<string>());

        job["state"]!.GetValue<string>().Should().Be("succeeded");
        var fixture = Fixture("ai-image-job-unrecognised.json");
        Keys(job).Should().BeEquivalentTo(Keys(fixture));
        job["messageCode"]!.GetValue<string>().Should().Be("ai_result_format_unrecognised");
        job["message"]!.GetValue<string>().Should().Be(fixture["message"]!.GetValue<string>());
        Directory.GetFiles(Path.Combine(_root, "trip", "AI"), "generated-image-*.bin").Should().ContainSingle();
    }

    [Theory]
    [InlineData("image/jpeg", "\u0089PNG\r\n\u001a\n", ".png")]
    [InlineData("image/png", "\u00ff\u00d8\u00ff\u00e0", ".jpg")]
    [InlineData("image/png", "RIFF\u0004\u0000\u0000\u0000WEBP", ".webp")]
    [InlineData("image/webp", "GIF89a", ".gif")]
    [InlineData("video/mp4", "BM\u0000\u0000", ".bmp")]
    [InlineData("image/gif", "\u0000\u0000\u0000\u001cftypavif", ".avif")]
    [InlineData("text/html", "\u0000\u0000\u0000\u0018ftypheic", ".heic")]
    [InlineData("image/bmp", "II*\u0000", ".tif")]
    [InlineData("image/png", "<html>nope</html>", ".bin")]
    public async Task A_cloud_result_is_named_by_its_bytes_whatever_its_content_type_says(string contentType, string head, string extension)
    {
        var broker = await FakeBroker.StartAsync(request =>
            request.Path.EndsWith("/image/start") ? (202, "application/json", Encoding.UTF8.GetBytes("""{"jobId":"job-t"}"""))
            : request.Path.EndsWith("/jobs/job-t") ? (200, "application/json", Encoding.UTF8.GetBytes("""{"state":"succeeded"}"""))
            : request.Path.EndsWith("/jobs/job-t/result") ? (200, contentType, Encoding.Latin1.GetBytes(head))
            : (200, "application/json", Encoding.UTF8.GetBytes("""{"credits":8,"affordable":true}""")));
        _fakes.Add(broker);
        await StartAsync(AiConfig.Parse($$$"""{"image":{"mode":"cloud"},"cloud":{"brokerUrl":"{{{broker.Url}}}","brokerToken":"t"}}"""));
        (await _cookie.SendAsync(Write(HttpMethod.Put, $"{Ai}/image/consent"))).EnsureSuccessStatusCode();

        var started = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/image/start", Start("a fox", "credits", "8")));
        var job = await WaitAsync(Json(started)["jobId"]!.GetValue<string>());

        job["state"]!.GetValue<string>().Should().Be("succeeded");
        Directory.GetFiles(Path.Combine(_root, "trip", "AI"), "generated-image-*" + extension).Should().ContainSingle();
        (job["message"] is null).Should().Be(extension != ".bin");
    }

    [ToolFact("ffmpeg")]
    public async Task The_real_ffmpeg_turns_a_photo_like_opaque_webp_into_a_jpeg_under_the_cloud_cap()
    {
        var scratch = Path.Combine(_base, "real");
        Directory.CreateDirectory(scratch);
        var source = Path.Combine(scratch, "photo.webp");
        var asPng = Path.Combine(scratch, "photo.png");
        var runner = new ReelBolt.Shared.Moderation.SystemProcessRunner();
        var made = await runner.RunAsync("ffmpeg", ["-v", "error", "-f", "lavfi", "-i", "color=c=gray:s=1600x1200,noise=alls=100:allf=u", "-frames:v", "1", "-pix_fmt", "yuv420p", "-c:v", "libwebp", "-quality", "70", "-y", source], TimeSpan.FromSeconds(60), CancellationToken.None);
        made.Succeeded.Should().BeTrue(made.StdErr);
        (await runner.RunAsync("ffmpeg", ["-v", "error", "-i", source, "-pix_fmt", "rgb24", "-y", asPng], TimeSpan.FromSeconds(60), CancellationToken.None)).Succeeded.Should().BeTrue();
        new FileInfo(asPng).Length.Should().BeGreaterThan(AiImageLimits.CloudSourceBytes);

        var converted = await new FfmpegPictureConverter("ffmpeg", Path.Combine(scratch, "work"), runner).FromWebpAsync(await File.ReadAllBytesAsync(source), AiImageLimits.CloudSourceBytes, CancellationToken.None);

        converted.Failure.Should().Be(PictureConversionFailure.None);
        converted.Bytes!.Take(3).Should().Equal(0xFF, 0xD8, 0xFF);
        converted.Bytes!.LongLength.Should().BeLessThanOrEqualTo(AiImageLimits.CloudSourceBytes);
        Directory.GetDirectories(Path.Combine(scratch, "work")).Should().BeEmpty();
    }

    [ToolFact("ffmpeg")]
    public async Task The_real_ffmpeg_keeps_a_transparent_webp_as_png_and_refuses_one_that_cannot_fit()
    {
        var scratch = Path.Combine(_base, "alpha");
        Directory.CreateDirectory(scratch);
        var source = Path.Combine(scratch, "alpha.webp");
        var runner = new ReelBolt.Shared.Moderation.SystemProcessRunner();
        var made = await runner.RunAsync("ffmpeg", ["-v", "error", "-f", "lavfi", "-i", "color=c=red@0.5:s=64x64,format=rgba", "-frames:v", "1", "-c:v", "libwebp", "-lossless", "1", "-y", source], TimeSpan.FromSeconds(30), CancellationToken.None);
        made.Succeeded.Should().BeTrue(made.StdErr);
        var converter = new FfmpegPictureConverter("ffmpeg", Path.Combine(scratch, "work"), runner);
        var webp = await File.ReadAllBytesAsync(source);

        var converted = await converter.FromWebpAsync(webp, AiImageLimits.CloudSourceBytes, CancellationToken.None);
        var tooLarge = await converter.FromWebpAsync(webp, 16, CancellationToken.None);

        converted.Bytes!.Take(8).Should().Equal(Png.Take(8));
        tooLarge.Failure.Should().Be(PictureConversionFailure.TooLarge);
    }

    [Fact]
    public async Task A_conversion_that_gets_no_slot_in_time_is_reported_as_busy()
    {
        var runner = new RecordingRunner { Delay = TimeSpan.FromMilliseconds(800) };
        var converter = new FfmpegPictureConverter("ffmpeg-test", Path.Combine(_base, "scratch"), runner, maxConcurrent: 1, slotWait: TimeSpan.FromMilliseconds(50));

        var first = converter.FromWebpAsync(WebpOf(16, 16), AiImageLimits.CloudSourceBytes, CancellationToken.None);
        while (runner.Calls == 0)
        {
            await Task.Delay(10);
        }

        var second = await converter.FromWebpAsync(WebpOf(16, 16), AiImageLimits.CloudSourceBytes, CancellationToken.None);
        await first;

        second.Failure.Should().Be(PictureConversionFailure.Busy);
    }

    [Theory]
    [InlineData(PictureConversionFailure.TooManyPixels, 400, "ai_image_source_too_many_pixels", "This picture has too many pixels. Choose one of 40 megapixels or less.")]
    [InlineData(PictureConversionFailure.TooLarge, 400, "ai_image_source_too_large", "That picture is larger than 12 MB. Choose a smaller picture to edit.")]
    [InlineData(PictureConversionFailure.Busy, 409, "ai_image_converter_busy", "The app is converting other pictures right now. Try again in a moment.")]
    [InlineData(PictureConversionFailure.Invalid, 400, "ai_image_source_invalid", "Choose a PNG, JPEG or WebP picture from this project to edit.")]
    public async Task Each_conversion_failure_has_its_own_named_refusal(PictureConversionFailure failure, int status, string code, string message)
    {
        var provider = new FakeProvider(Png);
        File.WriteAllBytes(Path.Combine(_root, "trip", "src.webp"), Webp);
        await StartAsync(AiConfig.Parse(Config("http://127.0.0.1:9/v1", "local-model", null)), provider, new FakeConverter(null, failure));
        (await _cookie.SendAsync(Write(HttpMethod.Put, $"{Ai}/image/consent"))).EnsureSuccessStatusCode();

        var response = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/image/estimate", EditEstimate(await FileIdAsync("src.webp"))));

        ((int)response.StatusCode).Should().Be(status);
        Json(response)["code"]!.GetValue<string>().Should().Be(code);
        Json(response)["message"]!.GetValue<string>().Should().Be(message);
        provider.Requests.Should().BeEmpty();
    }

    [SymlinkFact]
    public async Task An_unrecognised_result_the_scanner_does_not_list_still_ends_done_with_the_note_and_no_file()
    {
        var elsewhere = Path.Combine(_base, "elsewhere");
        Directory.CreateDirectory(elsewhere);
        Directory.CreateSymbolicLink(Path.Combine(_root, "trip", "AI"), elsewhere);
        var provider = new FakeProvider([1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14]);
        await StartAsync(AiConfig.Parse(Config("http://127.0.0.1:9/v1", "local-model", null)), provider);
        (await _cookie.SendAsync(Write(HttpMethod.Put, $"{Ai}/image/consent"))).EnsureSuccessStatusCode();

        var started = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/image/start", Start("a fox", "provider-usd", "0")));
        var job = await WaitAsync(Json(started)["jobId"]!.GetValue<string>());

        job["state"]!.GetValue<string>().Should().Be("succeeded");
        (job["fileId"] is null).Should().BeTrue();
        job["message"]!.GetValue<string>().Should().Contain("not recognised");
        Directory.GetFiles(elsewhere, "generated-image-*.bin").Should().ContainSingle();
    }

    [Fact]
    public async Task The_ffmpeg_converter_runs_a_fixed_webp_demuxer_and_answers_null_when_ffmpeg_fails()
    {
        var runner = new RecordingRunner();
        var converter = new FfmpegPictureConverter("ffmpeg-test", Path.Combine(_base, "scratch"), runner);

        var converted = await converter.FromWebpAsync(WebpOf(16, 16), AiImageLimits.CloudSourceBytes, CancellationToken.None);

        converted.Failure.Should().Be(PictureConversionFailure.Invalid);
        runner.Arguments.Should().ContainInOrder("-max_pixels", "42000000", "-f", "webp_pipe", "-i").And.Contain("-frames:v").And.NotContain("-fs");
        Directory.GetDirectories(Path.Combine(_base, "scratch")).Should().BeEmpty();
    }

    private static byte[] WebpOf(int width, int height)
    {
        var bytes = new byte[40];
        "RIFF"u8.CopyTo(bytes);
        "WEBP"u8.CopyTo(bytes.AsSpan(8));
        "VP8X"u8.CopyTo(bytes.AsSpan(12));
        var w = width - 1;
        var h = height - 1;
        bytes[24] = (byte)w;
        bytes[25] = (byte)(w >> 8);
        bytes[26] = (byte)(w >> 16);
        bytes[27] = (byte)h;
        bytes[28] = (byte)(h >> 8);
        bytes[29] = (byte)(h >> 16);
        return bytes;
    }

    [Fact]
    public async Task A_webp_above_the_pixel_bound_is_refused_without_starting_ffmpeg()
    {
        var runner = new RecordingRunner();
        var converter = new FfmpegPictureConverter("ffmpeg-test", Path.Combine(_base, "scratch"), runner);

        var big = await converter.FromWebpAsync(WebpOf(20000, 20000), AiImageLimits.CloudSourceBytes, CancellationToken.None);
        var unreadable = await converter.FromWebpAsync(Webp, AiImageLimits.CloudSourceBytes, CancellationToken.None);

        big.Failure.Should().Be(PictureConversionFailure.TooManyPixels);
        unreadable.Failure.Should().Be(PictureConversionFailure.Invalid);
        runner.Calls.Should().Be(0);
        FfmpegPictureConverter.DimensionsOf(WebpOf(6000, 6000)).Should().Be((6000, 6000));
        FfmpegPictureConverter.MaxSourcePixels.Should().Be(40_000_000);
    }

    [Fact]
    public async Task At_most_the_configured_number_of_conversions_run_at_once()
    {
        var runner = new RecordingRunner { Delay = TimeSpan.FromMilliseconds(60) };
        var converter = new FfmpegPictureConverter("ffmpeg-test", Path.Combine(_base, "scratch"), runner, maxConcurrent: 2);

        await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => converter.FromWebpAsync(WebpOf(16, 16), AiImageLimits.CloudSourceBytes, CancellationToken.None)));

        runner.Calls.Should().Be(6);
        runner.MaxConcurrent.Should().Be(2);
    }

    [Fact]
    public async Task A_conversion_that_times_out_is_reported_as_busy_and_a_decode_failure_as_invalid()
    {
        var scratch = Path.Combine(_base, "scratch");
        var timedOut = new FfmpegPictureConverter("ffmpeg-test", scratch, new ScriptedRunner(_ => new(-1, string.Empty, string.Empty, true)));
        var broken = new FfmpegPictureConverter("ffmpeg-test", scratch, new ScriptedRunner(_ => new(1, string.Empty, "invalid data", false)));

        var slow = await timedOut.FromWebpAsync(WebpOf(16, 16), AiImageLimits.CloudSourceBytes, CancellationToken.None);
        var bad = await broken.FromWebpAsync(WebpOf(16, 16), AiImageLimits.CloudSourceBytes, CancellationToken.None);

        slow.Failure.Should().Be(PictureConversionFailure.Busy);
        bad.Failure.Should().Be(PictureConversionFailure.Invalid);
    }

    [Fact]
    public async Task A_scratch_folder_that_cannot_be_deleted_does_not_mask_the_converted_picture()
    {
        if (OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess)
        {
            return;
        }

        string? locked = null;
        var runner = new ScriptedRunner(arguments =>
        {
            var output = arguments[^1];
            File.WriteAllBytes(output, Jpeg);
            locked = Path.Combine(Path.GetDirectoryName(output)!, "locked");
            Directory.CreateDirectory(locked);
            File.WriteAllText(Path.Combine(locked, "kept"), "x");
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            }

            return new(0, string.Empty, string.Empty, false);
        });
        var converter = new FfmpegPictureConverter("ffmpeg-test", Path.Combine(_base, "scratch"), runner);

        try
        {
            var converted = await converter.FromWebpAsync(WebpOf(16, 16), AiImageLimits.CloudSourceBytes, CancellationToken.None);

            converted.Failure.Should().Be(PictureConversionFailure.None);
            converted.Bytes.Should().Equal(Jpeg);
        }
        finally
        {
            if (locked is not null && Directory.Exists(locked) && !OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }
    }

    [Theory]
    [InlineData(137, "", PictureConversionFailure.Busy)]
    [InlineData(244, "Cannot allocate memory", PictureConversionFailure.Busy)]
    [InlineData(1, "[webp @ 0x1] [IMGUTILS @ 0x2] Picture size 8000x5008 exceeds specified max pixel count 42000000", PictureConversionFailure.TooManyPixels)]
    [InlineData(1, "    title           : exceeds specified max pixel count\nInvalid data found", PictureConversionFailure.Invalid)]
    public async Task A_failed_ffmpeg_run_is_named_by_why_it_failed(int exitCode, string stderr, PictureConversionFailure expected)
    {
        var converter = new FfmpegPictureConverter("ffmpeg-test", Path.Combine(_base, "scratch"), new ScriptedRunner(_ => new(exitCode, string.Empty, stderr, false)));

        var converted = await converter.FromWebpAsync(WebpOf(8000, 5000), AiImageLimits.CloudSourceBytes, CancellationToken.None);

        converted.Failure.Should().Be(expected);
    }

    [ToolFact("ffmpeg")]
    public async Task The_real_ffmpeg_converts_a_lossless_webp_of_exactly_forty_million_pixels()
    {
        var scratch = Path.Combine(_base, "bound");
        Directory.CreateDirectory(scratch);
        var source = Path.Combine(scratch, "bound.webp");
        var runner = new ReelBolt.Shared.Moderation.SystemProcessRunner();
        var made = await runner.RunAsync("ffmpeg", ["-v", "error", "-f", "lavfi", "-i", "testsrc2=s=8000x5000,format=rgb24", "-frames:v", "1", "-c:v", "libwebp", "-lossless", "1", "-compression_level", "0", "-y", source], TimeSpan.FromSeconds(120), CancellationToken.None);
        made.Succeeded.Should().BeTrue(made.StdErr);
        var webp = await File.ReadAllBytesAsync(source);
        FfmpegPictureConverter.DimensionsOf(webp).Should().Be((8000, 5000));
        System.Text.Encoding.ASCII.GetString(webp, 12, 4).Should().Be("VP8L");
        var converter = new FfmpegPictureConverter("ffmpeg", Path.Combine(scratch, "work"), runner);

        var converted = await converter.FromWebpAsync(webp, AiImageLimits.CloudSourceBytes, CancellationToken.None);
        var cannotFit = await converter.FromWebpAsync(webp, 1024, CancellationToken.None);

        converted.Failure.Should().Be(PictureConversionFailure.None);
        converted.Bytes!.Take(3).Should().Equal(0xFF, 0xD8, 0xFF);
        converted.Bytes!.LongLength.Should().BeLessThanOrEqualTo(AiImageLimits.CloudSourceBytes);
        cannotFit.Failure.Should().BeOneOf(PictureConversionFailure.TooLarge, PictureConversionFailure.Busy);
    }

    private sealed class ScriptedRunner(Func<IReadOnlyList<string>, ReelBolt.Shared.Moderation.ProcessRunResult> run) : ReelBolt.Shared.Moderation.IProcessRunner
    {
        public Task<ReelBolt.Shared.Moderation.ProcessRunResult> RunAsync(string fileName, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken ct) =>
            Task.FromResult(run(arguments));
    }

    private sealed class RecordingRunner : ReelBolt.Shared.Moderation.IProcessRunner
    {
        private int _running;
        private int _calls;
        private int _max;

        public IReadOnlyList<string> Arguments { get; private set; } = [];

        public TimeSpan Delay { get; init; }

        public int Calls => _calls;

        public int MaxConcurrent => _max;

        public async Task<ReelBolt.Shared.Moderation.ProcessRunResult> RunAsync(string fileName, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken ct)
        {
            Arguments = arguments;
            Interlocked.Increment(ref _calls);
            var now = Interlocked.Increment(ref _running);
            int seen;
            while ((seen = Volatile.Read(ref _max)) < now && Interlocked.CompareExchange(ref _max, now, seen) != seen)
            {
            }

            await Task.Delay(Delay, ct);
            Interlocked.Decrement(ref _running);
            return new ReelBolt.Shared.Moderation.ProcessRunResult(1, string.Empty, "bad", false);
        }
    }

    private sealed class FakeConverter(byte[]? png, PictureConversionFailure failure = PictureConversionFailure.Invalid) : IPictureConverter
    {
        public Task<PictureConversion> FromWebpAsync(byte[] webp, long maxBytes, CancellationToken cancellationToken) =>
            Task.FromResult(png is null ? PictureConversion.Refused(failure) : PictureConversion.Of(png));
    }

    [Fact]
    public async Task A_webp_result_from_the_cloud_is_stored_as_webp()
    {
        var broker = await FakeBroker.StartAsync(request =>
            request.Path.EndsWith("/image/estimate") ? (200, "application/json", Encoding.UTF8.GetBytes("""{"credits":8,"affordable":true}"""))
            : request.Path.EndsWith("/image/start") ? (202, "application/json", Encoding.UTF8.GetBytes("""{"jobId":"job-w"}"""))
            : request.Path.EndsWith("/jobs/job-w") ? (200, "application/json", Encoding.UTF8.GetBytes("""{"state":"succeeded"}"""))
            : request.Path.EndsWith("/jobs/job-w/result") ? (200, "image/webp", Webp)
            : (404, "text/plain", []));
        _fakes.Add(broker);
        await StartAsync(AiConfig.Parse($$$"""{"image":{"mode":"cloud"},"cloud":{"brokerUrl":"{{{broker.Url}}}","brokerToken":"t"}}"""));
        (await _cookie.SendAsync(Write(HttpMethod.Put, $"{Ai}/image/consent"))).EnsureSuccessStatusCode();

        var started = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/image/start", Start("a fox", "credits", "8")));
        var job = await WaitAsync(Json(started)["jobId"]!.GetValue<string>());

        job["state"]!.GetValue<string>().Should().Be("succeeded");
        Directory.GetFiles(Path.Combine(_root, "trip", "AI"), "generated-image-*.webp").Should().ContainSingle();
    }

    [Fact]
    public async Task Edit_reads_the_project_picture_and_sends_it_to_the_provider()
    {
        var provider = new FakeProvider(Png);
        await StartAsync(AiConfig.Parse(Config("http://127.0.0.1:9/v1", "local-model", null)), provider);
        (await _cookie.SendAsync(Write(HttpMethod.Put, $"{Ai}/image/consent"))).EnsureSuccessStatusCode();
        var source = await FileIdAsync("pic.png");

        var started = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/image/start", Edit(source, "provider-usd", "0")));
        var job = await WaitAsync(Json(started)["jobId"]!.GetValue<string>());

        job["state"]!.GetValue<string>().Should().Be("succeeded");
        var request = provider.Requests.Should().ContainSingle().Subject;
        request.Path.Should().EndWith("/images/edits");
        request.Body.Should().Contain(Convert.ToBase64String(Png));
    }

    [Fact]
    public async Task Edit_accepts_the_pool_media_ref_form_of_the_source_id()
    {
        var provider = new FakeProvider(Png);
        await StartAsync(AiConfig.Parse(Config("http://127.0.0.1:9/v1", "local-model", null)), provider);
        (await _cookie.SendAsync(Write(HttpMethod.Put, $"{Ai}/image/consent"))).EnsureSuccessStatusCode();

        var started = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/image/start", Edit("file:" + await FileIdAsync("pic.png"), "provider-usd", "0")));
        var job = await WaitAsync(Json(started)["jobId"]!.GetValue<string>());

        job["state"]!.GetValue<string>().Should().Be("succeeded");
        provider.Requests.Should().ContainSingle().Which.Body.Should().Contain(Convert.ToBase64String(Png));
    }

    [Fact]
    public async Task An_edit_source_that_is_missing_not_a_picture_or_too_large_is_a_named_400_and_sends_nothing()
    {
        var provider = new FakeProvider(Png);
        await StartAsync(AiConfig.Parse(Config("http://127.0.0.1:9/v1", "local-model", null)), provider);
        (await _cookie.SendAsync(Write(HttpMethod.Put, $"{Ai}/image/consent"))).EnsureSuccessStatusCode();

        var missingField = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/image/estimate", """{"params":{"mode":"edit","prompt":"x"}}"""));
        var unknownFile = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/image/estimate", EditEstimate(Guid.NewGuid().ToString("D"))));
        var video = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/image/estimate", EditEstimate(await FileIdAsync("clip.mp4"))));
        var fake = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/image/start", Edit(await FileIdAsync("fake.png"), "provider-usd", "0")));
        var big = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/image/estimate", EditEstimate(await FileIdAsync("big.png"))));

        foreach (var response in new[] { missingField, unknownFile, video, fake })
        {
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            Keys(Json(response)).Should().BeEquivalentTo(Keys(Fixture("ai-image-source-invalid.json")));
        }

        big.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var bigBody = Json(big);
        bigBody["code"]!.GetValue<string>().Should().Be("ai_image_source_too_large");
        bigBody["message"]!.GetValue<string>().Should().Be(Fixture("ai-image-source-too-large.json")["message"]!.GetValue<string>());
        Json(unknownFile)["code"]!.GetValue<string>().Should().Be("ai_image_source_invalid");
        provider.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task A_client_cannot_smuggle_its_own_source_into_a_generate_or_edit_request()
    {
        var provider = new FakeProvider(Png);
        await StartAsync(AiConfig.Parse(Config("http://127.0.0.1:9/v1", "local-model", null)), provider);
        (await _cookie.SendAsync(Write(HttpMethod.Put, $"{Ai}/image/consent"))).EnsureSuccessStatusCode();

        var edit = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/image/estimate", $$$"""{"params":{"mode":"edit","prompt":"x","sourceImage":"{{{Convert.ToBase64String(Png)}}}"}}"""));

        edit.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        Json(edit)["code"]!.GetValue<string>().Should().Be("ai_image_source_invalid");
    }

    [Fact]
    public async Task Cancelling_a_running_image_job_ends_it_cancelled_and_adds_no_file()
    {
        var provider = new FakeProvider(Png) { Hang = true };
        await StartAsync(AiConfig.Parse(Config("http://127.0.0.1:9/v1", "local-model", null)), provider);
        (await _cookie.SendAsync(Write(HttpMethod.Put, $"{Ai}/image/consent"))).EnsureSuccessStatusCode();
        var started = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/image/start", Start("a fox", "provider-usd", "0")));
        var id = Json(started)["jobId"]!.GetValue<string>();

        var cancelled = Json(await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/jobs/{id}/cancel")));

        cancelled["state"]!.GetValue<string>().Should().Be("cancelled");
        Directory.Exists(Path.Combine(_root, "trip", "AI")).Should().BeFalse();
    }

    [Fact]
    public async Task A_result_that_points_to_an_internal_address_is_refused_and_nothing_is_fetched_or_stored()
    {
        var provider = new FakeProvider(Png) { ResultUrl = "http://127.0.0.1:1/secret.png" };
        await StartAsync(AiConfig.Parse(Config("http://127.0.0.1:9/v1", "local-model", null)), provider);
        (await _cookie.SendAsync(Write(HttpMethod.Put, $"{Ai}/image/consent"))).EnsureSuccessStatusCode();

        var started = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/image/start", Start("a fox", "provider-usd", "0")));
        var job = await WaitAsync(Json(started)["jobId"]!.GetValue<string>());

        job["state"]!.GetValue<string>().Should().Be("failed");
        job["errorCode"]!.GetValue<string>().Should().Be("ai_download_refused");
        Directory.Exists(Path.Combine(_root, "trip", "AI")).Should().BeFalse();
    }

    [Fact]
    public async Task Cloud_image_goes_through_the_broker_sends_the_source_as_base64_and_stores_the_result()
    {
        var polls = 0;
        var broker = await FakeBroker.StartAsync(request =>
        {
            if (request.Path.EndsWith("/image/estimate"))
            {
                return (200, "application/json", Encoding.UTF8.GetBytes("""{"credits":8,"creditsLow":8,"creditsHigh":8,"balanceCredits":100,"affordable":true}"""));
            }

            if (request.Path.EndsWith("/image/start"))
            {
                return request.Body.Contains("\"acceptCredits\":8") && request.Body.Contains("\"mode\":\"edit\"") && request.Body.Contains(Convert.ToBase64String(Png))
                    ? (202, "application/json", Encoding.UTF8.GetBytes("""{"jobId":"job-9"}"""))
                    : (409, "application/json", Encoding.UTF8.GetBytes("""{"code":"ESTIMATE_NOT_ACCEPTED","message":"no"}"""));
            }

            if (request.Path.EndsWith("/jobs/job-9"))
            {
                return (200, "application/json", Encoding.UTF8.GetBytes(Interlocked.Increment(ref polls) < 2 ? """{"state":"running"}""" : """{"state":"succeeded"}"""));
            }

            return request.Path.EndsWith("/jobs/job-9/result") ? (200, "image/jpeg", Jpeg) : (404, "text/plain", []);
        });
        _fakes.Add(broker);
        await StartAsync(AiConfig.Parse($$$"""{"image":{"mode":"cloud","provider":null,"capUsd":null},"cloud":{"brokerUrl":"{{{broker.Url}}}","brokerToken":"broker-token"}}"""));
        var status = Json(await _cookie.GetAsync($"{Ai}/image"));
        var source = await FileIdAsync("pic.png");

        var early = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/image/estimate", EditEstimate(source)));
        (await _cookie.SendAsync(Write(HttpMethod.Put, $"{Ai}/image/consent"))).EnsureSuccessStatusCode();
        var estimate = Json(await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/image/estimate", EditEstimate(source))));
        var started = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/image/start", Edit(source, "credits", "8")));

        Keys(status).Should().BeEquivalentTo(Keys(Fixture("ai-image-status-cloud.json")));
        status["aspectRatios"]!.AsArray().Select(ratio => ratio!.GetValue<string>()).Should().Equal("1:1", "16:9", "9:16", "4:3", "3:4");
        JsonNode.DeepEquals(status["aspectRatios"], Fixture("ai-image-status-cloud.json")["aspectRatios"]).Should().BeTrue();
        Json(early)["code"]!.GetValue<string>().Should().Be("ai_consent_required");
        estimate["estimate"]!["kind"]!.GetValue<string>().Should().Be("credits");
        started.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var job = await WaitAsync(Json(started)["jobId"]!.GetValue<string>());
        job["state"]!.GetValue<string>().Should().Be("succeeded");
        broker.Requests.Should().OnlyContain(r => r.Authorization == "Bearer broker-token" && r.Path.StartsWith("/api/v1/device/cloud/"));
        File.ReadAllBytes(Directory.GetFiles(Path.Combine(_root, "trip", "AI"), "generated-image-*.jpg").Single()).Should().Equal(Jpeg);
    }

    [Theory]
    [InlineData(400, "CLOUD_IMAGE_SOURCE_INVALID")]
    [InlineData(400, "CLOUD_IMAGE_SOURCE_TOO_LARGE")]
    [InlineData(400, "CONTENT_BLOCKED")]
    [InlineData(403, "PLAN_NOT_ENTITLED")]
    [InlineData(402, "INSUFFICIENT_CREDITS")]
    public async Task Cloud_image_refusals_keep_their_names(int status, string code)
    {
        var broker = await FakeBroker.StartAsync(_ => (status, "application/json", Encoding.UTF8.GetBytes($$"""{"code":"{{code}}","message":"refused"}""")));
        _fakes.Add(broker);
        await StartAsync(AiConfig.Parse($$$"""{"image":{"mode":"cloud"},"cloud":{"brokerUrl":"{{{broker.Url}}}","brokerToken":"t"}}"""));
        (await _cookie.SendAsync(Write(HttpMethod.Put, $"{Ai}/image/consent"))).EnsureSuccessStatusCode();

        var estimate = Json(await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/image/estimate", """{"params":{"mode":"generate","prompt":"a fox"}}""")));

        estimate["affordable"]!.GetValue<bool>().Should().BeFalse();
        estimate["code"]!.GetValue<string>().Should().Be(code);
    }

    [Fact]
    public async Task Cloud_refuses_a_source_above_three_mebibytes_before_calling_the_broker()
    {
        var broker = await FakeBroker.StartAsync(_ => (200, "application/json", Encoding.UTF8.GetBytes("{}")));
        _fakes.Add(broker);
        await StartAsync(AiConfig.Parse($$$"""{"image":{"mode":"cloud"},"cloud":{"brokerUrl":"{{{broker.Url}}}","brokerToken":"t"}}"""));
        (await _cookie.SendAsync(Write(HttpMethod.Put, $"{Ai}/image/consent"))).EnsureSuccessStatusCode();
        File.WriteAllBytes(Path.Combine(_root, "trip", "mid.png"), [.. Png, .. new byte[AiImageLimits.CloudSourceBytes + 1 - Png.Length]]);
        await StopAsync();
        await StartAsync(AiConfig.Parse($$$"""{"image":{"mode":"cloud"},"cloud":{"brokerUrl":"{{{broker.Url}}}","brokerToken":"t"}}"""));
        (await _cookie.SendAsync(Write(HttpMethod.Put, $"{Ai}/image/consent"))).EnsureSuccessStatusCode();

        var response = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/image/estimate", EditEstimate(await FileIdAsync("mid.png"))));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        Json(response)["code"]!.GetValue<string>().Should().Be("ai_image_source_too_large");
        broker.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task Cloud_edit_at_the_source_cap_with_random_bytes_fits_the_broker_body_cap_and_keeps_plus_signs_literal()
    {
        var broker = await FakeBroker.StartAsync(_ => (200, "application/json", Encoding.UTF8.GetBytes("{}")));
        _fakes.Add(broker);
        var noise = new byte[AiImageLimits.CloudSourceBytes];
        new Random(7).NextBytes(noise);
        Png.CopyTo(noise, 0);
        File.WriteAllBytes(Path.Combine(_root, "trip", "cap.png"), noise);
        await StartAsync(AiConfig.Parse($$$"""{"image":{"mode":"cloud"},"cloud":{"brokerUrl":"{{{broker.Url}}}","brokerToken":"t"}}"""));
        (await _cookie.SendAsync(Write(HttpMethod.Put, $"{Ai}/image/consent"))).EnsureSuccessStatusCode();

        await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/image/estimate", EditEstimate(await FileIdAsync("cap.png"))));

        var body = broker.Requests.Should().ContainSingle().Subject.Body;
        Encoding.UTF8.GetByteCount(body).Should().BeLessThanOrEqualTo(4 * 1024 * 1024);
        body.Should().NotContain("\\u002B").And.Contain(Convert.ToBase64String(noise));
    }

    [Fact]
    public async Task A_finished_picture_is_dropped_when_the_job_is_cancelled_after_it_completed()
    {
        var provider = new FakeProvider(Png);
        var operation = new OwnKeyImageOperation(
            AiProviderSettings.Create("image", "openai-compatible", "http://127.0.0.1:9/v1", "local-model", FakeKey), provider.Factory());
        var job = await operation.StartAsync(JsonNode.Parse("""{"mode":"generate","prompt":"a fox"}""")!.AsObject(), new AiEstimate("provider-usd", 0m, 0m), CancellationToken.None);
        while ((await operation.PollAsync(job, CancellationToken.None)).State != AiJobStates.Succeeded)
        {
            await Task.Delay(10);
        }

        await operation.CancelAsync(job, CancellationToken.None);

        (await operation.PollAsync(job, CancellationToken.None)).State.Should().Be(AiJobStates.Failed);
        await Assert.ThrowsAsync<AiRefusalException>(() => operation.ResultAsync(job, CancellationToken.None));
    }

    [Theory]
    [InlineData("api")]
    [InlineData("download")]
    public async Task A_provider_response_above_the_cap_is_refused_by_name(string which)
    {
        var limit = 1024L;
        var body = new byte[limit + 10];
        var stub = new StubHandler(body);
        using var http = new HttpClient(new BoundedResponseHandler(stub, limit));

        var failure = await Assert.ThrowsAsync<AiRefusalException>(async () => await http.GetByteArrayAsync("https://api.example.test/" + which));

        failure.Code.Should().Be("ai_output_too_large");
        stub.Chunked = true;
        var chunked = await Assert.ThrowsAsync<AiRefusalException>(async () => await (await http.GetAsync("https://api.example.test/x")).Content.ReadAsStringAsync());
        chunked.Code.Should().Be("ai_output_too_large");
        stub.Body = new byte[limit];
        (await http.GetByteArrayAsync("https://api.example.test/x")).Length.Should().Be((int)limit);
    }

    private sealed class StubHandler(byte[] body) : HttpMessageHandler
    {
        public byte[] Body { get; set; } = body;

        public bool Chunked { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            HttpContent content = Chunked ? new StreamContent(new ChunkStream(Body)) : new ByteArrayContent(Body);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }

    private sealed class ChunkStream(byte[] body) : MemoryStream(body)
    {
        public override bool CanSeek => false;
    }

    [Fact]
    public async Task Cloud_refuses_an_aspect_ratio_it_does_not_offer_before_calling_the_broker()
    {
        var broker = await FakeBroker.StartAsync(_ => (200, "application/json", Encoding.UTF8.GetBytes("{}")));
        _fakes.Add(broker);
        await StartAsync(AiConfig.Parse($$$"""{"image":{"mode":"cloud"},"cloud":{"brokerUrl":"{{{broker.Url}}}","brokerToken":"t"}}"""));
        (await _cookie.SendAsync(Write(HttpMethod.Put, $"{Ai}/image/consent"))).EnsureSuccessStatusCode();

        var response = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/image/estimate", """{"params":{"mode":"generate","prompt":"a fox","aspectRatio":"21:9"}}"""));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        broker.Requests.Should().BeEmpty();
    }

    private static IEnumerable<string> Keys(JsonNode node) => node.AsObject().Select(p => p.Key);

    private static JsonNode Fixture(string name)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !Directory.Exists(Path.Combine(directory.FullName, "web", "lib", "editing", "local", "__fixtures__", "contract")))
        {
            directory = directory.Parent;
        }

        return JsonNode.Parse(File.ReadAllText(Path.Combine(directory!.FullName, "web", "lib", "editing", "local", "__fixtures__", "contract", name)))!;
    }

    private static string Start(string prompt, string kind, string high) =>
        $$$"""{"params":{"mode":"generate","prompt":"{{{prompt}}}"},"acceptEstimate":true,"acceptedEstimate":{"kind":"{{{kind}}}","high":{{{high}}}}}""";

    private static string Edit(string fileId, string kind, string high) =>
        $$$"""{"params":{"mode":"edit","prompt":"make it pink","sourceFileId":"{{{fileId}}}"},"acceptEstimate":true,"acceptedEstimate":{"kind":"{{{kind}}}","high":{{{high}}}}}""";

    private static string EditEstimate(string fileId) =>
        $$$"""{"params":{"mode":"edit","prompt":"make it pink","sourceFileId":"{{{fileId}}}"}}""";

    private static string Config(string endpoint, string model, decimal? cap) =>
        $$$$"""{"image":{"mode":"key","capUsd":{{{{(cap?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "null")}}}},"provider":{"kind":"openai-compatible","endpoint":"{{{{endpoint}}}}","model":"{{{{model}}}}","apiKey":"{{{{FakeKey}}}}"}}}""";

    private static string Code(string json) => Assert.Throws<AiConfigException>(() => AiConfig.Parse(json)).Code;

    private static JsonNode Json(HttpResponseMessage response) => JsonNode.Parse(response.Content.ReadAsStringAsync().Result)!;

    private static async Task ExpectRefusal(HttpResponseMessage response, string code, string? text = null)
    {
        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        JsonNode.Parse(text ?? await response.Content.ReadAsStringAsync())!["code"]!.GetValue<string>().Should().Be(code);
    }

    private HttpRequestMessage Write(HttpMethod method, string path, string body = "{}")
    {
        var request = new HttpRequestMessage(method, path) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.Add("Origin", _server!.Handshake.Url);
        return request;
    }

    private async Task<string> FileIdAsync(string name)
    {
        var files = JsonNode.Parse(await _cookie.GetStringAsync($"/api/v1/projects/{_project}/files"))!.AsArray();
        return files.Single(file => file!["fileName"]!.GetValue<string>() == name)!["id"]!.GetValue<string>();
    }

    private async Task<JsonObject> WaitAsync(string jobId)
    {
        for (var attempt = 0; attempt < 400; attempt++)
        {
            var job = (JsonObject)Json(await _cookie.GetAsync($"{Ai}/jobs/{jobId}"));
            if (job["state"]!.GetValue<string>() is "succeeded" or "failed" or "cancelled")
            {
                return job;
            }

            await Task.Delay(25);
        }

        throw new TimeoutException("The job did not finish.");
    }

    private async Task StartAsync(AiConfig config, FakeProvider? provider = null, IPictureConverter? converter = null)
    {
        _server = await LocalEngineServer.StartAsync(
            _root, 0, new Probe(), CancellationToken.None, TextWriter.Null, null, new WatchOptions(new FastClock(), TimeSpan.Zero), Path.Combine(_base, "export"),
            ai: config, aiOperations: provider is null ? null : new FakeOperations(config, provider), aiPollInterval: TimeSpan.FromMilliseconds(5), pictureConverter: converter);
        _cookie = new HttpClient(new HttpClientHandler { UseCookies = false }) { BaseAddress = new Uri(_server.Handshake.Url), Timeout = TimeSpan.FromSeconds(30) };
        _cookie.DefaultRequestHeaders.Add("Cookie", $"{UiName}={_server.UiCookieValue}");
        var bearer = new HttpClient { BaseAddress = new Uri(_server.Handshake.Url) };
        bearer.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _server.Handshake.Token);
        var projects = JsonNode.Parse(await bearer.GetStringAsync("/api/public/v1/projects"))!["data"]!.AsArray();
        _project = projects.Single(p => p!["name"]!.GetValue<string>() == "trip")!["id"]!.GetValue<string>();
    }

    private async Task StopAsync()
    {
        await _server!.DisposeAsync();
        _server = null;
        SqliteConnection.ClearAllPools();
    }

    private sealed class FakeOperations(AiConfig config, FakeProvider provider) : IAiOperations
    {
        public IAiOperation? For(string capability) => capability == AiCapabilityIds.Image && config.Image.Provider is { } settings
            ? new OwnKeyImageOperation(settings, provider.Factory())
            : null;
    }

    private sealed class FakeProvider(byte[] picture)
    {
        private readonly List<Seen> _requests = [];

        public bool Hang { get; init; }

        public string? ResultUrl { get; init; }

        public IReadOnlyList<Seen> Requests => _requests;

        public IImageClientFactory Factory() => new Factory(new OpenAICompatibleImageClient(
            new HttpClient(new Handler(this)) { BaseAddress = new Uri("https://api.example.test/v1/") },
            new HttpClient(GeneratedClipUrlGuard.CreateUserUrlHandler())));

        private sealed class Handler(FakeProvider owner) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
                lock (owner._requests)
                {
                    owner._requests.Add(new Seen(request.RequestUri!.AbsolutePath, request.Headers.Authorization?.ToString() ?? string.Empty, body));
                }

                if (owner.Hang)
                {
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                }

                var item = owner.ResultUrl is { } url
                    ? $$"""{"url":"{{url}}"}"""
                    : $$"""{"b64_json":"{{Convert.ToBase64String(owner._picture())}}"}""";
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($$"""{"data":[{{item}}]}""", Encoding.UTF8, "application/json") };
            }
        }

        private byte[] _picture() => picture;
    }

    private sealed class Factory(IImageClient client) : IImageClientFactory
    {
        public IImageClient Get(ResolvedImageProvider provider) => client;
    }

    private sealed record Seen(string Path, string Authorization, string Body);

    private sealed class Probe : IFootageProbe
    {
        public Task<FootageProbeOutcome> ProbeAsync(string path, CancellationToken cancellationToken) =>
            Task.FromResult(new FootageProbeOutcome(
                true, null, "{\"hasAudio\":true,\"durationSec\":10,\"fpsNum\":25,\"fpsDen\":1,\"width\":160,\"height\":120}", true, true));
    }

    private sealed class FastClock : IClock
    {
        public DateTimeOffset Now => DateTimeOffset.UtcNow;

        public async Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken) =>
            await Task.Delay(TimeSpan.FromMilliseconds(5), cancellationToken);
    }

    private sealed class FakeBroker : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly List<Seen> _requests = [];

        private FakeBroker(WebApplication app, string url)
        {
            _app = app;
            Url = url;
        }

        public string Url { get; }

        public IReadOnlyList<Seen> Requests => _requests;

        public static async Task<FakeBroker> StartAsync(Func<Seen, (int Status, string ContentType, byte[] Body)> respond)
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
            var app = builder.Build();
            var holder = new FakeBroker[1];
            app.Run(async context =>
            {
                using var reader = new StreamReader(context.Request.Body);
                var seen = new Seen(context.Request.Path.Value!, context.Request.Headers.Authorization.ToString(), await reader.ReadToEndAsync());
                lock (holder[0]._requests)
                {
                    holder[0]._requests.Add(seen);
                }

                var (status, contentType, body) = respond(seen);
                context.Response.StatusCode = status;
                context.Response.ContentType = contentType;
                await context.Response.Body.WriteAsync(body);
            });
            await app.StartAsync();
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
            holder[0] = new FakeBroker(app, $"http://127.0.0.1:{new Uri(address).Port}");
            return holder[0];
        }

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }
}
