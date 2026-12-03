using IdentityServer.Automation.Api.Infrastructure;
using IdentityServer.Automation.Shared;
using OidcConstants = Duende.IdentityModel.OidcConstants;

namespace IdentityServer.Automation.Api.Deployed.TokenExchange;

/// <summary>TX-008: a successful RFC 8693 exchange and the contract of the issued access token.</summary>
[TestFixture]
[Category(Categories.Deployed)]
[Category(Categories.TokenExchange)]
public sealed class TokenExchangeSuccessTests
{
    private const string TokenExchangeIdentityProvider = "tokenexchange";
    private const string IdpClaim = "idp";
    private const double MaxExchangedLifetimeSeconds = 259200;
    private const double ExpirySkewSeconds = 5;

    private ApiSuiteContext _ctx = null!;

    [SetUp]
    public void SetUp() => _ctx = ApiSuiteContext.For(Categories.TokenExchange);

    [Test]
    [Description("TX-008")]
    public async Task Exchange_issues_bounded_access_token()
    {
        var s = _ctx.Settings;
        var txClientId = s.Require(TokenExchangeSuiteSetUp.TxClientIdSymbol);
        var txSecret = s.Require(TokenExchangeSuiteSetUp.TxClientSecretSymbol);
        var subjectClientId = s.Require(TokenExchangeSuiteSetUp.SubjectClientIdSymbol);

        var now = DateTimeOffset.UtcNow;
        var t = await _ctx.Factory.TokenExchangeAsync(txClientId, txSecret, TxTokens.Subject, TokenTypes.AccessToken);
        Assert.That(
            t.IsError,
            Is.False,
            $"TX-008: token exchange failed ({t.ErrorType}, HTTP {(int)t.HttpStatusCode}, error '{DiagnosticText.Excerpt(t.Error)}')");
        Assert.That(string.IsNullOrEmpty(t.AccessToken), Is.False, "TX-008: exchange response has no access_token");
        Assert.That(t.TryGet(OidcConstants.TokenResponse.IssuedTokenType), Is.EqualTo(TokenTypes.AccessToken), "TX-008: issued_token_type");
        Assert.That(t.TokenType, Is.EqualTo(OidcConstants.TokenResponse.BearerTokenType), "TX-008: token_type");

        var subjectJwt = TxTokens.SubjectJwt;
        var subjectExpiry = subjectJwt.ExpiresAt;
        Assert.That(subjectExpiry.HasValue, Is.True, "TX-008: subject token has no exp claim");
        var bound = Math.Min((subjectExpiry!.Value - now).TotalSeconds + ExpirySkewSeconds, MaxExchangedLifetimeSeconds);
        Assert.That(t.ExpiresIn, Is.GreaterThan(0), "TX-008: expires_in must be positive");
        Assert.That((double)t.ExpiresIn, Is.LessThanOrEqualTo(bound), "TX-008: expires_in exceeds the subject lifetime or the 259200 s cap");

        var j = JwtInspector.Parse(t.AccessToken!);

        var disco = await _ctx.Factory.GetDiscoveryAsync(CancellationToken.None);
        Assert.That(
            disco.IsError,
            Is.False,
            $"TX-008: discovery failed ({disco.ErrorType}, error '{DiagnosticText.Excerpt(disco.Error)}')");
        Assert.That(string.IsNullOrEmpty(disco.JwksUri), Is.False, "TX-008: discovery has no jwks_uri");
        Assert.That(string.IsNullOrEmpty(disco.Issuer), Is.False, "TX-008: discovery has no issuer");
        var signatureValid = await j.ValidateSignatureAsync(new Uri(disco.JwksUri!, UriKind.Absolute), disco.Issuer!, _ctx.Factory.Http);
        Assert.That(signatureValid, Is.True, "TX-008: issued token signature or issuer does not validate against the discovery JWKS");

        var expectedSubject = subjectJwt.Oid ?? subjectJwt.Subject;
        Assert.That(j.Subject, Is.EqualTo(expectedSubject), "TX-008: sub must equal the subject token oid (or sub)");
        Assert.That(j.ClientId, Is.EqualTo(subjectClientId), "TX-008: client_id must equal IDS_TX_SUBJECT_CLIENT_ID");
        Assert.That(j.Claim(IdpClaim), Is.EqualTo(TokenExchangeIdentityProvider), "TX-008: idp");
        Assert.That(j.Act.HasValue, Is.False, "TX-008: act claim must be absent when no actor token is sent");
    }
}
