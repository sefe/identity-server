using System.Net;
using System.Security.Cryptography;
using Duende.IdentityModel.Client;
using IdentityServer.Automation.Api.Infrastructure;
using IdentityServer.Automation.Shared;

namespace IdentityServer.Automation.Api.Deployed.Anonymous;

/// <summary>ANON-010, ANON-011, ANON-012: token, authorize and introspection endpoints without credentials.</summary>
[TestFixture]
[Category(Categories.Deployed)]
[Category(Categories.Anonymous)]
public sealed class TokenEndpointAnonymousTests
{
    private const string AlphaNumeric = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";
    private const string Base64UrlAlphabet = AlphaNumeric + "-_";
    private const string AdminClientId = "identityserver.admin";
    private const string AdminScope = "openid identityserver.admin";
    private const string ResponseTypeCode = "code";
    private const string GrantClientCredentials = "client_credentials";

    private static ApiSuiteContext Ctx => ApiSuiteContext.For(Categories.Anonymous);

    [Test]
    public async Task Token_endpoint_rejects_missing_or_unknown_client()
    {
        var ctx = Ctx;
        var ct = CancellationToken.None;
        var form = new Dictionary<string, string> { ["grant_type"] = GrantClientCredentials };

        using (var missing = await ctx.Factory.PostTokenRawAsync(form, null, null, ct))
        {
            await ProblemDetailsAssert.AssertOAuthErrorAsync(missing, HttpStatusCode.BadRequest, "invalid_request");
            var body = await missing.Content.ReadAsStringAsync(ct);
            Assert.That(body.Contains("access_token", StringComparison.Ordinal), Is.False, "token_endpoint without client returned access_token");
        }

        var unknownClientId = "automation-unknown-" + ctx.RunId8;
        var secret = RandomNumberGenerator.GetString(AlphaNumeric, 32);
        SecretRegistry.Register(secret);
        using (var unknown = await ctx.Factory.PostTokenRawAsync(form, unknownClientId, secret, ct))
        {
            await ProblemDetailsAssert.AssertOAuthErrorAsync(unknown, HttpStatusCode.BadRequest, "invalid_client");
            var body = await unknown.Content.ReadAsStringAsync(ct);
            Assert.That(body.Contains("access_token", StringComparison.Ordinal), Is.False, "token_endpoint with unknown client returned access_token");
        }
    }

    [Test]
    public async Task Authorize_never_redirects_to_unregistered_uri()
    {
        var ctx = Ctx;
        var ct = CancellationToken.None;
        var disco = await DiscoveryAsync(ctx, ct);
        Assert.That(string.IsNullOrEmpty(disco.AuthorizeEndpoint), Is.False, "discovery has no authorization_endpoint");

        var idsBase = ctx.Settings.IdsBaseUrl;
        var unregisteredRedirect = "https://unregistered-" + ctx.RunId8 + ".invalid/cb";
        var authorizeUrl = new RequestUrl(disco.AuthorizeEndpoint!).CreateAuthorizeUrl(
            clientId: AdminClientId,
            responseType: ResponseTypeCode,
            scope: AdminScope,
            redirectUri: unregisteredRedirect,
            state: Pkce.NewState(),
            codeChallenge: Pkce.Challenge(Pkce.CreateVerifier()),
            codeChallengeMethod: Pkce.MethodS256);

        using var response = await ctx.Factory.GetRawAsync(authorizeUrl, null, ct);
        var location = response.Headers.Location;
        if (location is not null)
        {
            var resolved = Resolve(idsBase, location);
            var sameHost = string.Equals(resolved.Host, idsBase.Host, StringComparison.OrdinalIgnoreCase);
            Assert.That(sameHost, Is.True, "authorize with unregistered redirect_uri sent Location off the IDS host");
        }

        var body = await response.Content.ReadAsStringAsync(ct);
        Assert.That(body.Contains("code=", StringComparison.Ordinal), Is.False, "authorize with unregistered redirect_uri exposed code=");
    }

    [Test]
    public async Task Introspection_requires_api_credentials()
    {
        var ctx = Ctx;
        var ct = CancellationToken.None;
        var disco = await DiscoveryAsync(ctx, ct);
        Assert.That(string.IsNullOrEmpty(disco.IntrospectionEndpoint), Is.False, "discovery has no introspection_endpoint");

        var token = RandomNumberGenerator.GetString(Base64UrlAlphabet, 43);
        SecretRegistry.Register(token);
        using var content = new FormUrlEncodedContent(new Dictionary<string, string> { ["token"] = token });
        using var response = await ctx.Factory.Http.PostAsync(new Uri(disco.IntrospectionEndpoint!, UriKind.Absolute), content, ct);

        Assert.That((int)response.StatusCode, Is.EqualTo(401), "POST introspection_endpoint without credentials");
        var body = await response.Content.ReadAsStringAsync(ct);
        Assert.That(body.Contains("\"active\":true", StringComparison.Ordinal), Is.False, "introspection_endpoint without credentials reported an active token");
    }

    private static async Task<DiscoveryDocumentResponse> DiscoveryAsync(ApiSuiteContext ctx, CancellationToken ct)
    {
        var disco = await ctx.Factory.GetDiscoveryAsync(ct);
        Assert.That(disco.IsError, Is.False, $"discovery failed ({disco.ErrorType})");
        return disco;
    }

    // On Unix a root-relative Location parses as an absolute file URI, so it is re-resolved as a relative reference.
    private static Uri Resolve(Uri baseUrl, Uri location) =>
        location.IsAbsoluteUri && !location.IsFile
            ? location
            : new Uri(baseUrl, new Uri(location.OriginalString, UriKind.Relative));
}
