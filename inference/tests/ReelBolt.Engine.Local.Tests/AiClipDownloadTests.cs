using System.Net;
using AwesomeAssertions;
using ReelBolt.Engine.Local;
using ReelBolt.Engine.Local.Bridge;
using ReelBolt.Shared.Inference;
using Xunit;

namespace ReelBolt.Engine.Local.Tests;

public sealed class AiClipDownloadTests
{
    public static TheoryData<string, string> Refused() => new()
    {
        { AiProviderKinds.MiniMax, "https://127.0.0.1/clip.mp4" },
        { AiProviderKinds.MiniMax, "https://10.1.2.3/clip.mp4" },
        { AiProviderKinds.MiniMax, "https://169.254.169.254/latest/meta-data" },
        { AiProviderKinds.MiniMax, "https://[::ffff:127.0.0.1]/clip.mp4" },
        { AiProviderKinds.MiniMax, "https://localhost/clip.mp4" },
        { AiProviderKinds.MiniMax, "http://cdn.example.test/clip.mp4" },
        { AiProviderKinds.Higgsfield, "https://127.0.0.1/clip.mp4" },
        { AiProviderKinds.Higgsfield, "https://10.1.2.3/clip.mp4" },
        { AiProviderKinds.Higgsfield, "https://169.254.169.254/latest/meta-data" },
        { AiProviderKinds.Higgsfield, "https://[::ffff:127.0.0.1]/clip.mp4" },
        { AiProviderKinds.Higgsfield, "https://localhost/clip.mp4" },
        { AiProviderKinds.Higgsfield, "http://cdn.example.test/clip.mp4" },
        { AiProviderKinds.ComfyUi, "http://169.254.169.254/view" },
        { AiProviderKinds.ComfyUi, "http://other.example.test:8188/view" },
    };

    [Theory]
    [MemberData(nameof(Refused))]
    public async Task A_clip_address_the_provider_names_is_refused_by_name(string kind, string url)
    {
        var endpoint = kind == AiProviderKinds.ComfyUi ? "http://127.0.0.1:8188/" : "https://api.example.test/";
        var settings = AiProviderSettings.Create("video", kind, endpoint, "model-1", "id:secret");
        var operation = new OwnKeyVideoOperation(settings, new Wired(new OwnKeyVideoClientFactory(settings), url));

        var failure = await Assert.ThrowsAsync<AiRefusalException>(() => operation.ResultAsync(new AiRemoteJob("remote-1"), CancellationToken.None));

        failure.Code.Should().Be(AiAccess.DownloadRefusedCode);
    }

    [Fact]
    public async Task A_redirect_answer_from_the_download_host_is_refused_by_name()
    {
        var settings = AiProviderSettings.Create("video", AiProviderKinds.MiniMax, "https://api.example.test/", "model-1", "key");
        var redirecting = new Wired(new Redirecting(), "https://cdn.example.test/clip.mp4");
        var operation = new OwnKeyVideoOperation(settings, redirecting);

        var failure = await Assert.ThrowsAsync<AiRefusalException>(() => operation.ResultAsync(new AiRemoteJob("remote-1"), CancellationToken.None));

        failure.Code.Should().Be(AiAccess.DownloadRefusedCode);
    }

    private sealed class Wired(IVideoGenerationClientFactory inner, string url) : IVideoGenerationClientFactory
    {
        public IVideoGenerationClient Get(ResolvedVideoGenerationProvider provider) => new Pointing(inner.Get(provider), url);
    }

    private sealed class Redirecting : IVideoGenerationClientFactory
    {
        public IVideoGenerationClient Get(ResolvedVideoGenerationProvider provider) => new RedirectingClient();
    }

    private sealed class Pointing(IVideoGenerationClient inner, string url) : IVideoGenerationClient
    {
        public Task<ExternalJobHandle> SubmitAsync(VideoGenerationRequest request, CancellationToken ct) => inner.SubmitAsync(request, ct);

        public Task<ExternalJobStatus> PollAsync(ExternalJobHandle handle, CancellationToken ct) =>
            Task.FromResult(new ExternalJobStatus(ExternalJobState.Succeeded, url, null));

        public Task<VideoGenerationProbeResult> ProbeAsync(CancellationToken ct) => inner.ProbeAsync(ct);

        public Task<Stream> DownloadAsync(string downloadUrl, CancellationToken ct) => inner.DownloadAsync(downloadUrl, ct);

        public VideoGenerationCapabilities Describe(string model) => inner.Describe(model);
    }

    private sealed class RedirectingClient : IVideoGenerationClient
    {
        public Task<ExternalJobHandle> SubmitAsync(VideoGenerationRequest request, CancellationToken ct) => throw new NotSupportedException();

        public Task<ExternalJobStatus> PollAsync(ExternalJobHandle handle, CancellationToken ct) =>
            Task.FromResult(new ExternalJobStatus(ExternalJobState.Succeeded, "https://cdn.example.test/clip.mp4", null));

        public Task<VideoGenerationProbeResult> ProbeAsync(CancellationToken ct) => throw new NotSupportedException();

        public Task<Stream> DownloadAsync(string downloadUrl, CancellationToken ct) =>
            throw new HttpRequestException("redirect", null, HttpStatusCode.Found);

        public VideoGenerationCapabilities Describe(string model) => throw new NotSupportedException();
    }
}
