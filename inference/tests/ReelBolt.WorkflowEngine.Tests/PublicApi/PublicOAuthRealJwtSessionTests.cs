using System;
using System.Buffers.Text;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ReelBolt.Inference.Api;
using ReelBolt.Inference.Api.Controllers.PublicApi.OAuth;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Auth;
using ReelBolt.Inference.Api.Services.OAuth;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Tenancy;
using Xunit;
using static ReelBolt.WorkflowEngine.Tests.ApiKeys.ApiKeyTestSupport;

namespace ReelBolt.WorkflowEngine.Tests.PublicApi;

public sealed class PublicOAuthRealJwtSessionTests
{
    private const string Base = "/api/public/v1/oauth";
    private const string SigningKey = "test-session-signing-key-0123456789abcdef";
    private const string Issuer = "reelbolt-test";
    private const string Audience = "reelbolt-test-clients";
    private const string Verifier = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789-._~";

    private sealed class OnlyAuthorizeController : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
        {
            foreach (var controller in feature.Controllers.Where(c => c.AsType() != typeof(PublicOAuthAuthorizeController)).ToList())
                feature.Controllers.Remove(controller);
        }
    }

    private sealed class Host(WebApplication app, HttpClient client, string dbName, string origin, ApplicationUser user, Organization org) : IAsyncDisposable
    {
        public Guid UserId => user.Id;

        public void UseToken(bool? mustChangePassword)
        {
            client.DefaultRequestHeaders.Remove("Authorization");
            client.DefaultRequestHeaders.Add("Authorization", "Bearer " + GoSessionToken(user, org, mustChangePassword));
        }

        public async Task MutateAsync(Action<InferenceApiDbContext> mutate)
        {
            using InferenceApiDbContext db = NewDb(dbName);
            mutate(db);
            await db.SaveChangesAsync();
        }

        public string Snapshot()
        {
            using InferenceApiDbContext db = NewDb(dbName);
            return string.Join('\n',
                db.PublicOAuthAuthorizationCodes.IgnoreQueryFilters().OrderBy(r => r.Id).AsEnumerable().Select(r => $"code {r.Id} {r.CodeHash} {r.ConsumedAt}")
                    .Concat(db.PublicOAuthDeviceCodes.IgnoreQueryFilters().OrderBy(r => r.Id).AsEnumerable().Select(r => $"device {r.Id} {r.Status} {r.UserId} {r.OrganizationId} {r.ConsumedAt}"))
                    .Concat(db.PublicOAuthTokens.IgnoreQueryFilters().OrderBy(r => r.Id).AsEnumerable().Select(r => $"grant {r.Id}")));
        }

        public static async Task<Host> StartAsync()
        {
            string dbName = Guid.NewGuid().ToString();
            ApplicationUser user;
            Organization org;
            using (InferenceApiDbContext seed = NewDb(dbName))
            {
                (user, org) = await SeedCreatorAsync(seed, OrganizationRole.Owner);
                user.MustChangePassword = false;
                await seed.SaveChangesAsync();
            }

            WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Test" });
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Jwt:SigningKey"] = SigningKey,
                ["Jwt:Issuer"] = Issuer,
                ["Jwt:Audience"] = Audience
            });
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0));
            builder.Services.AddControllers().ConfigureApplicationPartManager(m =>
            {
                m.ApplicationParts.Add(new AssemblyPart(typeof(PublicOAuthAuthorizeController).Assembly));
                m.FeatureProviders.Add(new OnlyAuthorizeController());
            });
            builder.Services.AddMemoryCache();
            builder.Services.AddSingleton<MembershipValidator>();
            builder.Services.AddInferenceApiAuthentication(builder.Configuration);
            builder.Services.AddAuthorization();
            builder.Services.AddAntiforgery(PublicOAuthAntiforgery.Configure);
            builder.Services.AddScoped(_ => NewDb(dbName));
            builder.Services.AddScoped<IPublicOAuthService>(sp => new PublicOAuthService(sp.GetRequiredService<InferenceApiDbContext>()));
            builder.Services.AddSingleton<PublicOAuthAttemptLimiter>();
            builder.Services.AddSingleton(new PublicApiTrustedProxies(""));

            WebApplication app = builder.Build();
            app.UseAuthentication();
            app.UseAuthorization();
            app.MapControllers();
            await app.StartAsync();

            string origin = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
            HttpClient client = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = true }) { BaseAddress = new Uri(origin) };
            client.DefaultRequestHeaders.Add("Authorization", "Bearer " + GoSessionToken(user, org, false));
            client.DefaultRequestHeaders.Add("Origin", origin.TrimEnd('/'));
            return new Host(app, client, dbName, origin, user, org);
        }

        private static string GoSessionToken(ApplicationUser user, Organization org, bool? mustChangePassword)
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            string header = Encode(new { alg = "HS256", typ = "JWT" });
            Dictionary<string, object> claims = new()
            {
                ["sub"] = user.Id.ToString(),
                ["email"] = user.Email,
                ["org"] = org.Id.ToString(),
                ["orgRole"] = "Owner",
                ["platformAdmin"] = false,
                ["isAdmin"] = false,
                ["emailVerified"] = true,
                ["termsVersion"] = "1",
                ["iss"] = Issuer,
                ["aud"] = new[] { Audience },
                ["iat"] = now,
                ["exp"] = now + 600
            };
            if (mustChangePassword is { } claim) claims["mustChangePassword"] = claim;
            string payload = Encode(claims);
            byte[] signature = HMACSHA256.HashData(Encoding.UTF8.GetBytes(SigningKey), Encoding.ASCII.GetBytes(header + "." + payload));
            return header + "." + payload + "." + Base64Url.EncodeToString(signature);
        }

        private static string Encode(object value) => Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(value));

        public async Task<string> DeviceUserCodeAsync()
        {
            using InferenceApiDbContext db = NewDb(dbName);
            (PublicOAuthDeviceCodeResponse? device, _) = await new PublicOAuthService(db).CreateDeviceCodeAsync(
                PublicOAuthTokenCodec.ClientId, "projects.read", origin + Base + "/device", default);
            return device!.UserCode;
        }

        public Task<HttpResponseMessage> GetAsync(string url) => client.GetAsync(url);

        public Task<HttpResponseMessage> PostAsync(string url, Dictionary<string, string> form) =>
            client.PostAsync(url, new FormUrlEncodedContent(form));

        public async ValueTask DisposeAsync()
        {
            client.Dispose();
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    private static string AuthorizeUrl() =>
        Base + "/authorize?response_type=code&client_id=" + Uri.EscapeDataString(PublicOAuthTokenCodec.ClientId)
        + "&redirect_uri=" + Uri.EscapeDataString("http://127.0.0.1:53121/callback")
        + "&scope=projects.read&state=s&code_challenge=" + PublicOAuthTokenCodec.ChallengeFor(Verifier)
        + "&code_challenge_method=S256";

    private static async Task<string> AssertAnswerAsync(HttpResponseMessage response, HttpStatusCode expected, string contains)
    {
        string body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(expected, "Location was {0} and body was {1}", response.Headers.Location, body);
        body.Should().Contain(contains);
        return body;
    }

    private static string Field(string html, string name) =>
        WebUtility.HtmlDecode(Regex.Match(html, $"name=\"{name}\" value=\"([^\"]*)\"").Groups[1].Value);

    [Fact]
    public async Task A_real_session_token_opens_the_consent_page()
    {
        await using Host host = await Host.StartAsync();

        await AssertAnswerAsync(await host.GetAsync(AuthorizeUrl()), HttpStatusCode.OK, "Authorize ReelBolt CLI");
    }

    [Fact]
    public async Task A_real_session_token_opens_the_device_page()
    {
        await using Host host = await Host.StartAsync();
        string code = await host.DeviceUserCodeAsync();

        await AssertAnswerAsync(await host.GetAsync(Base + "/device?user_code=" + Uri.EscapeDataString(code)), HttpStatusCode.OK, "confirm_code");
    }

    [Fact]
    public async Task A_real_session_token_reaches_the_csrf_check_and_then_approves_consent()
    {
        await using Host host = await Host.StartAsync();
        await AssertAnswerAsync(
            await host.PostAsync(Base + "/authorize/consent", new() { ["decision"] = "approve" }),
            HttpStatusCode.Forbidden, PublicOAuthAuthorizeController.CsrfFailedCode);

        string html = await AssertAnswerAsync(await host.GetAsync(AuthorizeUrl()), HttpStatusCode.OK, "request_id");
        HttpResponseMessage approved = await host.PostAsync(Base + "/authorize/consent", new()
        {
            [PublicOAuthAntiforgery.FormFieldName] = Field(html, PublicOAuthAntiforgery.FormFieldName),
            ["request_id"] = Field(html, "request_id"),
            ["decision"] = "approve"
        });

        approved.StatusCode.Should().Be(HttpStatusCode.Redirect);
        approved.Headers.Location!.ToString().Should().StartWith("http://127.0.0.1:53121/callback?").And.Contain("code=");
    }

    [Fact]
    public async Task A_real_session_token_reaches_the_csrf_check_and_then_approves_a_device_code()
    {
        await using Host host = await Host.StartAsync();
        string code = await host.DeviceUserCodeAsync();
        await AssertAnswerAsync(
            await host.PostAsync(Base + "/device", new() { ["user_code"] = code, ["decision"] = "approve" }),
            HttpStatusCode.Forbidden, PublicOAuthAuthorizeController.CsrfFailedCode);

        string html = await AssertAnswerAsync(
            await host.GetAsync(Base + "/device?user_code=" + Uri.EscapeDataString(code)), HttpStatusCode.OK, "confirm_code");
        await AssertAnswerAsync(await host.PostAsync(Base + "/device", new()
        {
            [PublicOAuthAntiforgery.FormFieldName] = Field(html, PublicOAuthAntiforgery.FormFieldName),
            ["user_code"] = code,
            ["confirm_code"] = "yes",
            ["decision"] = "approve"
        }), HttpStatusCode.OK, "Approved");
    }

    public enum Gate
    {
        ClaimTrueDbFalse,
        ClaimAbsentDbTrue,
        TermsNeverAccepted,
        OnlyOlderTermsAccepted
    }

    public static TheoryData<string, Gate> GatedActions()
    {
        TheoryData<string, Gate> data = new();
        foreach (string action in new[] { "get-authorize", "post-consent-approve", "post-consent-deny", "get-device", "post-device-approve", "post-device-deny" })
            foreach (Gate gate in Enum.GetValues<Gate>())
                data.Add(action, gate);
        return data;
    }

    private static LegalAcceptance Accepted(Guid userId, string version, int minutesAgo) => new()
    {
        Id = Guid.NewGuid(),
        UserId = userId,
        Document = LegalDocument.Terms,
        Version = version,
        AcceptedAt = DateTime.UtcNow.AddMinutes(-minutesAgo)
    };

    private static async Task ApplyAsync(Host host, Gate gate)
    {
        switch (gate)
        {
            case Gate.ClaimTrueDbFalse:
                host.UseToken(true);
                break;
            case Gate.ClaimAbsentDbTrue:
                host.UseToken(null);
                await host.MutateAsync(db => db.ApplicationUsers.Find(host.UserId)!.MustChangePassword = true);
                break;
            default:
                await host.MutateAsync(db =>
                {
                    db.LegalDocumentVersions.Add(new LegalDocumentVersion { Document = LegalDocument.Terms, Version = "2" });
                    if (gate == Gate.OnlyOlderTermsAccepted) db.LegalAcceptances.Add(Accepted(host.UserId, "1", 5));
                });
                break;
        }
    }

    [Theory]
    [MemberData(nameof(GatedActions))]
    public async Task A_gated_session_is_redirected_and_nothing_is_written(string action, Gate gate)
    {
        await using Host host = await Host.StartAsync();
        string userCode = await host.DeviceUserCodeAsync();
        string deviceUrl = Base + "/device?user_code=" + Uri.EscapeDataString(userCode);
        string consentHtml = await AssertAnswerAsync(await host.GetAsync(AuthorizeUrl()), HttpStatusCode.OK, "request_id");
        string deviceHtml = await AssertAnswerAsync(await host.GetAsync(deviceUrl), HttpStatusCode.OK, "confirm_code");
        string before = host.Snapshot();
        await ApplyAsync(host, gate);

        string decision = action.EndsWith("deny", StringComparison.Ordinal) ? "deny" : "approve";
        (HttpResponseMessage response, string next) = action switch
        {
            "get-authorize" => (await host.GetAsync(AuthorizeUrl()), AuthorizeUrl()),
            "get-device" => (await host.GetAsync(deviceUrl), deviceUrl),
            "post-consent-approve" or "post-consent-deny" => (await host.PostAsync(Base + "/authorize/consent", new()
            {
                [PublicOAuthAntiforgery.FormFieldName] = Field(consentHtml, PublicOAuthAntiforgery.FormFieldName),
                ["request_id"] = Field(consentHtml, "request_id"),
                ["decision"] = decision,
                ["next"] = "//evil.example"
            }), AuthorizeUrl()),
            _ => (await host.PostAsync(Base + "/device", new()
            {
                [PublicOAuthAntiforgery.FormFieldName] = Field(deviceHtml, PublicOAuthAntiforgery.FormFieldName),
                ["user_code"] = userCode,
                ["confirm_code"] = "yes",
                ["decision"] = decision,
                ["next"] = "//evil.example"
            }), Base + "/device?user_code=" + Uri.EscapeDataString(PublicOAuthTokenCodec.NormalizeUserCode(userCode)))
        };

        string page = gate is Gate.ClaimTrueDbFalse or Gate.ClaimAbsentDbTrue ? "/app/change-password" : "/app/accept-terms";
        response.StatusCode.Should().Be(HttpStatusCode.Redirect);
        response.Headers.Location!.OriginalString.Should().Be(page + "?next=" + Uri.EscapeDataString(next));
        host.Snapshot().Should().Be(before);
    }

    [Fact]
    public async Task The_password_gate_comes_before_the_terms_gate()
    {
        await using Host host = await Host.StartAsync();
        await ApplyAsync(host, Gate.TermsNeverAccepted);
        await ApplyAsync(host, Gate.ClaimTrueDbFalse);

        HttpResponseMessage response = await host.GetAsync(AuthorizeUrl());

        response.Headers.Location!.OriginalString.Should().StartWith("/app/change-password?next=");
    }

    [Fact]
    public async Task A_gated_consent_for_a_row_that_is_not_the_callers_has_no_next()
    {
        await using Host host = await Host.StartAsync();
        string html = await AssertAnswerAsync(await host.GetAsync(AuthorizeUrl()), HttpStatusCode.OK, "request_id");
        await ApplyAsync(host, Gate.TermsNeverAccepted);

        HttpResponseMessage response = await host.PostAsync(Base + "/authorize/consent", new()
        {
            [PublicOAuthAntiforgery.FormFieldName] = Field(html, PublicOAuthAntiforgery.FormFieldName),
            ["request_id"] = Guid.NewGuid().ToString(),
            ["decision"] = "approve"
        });

        response.StatusCode.Should().Be(HttpStatusCode.Redirect);
        response.Headers.Location!.OriginalString.Should().Be("/app/accept-terms");
    }

    [Fact]
    public async Task A_session_that_accepted_the_current_terms_opens_the_consent_page()
    {
        await using Host host = await Host.StartAsync();
        await ApplyAsync(host, Gate.OnlyOlderTermsAccepted);
        await host.MutateAsync(db => db.LegalAcceptances.Add(Accepted(host.UserId, "2", 1)));
        host.UseToken(null);

        await AssertAnswerAsync(await host.GetAsync(AuthorizeUrl()), HttpStatusCode.OK, "Authorize ReelBolt CLI");
    }

    [Fact]
    public async Task A_session_whose_user_row_is_gone_is_signed_out()
    {
        await using Host host = await Host.StartAsync();
        await host.MutateAsync(db => db.ApplicationUsers.Remove(db.ApplicationUsers.Find(host.UserId)!));

        HttpResponseMessage response = await host.GetAsync(AuthorizeUrl());

        response.StatusCode.Should().Be(HttpStatusCode.Redirect);
        response.Headers.Location!.OriginalString.Should().StartWith("/app/login?next=");
    }
}
