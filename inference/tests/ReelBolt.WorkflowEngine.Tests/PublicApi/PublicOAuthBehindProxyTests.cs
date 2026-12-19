using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using AwesomeAssertions;
using ReelBolt.Inference.Api.Controllers.PublicApi.OAuth;
using ReelBolt.Inference.Api.Services.OAuth;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.PublicApi;

public sealed partial class PublicOAuthHttpTests
{
    private const string StagingOrigin = "http://localhost:28080";

    private static Dictionary<string, string?> StagingSettings() => new() { ["OutputLinks:PublicBaseUrl"] = StagingOrigin };

    private static async Task<Host> StartBehindProxyAsync(string locale, Dictionary<string, string?>? settings)
    {
        Host host = await Host.StartAsync(settings);
        host.HostHeader = "localhost";
        host.Locale = locale;
        return host;
    }

    private static async Task<(string RequestId, string Token)> OpenConsentAsync(Host host)
    {
        (string html, string token) = await ReadPageAsync(await host.GetAsync(AuthorizeUrl()));
        return (RequestField().Match(html).Groups[1].Value, token);
    }

    private static async Task<(string UserCode, string Token)> OpenDeviceAsync(Host host)
    {
        JsonNode device = await host.PostJsonAsync($"{Base}/device/code",
            new() { ["client_id"] = PublicOAuthTokenCodec.ClientId, ["scope"] = "projects.read" }, 200);
        string userCode = device["user_code"]!.GetValue<string>();
        (_, string token) = await ReadPageAsync(await host.GetAsync($"{Base}/device?user_code={userCode}"));
        return (userCode, token);
    }

    [Theory]
    [InlineData("en", "approve")]
    [InlineData("en", "deny")]
    [InlineData("it", "approve")]
    [InlineData("it", "deny")]
    public async Task The_consent_post_passes_behind_a_proxy_on_a_non_default_port(string locale, string decision)
    {
        await using Host host = await StartBehindProxyAsync(locale, StagingSettings());
        (string requestId, string token) = await OpenConsentAsync(host);

        HttpResponseMessage response = await host.PostAsync($"{Base}/authorize/consent",
            new() { ["__RequestVerificationToken"] = token, ["request_id"] = requestId, ["decision"] = decision },
            origin: StagingOrigin);

        response.StatusCode.Should().Be(HttpStatusCode.Redirect);
    }

    [Theory]
    [InlineData("en", "approve")]
    [InlineData("en", "deny")]
    [InlineData("it", "approve")]
    [InlineData("it", "deny")]
    public async Task The_device_post_passes_behind_a_proxy_on_a_non_default_port(string locale, string decision)
    {
        await using Host host = await StartBehindProxyAsync(locale, StagingSettings());
        (string userCode, string token) = await OpenDeviceAsync(host);

        HttpResponseMessage response = await host.PostAsync($"{Base}/device",
            new() { ["__RequestVerificationToken"] = token, ["user_code"] = userCode, ["decision"] = decision, ["confirm_code"] = "yes" },
            origin: StagingOrigin);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync()).Should().NotContain(PublicOAuthAuthorizeController.CsrfFailedCode);
    }

    [Theory]
    [InlineData("http://localhost:28081")]
    [InlineData("http://other.example:28080")]
    [InlineData("https://localhost:28080")]
    [InlineData("http://localhost")]
    public async Task A_different_port_host_or_scheme_is_refused_when_a_public_base_url_is_configured(string origin)
    {
        await using Host host = await StartBehindProxyAsync("en", StagingSettings());
        (string requestId, string token) = await OpenConsentAsync(host);

        HttpResponseMessage response = await host.PostAsync($"{Base}/authorize/consent",
            new() { ["__RequestVerificationToken"] = token, ["request_id"] = requestId, ["decision"] = "approve" },
            origin: origin);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await response.Content.ReadAsStringAsync()).Should().Contain(PublicOAuthAuthorizeController.CsrfFailedCode);
    }

    [Fact]
    public async Task A_missing_origin_is_refused_when_a_public_base_url_is_configured()
    {
        await using Host host = await StartBehindProxyAsync("en", StagingSettings());
        (string requestId, string token) = await OpenConsentAsync(host);

        HttpResponseMessage response = await host.PostAsync($"{Base}/authorize/consent",
            new() { ["__RequestVerificationToken"] = token, ["request_id"] = requestId, ["decision"] = "approve" },
            origin: null);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Without_a_public_base_url_the_request_host_still_decides()
    {
        await using Host host = await Host.StartAsync();
        (string requestId, string token) = await OpenConsentAsync(host);
        Dictionary<string, string> form = new() { ["__RequestVerificationToken"] = token, ["request_id"] = requestId, ["decision"] = "approve" };

        (await host.PostAsync($"{Base}/authorize/consent", form, origin: StagingOrigin)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await host.PostAsync($"{Base}/authorize/consent", form)).StatusCode.Should().Be(HttpStatusCode.Redirect);
    }
}
