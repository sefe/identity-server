using System.Net;
using IdentityServer.Automation.Api.Infrastructure;
using IdentityServer.Automation.Shared;

namespace IdentityServer.Automation.Api.Deployed.M2M;

[TestFixture]
[Category(Categories.Deployed)]
[Category(Categories.M2M)]
public sealed class ClientCredentialsTests
{
    private const string ClientIdSymbol = "IDS_M2M_CLIENT_ID";
    private const string ClientSecretSymbol = "IDS_M2M_CLIENT_SECRET";
    private const string ClientCredentialsGrant = "client_credentials";
    private const string ExpectedAudience = "identityserver";
    private const string ClientsReadScope = "identityserver.clients.read";
    private const string ReportsReadScope = "identityserver.reports.read";
    private const string M2MClaim = "m2m";
    private const string M2MClaimValue = "True";
    private const string InvalidClient = "invalid_client";
    private const string InvalidScope = "invalid_scope";
    private const double LifetimeToleranceSeconds = 5;

    private ApiSuiteContext _ctx = null!;

    private string ClientId => _ctx.Settings.Require(ClientIdSymbol);

    private string ClientSecret => _ctx.Settings.Require(ClientSecretSymbol);

    [OneTimeSetUp]
    public void ResolveContext() => _ctx = ApiSuiteContext.For(Categories.M2M);

    [Test]
    public async Task Client_credentials_without_scope_issues_m2m_token()
    {
        const string where = "M2M-001 POST token_endpoint (client_credentials, no scope)";
        var id = ClientId;
        var secret = ClientSecret;

        var disco = await _ctx.Factory.GetDiscoveryAsync();
        Assert.That(disco.IsError, Is.False, $"M2M-001 discovery failed ({disco.ErrorType})");

        var t = await _ctx.Factory.ClientCredentialsAsync(id, secret);
        Assert.That(t.IsError, Is.False, $"{where}: expected success, got HTTP {(int)t.HttpStatusCode} error '{DiagnosticText.Excerpt(t.Error)}'");
        Assert.Multiple(() =>
        {
            Assert.That(t.TokenType, Is.EqualTo(AuthHeaders.BearerScheme), where + ": token_type");
            Assert.That(t.ExpiresIn, Is.GreaterThan(0), where + ": expires_in");
            Assert.That(string.IsNullOrEmpty(t.AccessToken), Is.False, where + ": access_token missing");
        });

        var j = JwtInspector.Parse(t.AccessToken!);
        var expectedIssuer = _ctx.Settings.IdsBaseUrl.AbsoluteUri.TrimEnd('/');
        var hasJwksUri = Uri.TryCreate(disco.JwksUri, UriKind.Absolute, out var jwksUri) && jwksUri.Scheme == Uri.UriSchemeHttps;
        Assert.That(hasJwksUri, Is.True, "M2M-001: discovery jwks_uri must be an absolute https URI");
        var signatureValid = await j.ValidateSignatureAsync(jwksUri!, expectedIssuer, _ctx.Factory.Http);
        Assert.That(signatureValid, Is.True, where + ": signature must validate against jwks_uri with the IDS_BASE_URL issuer");

        var issuedAt = j.IssuedAt;
        var expiresAt = j.ExpiresAt;
        var scopes = j.Scopes;
        Assert.Multiple(() =>
        {
            Assert.That(j.Issuer, Is.EqualTo(disco.Issuer), where + ": iss must equal the discovery issuer");
            Assert.That(j.ClientId, Is.EqualTo(id), where + ": client_id");
            Assert.That(j.Audiences, Does.Contain(ExpectedAudience), where + ": aud");
            Assert.That(j.Claim(M2MClaim), Is.EqualTo(M2MClaimValue), where + ": m2m claim");
            Assert.That(scopes, Does.Contain(ClientsReadScope), where + ": scope");
            Assert.That(scopes, Does.Contain(ReportsReadScope), where + ": scope");
            Assert.That(issuedAt.HasValue, Is.True, where + ": iat missing");
            Assert.That(expiresAt.HasValue, Is.True, where + ": exp missing");
        });

        var lifetimeSeconds = (expiresAt!.Value - issuedAt!.Value).TotalSeconds;
        Assert.That(
            Math.Abs(lifetimeSeconds - t.ExpiresIn),
            Is.LessThanOrEqualTo(LifetimeToleranceSeconds),
            where + ": exp - iat must match expires_in within 5 seconds");
    }

    [Test]
    public async Task Wrong_or_missing_secret_is_invalid_client()
    {
        var id = ClientId;

        var t = await _ctx.Factory.ClientCredentialsAsync(id, "wrong-" + _ctx.RunId8);
        ProblemDetailsAssert.AssertOAuthError(t, InvalidClient);

        var form = new[]
        {
            new KeyValuePair<string, string>("grant_type", ClientCredentialsGrant),
            new KeyValuePair<string, string>("client_id", id),
        };
        using var r = await _ctx.Factory.PostTokenRawAsync(form, basicClientId: null, basicSecret: null);
        await ProblemDetailsAssert.AssertOAuthErrorAsync(r, HttpStatusCode.BadRequest, InvalidClient);
    }

    [Test]
    public async Task Unknown_scope_is_invalid_scope()
    {
        var t = await _ctx.Factory.ClientCredentialsAsync(ClientId, ClientSecret, "nonexistent-" + _ctx.RunId8);
        ProblemDetailsAssert.AssertOAuthError(t, InvalidScope);
        Assert.That(t.AccessToken is null, Is.True, "M2M-003 POST token_endpoint: no access_token may be issued for an unknown scope");
    }
}
