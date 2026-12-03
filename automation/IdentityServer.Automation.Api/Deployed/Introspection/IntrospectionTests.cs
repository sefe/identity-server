using System.Buffers.Text;
using System.Globalization;
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using Duende.IdentityModel.Client;
using IdentityServer.Automation.Api.Infrastructure;
using IdentityServer.Automation.Shared;

namespace IdentityServer.Automation.Api.Deployed.Introspection;

[TestFixture]
[Category(Categories.Deployed)]
[Category(Categories.Introspection)]
public sealed class IntrospectionTests
{
    private const string ApiNameSymbol = "IDS_INTROSPECTION_API_NAME";
    private const string ApiSecretSymbol = "IDS_INTROSPECTION_API_SECRET";
    private const string ReferenceClientIdSymbol = "IDS_REFERENCE_CLIENT_ID";
    private const string ReferenceClientSecretSymbol = "IDS_REFERENCE_CLIENT_SECRET";
    private const string ClientIdClaim = "client_id";
    private const string SubjectClaim = "sub";
    private const string ExpiryClaim = "exp";
    private const int RandomTokenBytes = 32;
    private const int RandomTokenLength = 43;

    private ApiSuiteContext _ctx = null!;
    private string _api = null!;
    private string _apiSecret = null!;

    [OneTimeSetUp]
    public void ResolveContext()
    {
        _ctx = ApiSuiteContext.For(Categories.Introspection);
        _api = _ctx.Settings.Require(ApiNameSymbol);
        _apiSecret = _ctx.Settings.Require(ApiSecretSymbol);
    }

    [Test]
    public async Task Reference_token_introspects_active()
    {
        const string where = "INT-001";
        var clientId = _ctx.Settings.Require(ReferenceClientIdSymbol);
        var clientSecret = _ctx.Settings.Require(ReferenceClientSecretSymbol);

        var t = await _ctx.Factory.ClientCredentialsAsync(clientId, clientSecret);
        Assert.That(t.IsError, Is.False, $"{where} client_credentials for {ReferenceClientIdSymbol} failed ({t.ErrorType}): {Redactor.Truncate(Redactor.RedactText(t.Error), 256)}");
        var accessToken = t.AccessToken;
        Assert.That(string.IsNullOrEmpty(accessToken), Is.False, where + ": token response carries no access token");
        bool jwtShaped = accessToken!.Split('.').Length == 3;
        Assert.That(jwtShaped, Is.False, where + ": the reference client must receive an opaque token, not a JWT");

        var i = await _ctx.Factory.IntrospectAsync(_api, _apiSecret, accessToken);
        Assert.That(i.HttpStatusCode, Is.EqualTo(HttpStatusCode.OK), where + ": introspection status");
        Assert.That(i.IsActive, Is.True, where + ": a freshly issued reference token must introspect as active");

        var clientIds = ClaimValues(i, ClientIdClaim);
        var expValues = ClaimValues(i, ExpiryClaim);
        long exp = 0;
        var expParsed = expValues.Count == 1
            && long.TryParse(expValues[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out exp);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        Assert.Multiple(() =>
        {
            Assert.That(clientIds, Is.EqualTo(new[] { clientId }), where + ": client_id claim");
            Assert.That(expParsed, Is.True, where + ": exactly one numeric exp claim");
            Assert.That(exp, Is.GreaterThan(now), where + ": exp must be in the future");
        });
    }

    [Test]
    public async Task Unknown_token_is_inactive()
    {
        const string where = "INT-002";
        var unknown = RandomToken();
        Assert.That(unknown.Length, Is.EqualTo(RandomTokenLength), where + ": random token length");

        var i = await _ctx.Factory.IntrospectAsync(_api, _apiSecret, unknown);
        Assert.That(i.HttpStatusCode, Is.EqualTo(HttpStatusCode.OK), where + ": introspection status");
        var hasClientId = ClaimValues(i, ClientIdClaim).Count > 0;
        var hasSubject = ClaimValues(i, SubjectClaim).Count > 0;
        Assert.Multiple(() =>
        {
            Assert.That(i.IsActive, Is.False, where + ": an unknown token must introspect as inactive");
            Assert.That(hasClientId, Is.False, where + ": an inactive response must not carry client_id");
            Assert.That(hasSubject, Is.False, where + ": an inactive response must not carry sub");
        });
    }

    [Test]
    public async Task Wrong_api_secret_is_unauthorized()
    {
        const string where = "INT-003";
        var wrongSecret = "wrong-" + _ctx.RunId8;

        var i = await _ctx.Factory.IntrospectAsync(_api, wrongSecret, RandomToken());
        Assert.That(i.HttpStatusCode, Is.EqualTo(HttpStatusCode.Unauthorized), where + ": introspection with a wrong API secret");
    }

    private static string RandomToken() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(RandomTokenBytes));

    private static List<string> ClaimValues(TokenIntrospectionResponse response, string type) =>
        (response.Claims ?? Enumerable.Empty<Claim>())
            .Where(c => string.Equals(c.Type, type, StringComparison.Ordinal))
            .Select(c => c.Value)
            .ToList();
}
