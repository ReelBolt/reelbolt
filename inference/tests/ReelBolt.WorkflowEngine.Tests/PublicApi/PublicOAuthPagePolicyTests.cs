using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using AwesomeAssertions;
using ReelBolt.Inference.Api.Services.OAuth;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.PublicApi;

public sealed partial class PublicOAuthHttpTests
{
    private static async Task<string> AssertStyledPageAsync(HttpResponseMessage response, int status, string formAction)
    {
        string html = await response.Content.ReadAsStringAsync();
        ((int)response.StatusCode).Should().Be(status, html);
        response.Content.Headers.ContentType!.MediaType.Should().Be("text/html");

        MatchCollection styles = Regex.Matches(html, "<style>(.*?)</style>", RegexOptions.Singleline);
        styles.Should().ContainSingle();
        string style = styles[0].Groups[1].Value;
        style.Should().NotContain("\r");
        string hash = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(style)));

        response.Headers.GetValues("Content-Security-Policy").Should().Equal(
            $"default-src 'none'; style-src 'sha256-{hash}'; base-uri 'none'; frame-ancestors 'none'; form-action {formAction}");
        html.Should().NotContain("unsafe-inline")
            .And.NotContain("style=")
            .And.NotContain("<script")
            .And.NotContain("<link")
            .And.NotContain("url(")
            .And.NotContain("@import");
        html.Should().Contain("<meta name=\"color-scheme\" content=\"light dark\">")
            .And.Contain("prefers-color-scheme: dark")
            .And.Contain("<svg")
            .And.Contain(">ReelBolt</h1>");
        return html;
    }

    [Theory]
    [InlineData("http://127.0.0.1:53121/callback", "http://127.0.0.1:53121")]
    [InlineData("http://127.0.0.1:40999/callback", "http://127.0.0.1:40999")]
    [InlineData("http://[::1]:53122/callback", "http://*:53122")]
    public async Task The_consent_page_allows_its_form_to_reach_only_self_and_the_requests_loopback_origin(string redirect, string origin)
    {
        await using Host host = await Host.StartAsync();

        await AssertStyledPageAsync(await host.GetAsync(AuthorizeUrl(redirect)), 200, $"'self' {origin}");
    }

    [Fact]
    public async Task The_device_entry_page_carries_the_policy()
    {
        await using Host host = await Host.StartAsync();

        await AssertStyledPageAsync(await host.GetAsync($"{Base}/device"), 200, "'self'");
        string invalid = await AssertStyledPageAsync(await host.GetAsync($"{Base}/device?user_code=ZZZZ-ZZZZ"), 200, "'self'");
        invalid.Should().Contain("That code is not valid");
    }

    [Theory]
    [InlineData("approve", "Approved. You can return to your terminal.")]
    [InlineData("deny", "Denied. You can return to your terminal.")]
    public async Task The_device_approval_page_and_its_outcomes_carry_the_policy(string decision, string notice)
    {
        await using Host host = await Host.StartAsync();
        JsonNode device = await host.PostJsonAsync($"{Base}/device/code",
            new() { ["client_id"] = PublicOAuthTokenCodec.ClientId, ["scope"] = "projects.read" }, 200);
        string userCode = device["user_code"]!.GetValue<string>();

        string page = await AssertStyledPageAsync(await host.GetAsync($"{Base}/device?user_code={userCode}"), 200, "'self'");
        string token = TokenField().Match(page).Groups[1].Value;

        string unconfirmed = await AssertStyledPageAsync(await host.PostAsync($"{Base}/device",
            new() { ["__RequestVerificationToken"] = token, ["user_code"] = userCode, ["decision"] = "approve" }), 400, "'self'");
        unconfirmed.Should().Contain("Confirm that the code matches");

        string outcome = await AssertStyledPageAsync(await host.PostAsync($"{Base}/device",
            new() { ["__RequestVerificationToken"] = token, ["user_code"] = userCode, ["decision"] = decision, ["confirm_code"] = "yes" }), 200, "'self'");
        outcome.Should().Contain(notice);
    }

    [Fact]
    public async Task The_400_and_403_error_pages_carry_the_policy_without_any_form_target()
    {
        await using Host host = await Host.StartAsync();

        await AssertStyledPageAsync(await host.GetAsync(AuthorizeUrl("https://evil.example/callback")), 400, "'none'");
        await AssertStyledPageAsync(await host.GetAsync(AuthorizeUrl(), session: "api_key"), 403, "'none'");
        await AssertStyledPageAsync(await host.PostAsync($"{Base}/authorize/consent",
            new() { ["request_id"] = Guid.NewGuid().ToString(), ["decision"] = "approve" }), 403, "'none'");
        (_, string token) = await ReadPageAsync(await host.GetAsync(AuthorizeUrl()));
        await AssertStyledPageAsync(await host.PostAsync($"{Base}/authorize/consent",
            new() { ["__RequestVerificationToken"] = token, ["request_id"] = Guid.NewGuid().ToString(), ["decision"] = "approve" }), 400, "'none'");
    }

    [Fact]
    public async Task The_429_error_page_carries_the_policy()
    {
        await using Host host = await Host.StartAsync();

        HttpResponseMessage last = null!;
        for (int i = 0; i < 22; i++) last = await host.GetAsync($"{Base}/device?user_code=ZZZZ-ZZZZ");

        await AssertStyledPageAsync(last, 429, "'none'");
    }
}
