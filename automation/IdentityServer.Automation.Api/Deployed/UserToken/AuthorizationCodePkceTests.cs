using System.Net;
using System.Text.Json;
using IdentityServer.Automation.Api.Infrastructure;
using IdentityServer.Automation.Api.Infrastructure.Contracts;
using IdentityServer.Automation.Shared;

namespace IdentityServer.Automation.Api.Deployed.UserToken;

/// <summary>USR-001..004: Admin Portal authorization code flow with PKCE, verifier mismatch, code replay and Reader denial on the IDS API.</summary>
[TestFixture]
[Category(Categories.Deployed)]
[Category(Categories.UserToken)]
public sealed class AuthorizationCodePkceTests
{
    private const string IdsAudience = "identityserver";
    private const string AdminScope = "identityserver.admin";
    private const string ReaderRoleClaim = "Reader";
    private const string InvalidGrant = "invalid_grant";

    private static ApiSuiteContext Ctx => ApiSuiteContext.For(Categories.UserToken);

    [Test]
    [Property("ScenarioId", "USR-001")]
    public async Task Reader_code_flow_issues_admin_token()
    {
        var ctx = Ctx;
        var c = await CaptureCodeAsync(ctx);

        using var r = await AdminCode.RedeemAsync(ctx, c.Code!, c.Verifier);
        var token = await ReadAccessTokenAsync(r, "code redemption");

        var j = JwtInspector.Parse(token);
        var discovery = await ctx.Factory.GetDiscoveryAsync();
        Assert.That(discovery.IsError, Is.False, "discovery document could not be read");
        var issuer = discovery.Issuer;
        var jwksUri = discovery.JwksUri;
        Assert.That(string.IsNullOrWhiteSpace(issuer), Is.False, "discovery document has no issuer");
        Assert.That(string.IsNullOrWhiteSpace(jwksUri), Is.False, "discovery document has no jwks_uri");

        var signatureValid = await j.ValidateSignatureAsync(new Uri(jwksUri!, UriKind.Absolute), issuer!, ctx.Factory.Http);

        Assert.Multiple(() =>
        {
            Assert.That(signatureValid, Is.True, "access token signature is not valid against the published JWKS");
            Assert.That(j.Issuer, Is.EqualTo(issuer), "access token issuer");
            Assert.That(j.Audiences, Does.Contain(IdsAudience), "access token audiences");
            Assert.That(j.Scopes, Does.Contain(AdminScope), "access token scopes");
            Assert.That(j.Roles, Does.Contain(ReaderRoleClaim), "access token roles");
        });
    }

    [Test]
    [Property("ScenarioId", "USR-002")]
    public async Task Wrong_verifier_is_invalid_grant()
    {
        var ctx = Ctx;
        var c = await CaptureCodeAsync(ctx);
        var wrongVerifier = Pkce.CreateVerifier();
        SecretRegistry.Register(wrongVerifier);
        Assert.That(string.Equals(wrongVerifier, c.Verifier, StringComparison.Ordinal), Is.False, "the replacement verifier must differ from the captured one");

        using var r = await AdminCode.RedeemAsync(ctx, c.Code!, wrongVerifier);
        await ProblemDetailsAssert.AssertOAuthErrorAsync(r, HttpStatusCode.BadRequest, InvalidGrant);
    }

    [Test]
    [Property("ScenarioId", "USR-003")]
    public async Task Code_replay_is_invalid_grant()
    {
        var ctx = Ctx;
        var c = await CaptureCodeAsync(ctx);

        using (var first = await AdminCode.RedeemAsync(ctx, c.Code!, c.Verifier))
        {
            await ReadAccessTokenAsync(first, "first redemption");
        }

        using var replay = await AdminCode.RedeemAsync(ctx, c.Code!, c.Verifier);
        await ProblemDetailsAssert.AssertOAuthErrorAsync(replay, HttpStatusCode.BadRequest, InvalidGrant);
    }

    [Test]
    [Property("ScenarioId", "USR-004")]
    public async Task Reader_token_is_forbidden_on_ids_search()
    {
        var ctx = Ctx;
        var t = await ctx.GetUserAccessTokenAsync(ApiSuiteContext.ReaderRole);
        var ids = new IdsManagementApiClient(ctx.Factory.Http, _ => Task.FromResult<string?>(t));

        using var r = await ids.SearchClientsAsync(new IdsClientSearchRequest(IdsAudience));
        Assert.That((int)r.StatusCode, Is.EqualTo((int)HttpStatusCode.Forbidden), $"POST {IdsRoutes.ClientsSearch} with a Reader user token");
    }

    private static async Task<AuthorizeCapture> CaptureCodeAsync(ApiSuiteContext ctx)
    {
        var c = await AdminCode.CaptureReaderAsync(ctx);
        Assert.That(c.Error, Is.Null, "authorize redirect carried an OAuth error");
        Assert.That(c.Code != null, Is.True, "authorize redirect carried no code");
        Assert.That(c.Verifier != null, Is.True, "capture has no PKCE verifier");
        return c;
    }

    private static async Task<string> ReadAccessTokenAsync(HttpResponseMessage r, string what)
    {
        Assert.That((int)r.StatusCode, Is.EqualTo((int)HttpStatusCode.OK), $"{what}: token endpoint status");
        var body = await ProblemDetailsAssert.ReadJsonAsync(r);
        var token = body.ValueKind == JsonValueKind.Object
            && body.TryGetProperty("access_token", out var element)
            && element.ValueKind == JsonValueKind.String
                ? element.GetString()
                : null;
        SecretRegistry.Register(token);
        Assert.That(string.IsNullOrEmpty(token), Is.False, $"{what}: response has no access_token");
        return token!;
    }
}
