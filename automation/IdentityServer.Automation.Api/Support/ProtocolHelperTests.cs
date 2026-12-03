using System.Text.Json;
using System.Text.RegularExpressions;
using IdentityServer.Automation.Api.Infrastructure;
using IdentityServer.Automation.Shared;

namespace IdentityServer.Automation.Api.Support;

/// <summary>API-SUP-004 (JwtInspector helpers) and API-SUP-009 (RFC 7636 PKCE). No network, no environment inputs.</summary>
[TestFixture]
[Category(Categories.EnvironmentFree)]
public sealed class ProtocolHelperTests
{
    private const string Rfc7636Verifier = "dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk";
    private const string Rfc7636Challenge = "E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM";
    private const string SampleSignature = "c2lnbmF0dXJl";
    private const string TwoSegmentInput = "aGVhZGVy.cGF5bG9hZA";
    private static readonly Regex UnreservedVerifier = new("^[A-Za-z0-9._~-]{43,128}$", RegexOptions.CultureInvariant);

    [Test]
    public void FirstAudienceIsTheFirstAudValue()
    {
        var token = Inspect(new Dictionary<string, object> { ["aud"] = new[] { "a", "b" } });

        Assert.Multiple(() =>
        {
            Assert.That(token.Audiences, Is.EqualTo(new[] { "a", "b" }));
            Assert.That(token.FirstAudience, Is.EqualTo("a"));
        });
        Assert.DoesNotThrow(() => JwtInspector.AssertFirstAudienceExactly(token, "a"));
        Assert.Throws<AssertionException>(() => JwtInspector.AssertFirstAudienceExactly(token, "b"));
    }

    [Test]
    public void TxIssuerPreconditionAcceptsTheIdentityServerPrefix()
    {
        var token = Inspect(new Dictionary<string, object> { ["iss"] = "https://identityserver.x" });

        Assert.DoesNotThrow(() => JwtInspector.AssertTxIssuerPrecondition(token));
    }

    [TestCase("https://evil")]
    [TestCase("http://identityserver.x")]
    public void TxIssuerPreconditionRejectsOtherIssuers(string issuer)
    {
        var token = Inspect(new Dictionary<string, object> { ["iss"] = issuer });

        var ex = Assert.Throws<AssertionException>(() => JwtInspector.AssertTxIssuerPrecondition(token));
        Assert.That(ex!.Message, Is.EqualTo("TX-ISSUER-PREFIX"));
    }

    [Test]
    public void TxIssuerPreconditionRejectsAMissingIssuer()
    {
        var token = Inspect(new Dictionary<string, object> { ["sub"] = "s" });

        var ex = Assert.Throws<AssertionException>(() => JwtInspector.AssertTxIssuerPrecondition(token));
        Assert.That(ex!.Message, Is.EqualTo("TX-ISSUER-PREFIX"));
    }

    [Test]
    public void ActClaimExposesTheActorClientId()
    {
        var token = Inspect(new Dictionary<string, object>
        {
            ["act"] = new Dictionary<string, object> { ["client_id"] = "c" },
        });

        var act = token.Act;
        Assert.That(act, Is.Not.Null);
        var hasClientId = act!.Value.TryGetProperty("client_id", out var clientId) && clientId.ValueKind == JsonValueKind.String;
        Assert.Multiple(() =>
        {
            Assert.That(hasClientId, Is.True, "act.client_id is a string");
            Assert.That(hasClientId ? clientId.GetString() : null, Is.EqualTo("c"));
        });
    }

    [Test]
    public void ActIsNullWhenTheClaimIsAbsent()
    {
        var token = Inspect(new Dictionary<string, object> { ["sub"] = "s" });

        Assert.That(token.Act, Is.Null);
    }

    [Test]
    public void ScopeAsStringOrArrayGivesTheSameScopes()
    {
        var fromString = Inspect(new Dictionary<string, object> { ["scope"] = "openid api1" });
        var fromArray = Inspect(new Dictionary<string, object> { ["scope"] = new[] { "openid", "api1" } });

        Assert.Multiple(() =>
        {
            Assert.That(fromString.Scopes, Is.EqualTo(new[] { "openid", "api1" }));
            Assert.That(fromArray.Scopes, Is.EqualTo(fromString.Scopes));
        });
    }

    [Test]
    public void TamperSignatureChangesOnlyTheThirdSegment()
    {
        var jwt = JwtInspector.BuildUnsigned(new Dictionary<string, object> { ["sub"] = "s" }) + SampleSignature;
        var original = jwt.Split('.');
        Assert.That(original, Has.Length.EqualTo(3), "fixture token has three segments");

        var tampered = JwtInspector.TamperSignature(jwt);
        var changed = tampered.Split('.');
        Assert.That(changed, Has.Length.EqualTo(3), "tampered token keeps three segments");

        Assert.Multiple(() =>
        {
            Assert.That(string.Equals(changed[0], original[0], StringComparison.Ordinal), Is.True, "header segment unchanged");
            Assert.That(string.Equals(changed[1], original[1], StringComparison.Ordinal), Is.True, "payload segment unchanged");
            Assert.That(string.Equals(changed[2], original[2], StringComparison.Ordinal), Is.False, "signature segment changed");
            Assert.That(changed[2].Length, Is.EqualTo(original[2].Length), "signature length preserved");
            Assert.That(string.Equals(JwtInspector.TamperSignature(jwt), tampered, StringComparison.Ordinal), Is.True, "tampering is deterministic");
        });
    }

    [Test]
    public void TamperSignatureRejectsATwoSegmentInput()
    {
        Assert.Throws<AssertionException>(() => JwtInspector.TamperSignature(TwoSegmentInput));
    }

    [Test]
    public void ChallengeMatchesTheRfc7636AppendixBVector()
    {
        Assert.That(Pkce.Challenge(Rfc7636Verifier), Is.EqualTo(Rfc7636Challenge));
    }

    [Test]
    public void CreateVerifierUsesTheUnreservedCharsetWithinTheAllowedLength()
    {
        var first = Pkce.CreateVerifier();
        var second = Pkce.CreateVerifier();

        Assert.Multiple(() =>
        {
            Assert.That(first.Length, Is.InRange(43, 128), "verifier length");
            Assert.That(UnreservedVerifier.IsMatch(first), Is.True, "verifier uses only unreserved characters");
            Assert.That(UnreservedVerifier.IsMatch(second), Is.True, "second verifier uses only unreserved characters");
            Assert.That(string.Equals(first, second, StringComparison.Ordinal), Is.False, "verifiers are random");
            Assert.That(Pkce.Challenge(first).Length, Is.EqualTo(43), "S256 challenge length");
        });
    }

    private static JwtInspector Inspect(IDictionary<string, object> claims) =>
        JwtInspector.Parse(JwtInspector.BuildUnsigned(claims));
}
