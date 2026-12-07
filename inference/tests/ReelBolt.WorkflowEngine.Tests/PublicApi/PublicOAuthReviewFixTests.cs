using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.ApiKeys;
using ReelBolt.Inference.Api.Services.OAuth;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Tenancy;
using Xunit;
using static ReelBolt.WorkflowEngine.Tests.ApiKeys.ApiKeyTestSupport;

namespace ReelBolt.WorkflowEngine.Tests.PublicApi;

public class PublicOAuthReviewFixTests
{
    private const string Redirect = "http://127.0.0.1:53121/callback";
    private const string Verifier = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789-._~";
    private const string Verification = "https://reelbolt.example/api/public/v1/oauth/device";

    private sealed class ManualTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Rig : IDisposable
    {
        public required InferenceApiDbContext Db { get; init; }
        public required PublicOAuthService OAuth { get; init; }
        public required ManualTime Time { get; init; }
        public required ServiceProvider Root { get; init; }
        public required ApplicationUser User { get; init; }
        public required Organization Org { get; init; }

        public void Dispose() => Root.Dispose();
    }

    private static async Task<Rig> NewRigAsync()
    {
        InferenceApiDbContext db = NewDb();
        (ApplicationUser user, Organization org) = await SeedCreatorAsync(db, OrganizationRole.Owner);
        ManualTime time = new();
        PublicOAuthService oauth = new(db, time);
        ServiceCollection services = new();
        services.AddLogging();
        services.AddSingleton<InferenceApiDbContext>(db);
        services.AddScoped<IPublicOAuthService>(_ => new PublicOAuthService(db, time));
        services.Configure<PublicApiOptions>(o => o.Enabled = true);
        services.AddAuthentication().AddScheme<AuthenticationSchemeOptions, ApiKeyAuthenticationHandler>(ApiKeyAuthentication.Scheme, _ => { });
        return new Rig { Db = db, OAuth = oauth, Time = time, Root = services.BuildServiceProvider(), User = user, Org = org };
    }

    private static async Task<AuthenticateResult> AuthenticateAsync(Rig rig, string token)
    {
        DefaultHttpContext context = new() { RequestServices = rig.Root.CreateScope().ServiceProvider };
        context.Request.Headers.Authorization = "Bearer " + token;
        context.Response.Body = new MemoryStream();
        return await context.AuthenticateAsync(ApiKeyAuthentication.Scheme);
    }

    private static async Task<string> ApproveAsync(Rig rig, string scope = "projects.read files.read")
    {
        PublicOAuthAuthorizeValidation validation = rig.OAuth.ValidateAuthorize(new PublicOAuthAuthorizeRequest(
            "code", PublicOAuthTokenCodec.ClientId, Redirect, scope, "state-1",
            PublicOAuthTokenCodec.ChallengeFor(Verifier), "S256"));
        validation = await rig.OAuth.BeginConsentAsync(validation, rig.User.Id, rig.Org.Id, default);
        PublicOAuthConsentResult consent = await rig.OAuth.DecideConsentAsync(validation.RequestId, rig.User.Id, true, default);
        return Uri.UnescapeDataString(consent.RedirectUri!.Split("code=")[1].Split('&')[0]);
    }

    private static async Task<PublicOAuthTokenSet> SignInAsync(Rig rig, string scope = "projects.read files.read")
    {
        string code = await ApproveAsync(rig, scope);
        (PublicOAuthTokenSet? tokens, PublicOAuthError? error) = await rig.OAuth.ExchangeAuthorizationCodeAsync(
            code, Redirect, PublicOAuthTokenCodec.ClientId, Verifier, null, default);
        error.Should().BeNull();
        return tokens!;
    }

    private static async Task InvalidateSessionsAsync(Rig rig)
    {
        rig.User.TokensInvalidatedAt = rig.Time.Now.UtcDateTime.AddMinutes(1);
        await rig.Db.SaveChangesAsync();
    }

    [Fact]
    public async Task An_access_token_issued_before_the_sessions_were_invalidated_is_refused_with_a_named_code()
    {
        using Rig rig = await NewRigAsync();
        PublicOAuthTokenSet tokens = await SignInAsync(rig);
        (await AuthenticateAsync(rig, tokens.AccessToken)).Succeeded.Should().BeTrue();

        await InvalidateSessionsAsync(rig);

        AuthenticateResult result = await AuthenticateAsync(rig, tokens.AccessToken);
        result.Succeeded.Should().BeFalse();
        result.Failure!.Message.Should().Be(ApiKeyAuthentication.OAuthRevoked);
    }

    [Fact]
    public async Task A_token_issued_after_the_invalidation_works_again()
    {
        using Rig rig = await NewRigAsync();
        await SignInAsync(rig);
        await InvalidateSessionsAsync(rig);
        rig.Time.Now = rig.Time.Now.AddMinutes(2);

        PublicOAuthTokenSet fresh = await SignInAsync(rig);

        (await AuthenticateAsync(rig, fresh.AccessToken)).Succeeded.Should().BeTrue();
    }

    [Fact]
    public async Task A_refresh_after_the_invalidation_revokes_the_whole_family_and_issues_nothing()
    {
        using Rig rig = await NewRigAsync();
        PublicOAuthTokenSet tokens = await SignInAsync(rig);
        await InvalidateSessionsAsync(rig);
        rig.Time.Now = rig.Time.Now.AddMinutes(2);

        (PublicOAuthTokenSet? refreshed, PublicOAuthError? error) = await rig.OAuth.RefreshAsync(
            tokens.RefreshToken, PublicOAuthTokenCodec.ClientId, null, default);

        refreshed.Should().BeNull();
        error!.Code.Should().Be("invalid_grant");
        rig.Db.PublicOAuthTokens.AsNoTracking().Should().OnlyContain(t => t.RevokedAt != null);
        rig.Db.PublicOAuthTokens.Count().Should().Be(2, "no new token was minted");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_suspended_user_or_organization_gets_403_at_the_API_and_no_refreshed_token(bool suspendUser)
    {
        using Rig rig = await NewRigAsync();
        PublicOAuthTokenSet tokens = await SignInAsync(rig);
        (await AuthenticateAsync(rig, tokens.AccessToken)).Succeeded.Should().BeTrue();

        if (suspendUser) rig.User.SuspendedAt = rig.Time.Now.UtcDateTime;
        else rig.Org.SuspendedAt = rig.Time.Now.UtcDateTime;
        await rig.Db.SaveChangesAsync();

        AuthenticateResult result = await AuthenticateAsync(rig, tokens.AccessToken);
        result.Succeeded.Should().BeFalse();
        result.Failure!.Message.Should().Be("ACCOUNT_SUSPENDED");

        (PublicOAuthTokenSet? refreshed, PublicOAuthError? error) = await rig.OAuth.RefreshAsync(
            tokens.RefreshToken, PublicOAuthTokenCodec.ClientId, null, default);
        refreshed.Should().BeNull();
        error!.Code.Should().Be("access_denied");

        rig.User.SuspendedAt = null;
        rig.Org.SuspendedAt = null;
        await rig.Db.SaveChangesAsync();
        (PublicOAuthTokenSet? after, PublicOAuthError? afterError) = await rig.OAuth.RefreshAsync(
            tokens.RefreshToken, PublicOAuthTokenCodec.ClientId, null, default);
        afterError.Should().BeNull("a hold must not revoke the grant");
        after.Should().NotBeNull();
    }

    [Fact]
    public async Task A_code_approved_before_the_invalidation_cannot_be_exchanged_after_it()
    {
        using Rig rig = await NewRigAsync();
        string code = await ApproveAsync(rig);
        await InvalidateSessionsAsync(rig);
        rig.Time.Now = rig.Time.Now.AddMinutes(2);

        (PublicOAuthTokenSet? tokens, PublicOAuthError? error) = await rig.OAuth.ExchangeAuthorizationCodeAsync(
            code, Redirect, PublicOAuthTokenCodec.ClientId, Verifier, null, default);

        tokens.Should().BeNull();
        error!.Code.Should().Be("invalid_grant");
    }

    [Fact]
    public async Task The_edge_names_a_revoked_and_an_expired_oauth_token_and_calls_an_unknown_one_invalid()
    {
        using Rig rig = await NewRigAsync();
        PublicOAuthTokenSet revoked = await SignInAsync(rig);
        await rig.OAuth.RevokeAsync(revoked.RefreshToken, PublicOAuthTokenCodec.ClientId, default);
        (await AuthenticateAsync(rig, revoked.AccessToken)).Failure!.Message.Should().Be(ApiKeyAuthentication.OAuthRevoked);

        PublicOAuthTokenSet expiring = await SignInAsync(rig);
        rig.Time.Now = rig.Time.Now.AddHours(2);
        (await AuthenticateAsync(rig, expiring.AccessToken)).Failure!.Message.Should().Be(ApiKeyAuthentication.OAuthExpired);

        string unknown = PublicOAuthTokenCodec.Generate(PublicOAuthTokenCodec.AccessPrefix);
        (await AuthenticateAsync(rig, unknown)).Failure!.Message.Should().Be(ApiKeyAuthentication.InvalidKey);
    }

    [Fact]
    public async Task A_narrower_requested_scope_is_what_the_token_and_its_refresh_chain_carry()
    {
        using Rig rig = await NewRigAsync();
        string code = await ApproveAsync(rig, "projects.read files.read");

        (PublicOAuthTokenSet? tokens, _) = await rig.OAuth.ExchangeAuthorizationCodeAsync(
            code, Redirect, PublicOAuthTokenCodec.ClientId, Verifier, "projects.read", default);

        tokens!.Scope.Should().Be("projects.read");
        (await rig.OAuth.VerifyAccessTokenAsync(tokens.AccessToken, default)).Token!.Scope.Should().Be("projects.read");

        (PublicOAuthTokenSet? widened, PublicOAuthError? error) = await rig.OAuth.RefreshAsync(
            tokens.RefreshToken, PublicOAuthTokenCodec.ClientId, "projects.read files.read", default);
        widened.Should().BeNull();
        error!.Code.Should().Be("invalid_scope");

        (PublicOAuthTokenSet? same, _) = await rig.OAuth.RefreshAsync(tokens.RefreshToken, PublicOAuthTokenCodec.ClientId, null, default);
        same!.Scope.Should().Be("projects.read", "the refresh chain stays at the narrower scope");
    }

    [Fact]
    public async Task Slow_down_widens_the_interval_and_a_poll_after_the_new_interval_is_pending_again()
    {
        using Rig rig = await NewRigAsync();
        (PublicOAuthDeviceCodeResponse? device, _) = await rig.OAuth.CreateDeviceCodeAsync(
            PublicOAuthTokenCodec.ClientId, "projects.read", Verification, default);
        int Interval() => rig.Db.PublicOAuthDeviceCodes.AsNoTracking().Single().IntervalSeconds;

        (await rig.OAuth.PollDeviceCodeAsync(device!.DeviceCode, PublicOAuthTokenCodec.ClientId, default)).Error!.Code
            .Should().Be("authorization_pending");
        Interval().Should().Be(PublicOAuthGrantTypes.DeviceIntervalSeconds);

        (await rig.OAuth.PollDeviceCodeAsync(device.DeviceCode, PublicOAuthTokenCodec.ClientId, default)).Error!.Code
            .Should().Be("slow_down");
        Interval().Should().Be(PublicOAuthGrantTypes.DeviceIntervalSeconds + PublicOAuthGrantTypes.SlowDownIncrementSeconds);

        (await rig.OAuth.PollDeviceCodeAsync(device.DeviceCode, PublicOAuthTokenCodec.ClientId, default)).Error!.Code
            .Should().Be("slow_down");
        Interval().Should().Be(PublicOAuthGrantTypes.DeviceIntervalSeconds + 2 * PublicOAuthGrantTypes.SlowDownIncrementSeconds);

        rig.Time.Now = rig.Time.Now.AddSeconds(Interval() + 1);
        (await rig.OAuth.PollDeviceCodeAsync(device.DeviceCode, PublicOAuthTokenCodec.ClientId, default)).Error!.Code
            .Should().Be("authorization_pending");
    }

    [Fact]
    public async Task A_device_code_that_issued_tokens_cannot_issue_again()
    {
        using Rig rig = await NewRigAsync();
        (PublicOAuthDeviceCodeResponse? device, _) = await rig.OAuth.CreateDeviceCodeAsync(
            PublicOAuthTokenCodec.ClientId, "projects.read", Verification, default);
        (await rig.OAuth.DecideDeviceAsync(device!.UserCode, rig.User.Id, rig.Org.Id, true, default)).Should().BeTrue();
        rig.Time.Now = rig.Time.Now.AddSeconds(6);

        (PublicOAuthTokenSet? first, _) = await rig.OAuth.PollDeviceCodeAsync(device.DeviceCode, PublicOAuthTokenCodec.ClientId, default);
        first.Should().NotBeNull();
        rig.Time.Now = rig.Time.Now.AddSeconds(6);
        (PublicOAuthTokenSet? second, PublicOAuthError? error) = await rig.OAuth.PollDeviceCodeAsync(
            device.DeviceCode, PublicOAuthTokenCodec.ClientId, default);

        second.Should().BeNull();
        error!.Code.Should().Be("invalid_grant");
        rig.Db.PublicOAuthTokens.Count(t => t.Kind == "access").Should().Be(1);
    }

    [Fact]
    public async Task Two_refreshes_racing_on_one_token_end_with_the_family_revoked()
    {
        using Rig rig = await NewRigAsync();
        PublicOAuthTokenSet tokens = await SignInAsync(rig);
        (PublicOAuthTokenSet? winner, _) = await rig.OAuth.RefreshAsync(tokens.RefreshToken, PublicOAuthTokenCodec.ClientId, null, default);
        winner.Should().NotBeNull();

        (PublicOAuthTokenSet? loser, PublicOAuthError? error) = await rig.OAuth.RefreshAsync(
            tokens.RefreshToken, PublicOAuthTokenCodec.ClientId, null, default);

        loser.Should().BeNull();
        error!.Code.Should().Be("invalid_grant");
        (await AuthenticateAsync(rig, winner!.AccessToken)).Failure!.Message.Should().Be(ApiKeyAuthentication.OAuthRevoked);
    }
}
