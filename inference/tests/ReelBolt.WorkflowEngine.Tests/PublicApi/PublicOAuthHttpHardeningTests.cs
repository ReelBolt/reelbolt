using System;
using System.Net;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using AwesomeAssertions;
using ReelBolt.Inference.Api.Controllers.PublicApi.OAuth;
using ReelBolt.Inference.Api.Services.OAuth;
using ReelBolt.Shared.Tenancy;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.PublicApi;

public sealed partial class PublicOAuthHttpTests
{
    [Fact]
    public async Task The_device_code_verification_uri_uses_the_configured_public_base_url()
    {
        await using Host host = await Host.StartAsync(new() { ["OutputLinks:PublicBaseUrl"] = "https://app.example.com/" });

        JsonNode device = await host.PostJsonAsync($"{Base}/device/code",
            new() { ["client_id"] = PublicOAuthTokenCodec.ClientId, ["scope"] = "projects.read" }, 200);

        device["verification_uri"]!.GetValue<string>().Should().Be("https://app.example.com" + PublicOAuthGrantTypes.VerificationPath);
        device["verification_uri_complete"]!.GetValue<string>().Should().StartWith("https://app.example.com" + PublicOAuthGrantTypes.VerificationPath);
    }

    [Fact]
    public async Task A_same_host_origin_on_another_port_is_refused_on_the_consent_post()
    {
        await using Host host = await Host.StartAsync();
        (_, string token) = await ReadPageAsync(await host.GetAsync(AuthorizeUrl()));
        Uri own = new(host.Origin);
        string otherPort = $"{own.Scheme}://{own.Host}:{own.Port + 1}";

        HttpResponseMessage response = await host.PostAsync($"{Base}/authorize/consent",
            new() { ["__RequestVerificationToken"] = token, ["request_id"] = Guid.NewGuid().ToString(), ["decision"] = "approve" },
            origin: otherPort);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await response.Content.ReadAsStringAsync()).Should().Contain(PublicOAuthAuthorizeController.CsrfFailedCode);
    }

    [Fact]
    public async Task A_member_approving_an_admin_scope_device_code_is_told_the_role_is_not_enough()
    {
        await using Host host = await Host.StartAsync(role: OrganizationRole.Member);
        JsonNode device = await host.PostJsonAsync($"{Base}/device/code",
            new() { ["client_id"] = PublicOAuthTokenCodec.ClientId, ["scope"] = "projects.read webhooks.manage" }, 200);
        string userCode = device["user_code"]!.GetValue<string>();
        (_, string token) = await ReadPageAsync(await host.GetAsync($"{Base}/device?user_code={userCode}"));

        HttpResponseMessage response = await host.PostAsync($"{Base}/device",
            new() { ["__RequestVerificationToken"] = token, ["user_code"] = userCode, ["decision"] = "approve", ["confirm_code"] = "yes" });

        string html = await response.Content.ReadAsStringAsync();
        html.Should().Contain("owner or admin");
        html.Should().NotContain("not valid");
    }

    [Fact]
    public async Task A_consent_post_with_an_expired_session_signs_in_and_returns_to_the_authorize_page()
    {
        await using Host host = await Host.StartAsync();
        (string html, string token) = await ReadPageAsync(await host.GetAsync(AuthorizeUrl()));
        string requestId = RequestField().Match(html).Groups[1].Value;

        HttpResponseMessage response = await host.PostAsync($"{Base}/authorize/consent",
            new() { ["__RequestVerificationToken"] = token, ["request_id"] = requestId, ["decision"] = "approve" }, session: null);

        response.StatusCode.Should().Be(HttpStatusCode.Redirect);
        string next = Query(new Uri("http://x" + response.Headers.Location!), "next");
        next.Should().StartWith($"{Base}/authorize?response_type=code&client_id={PublicOAuthTokenCodec.ClientId}");
        next.Should().Contain("state=st-1");
    }

    [Fact]
    public async Task A_device_post_with_an_expired_session_signs_in_and_returns_to_the_device_page_with_the_code()
    {
        await using Host host = await Host.StartAsync();
        JsonNode device = await host.PostJsonAsync($"{Base}/device/code",
            new() { ["client_id"] = PublicOAuthTokenCodec.ClientId, ["scope"] = "projects.read" }, 200);
        string userCode = device["user_code"]!.GetValue<string>();
        (_, string token) = await ReadPageAsync(await host.GetAsync($"{Base}/device?user_code={userCode}"));

        HttpResponseMessage response = await host.PostAsync($"{Base}/device",
            new() { ["__RequestVerificationToken"] = token, ["user_code"] = userCode, ["decision"] = "approve" }, session: null);

        response.StatusCode.Should().Be(HttpStatusCode.Redirect);
        response.Headers.Location!.ToString().Should().Be(
            "/app/login?next=" + Uri.EscapeDataString($"{Base}/device?user_code={PublicOAuthTokenCodec.NormalizeUserCode(userCode)}"));
    }
}
