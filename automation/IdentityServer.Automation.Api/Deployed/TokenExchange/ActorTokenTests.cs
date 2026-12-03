using System.Net;
using System.Text.Json;
using IdentityServer.Automation.Api.Infrastructure;
using IdentityServer.Automation.Shared;

namespace IdentityServer.Automation.Api.Deployed.TokenExchange;

/// <summary>TX-009..011: RFC 8693 actor-token validation and delegation with an act claim.</summary>
[TestFixture]
[Category(Categories.Deployed)]
[Category(Categories.TokenExchange)]
public sealed class ActorTokenTests
{
    private const string InvalidRequest = "invalid_request";
    private const string InvalidClient = "invalid_client";
    private const string ActorTokenParameter = "actor_token";
    private const string ActorTokenTypeParameter = "actor_token_type";
    private const int OversizedTokenLength = 4097;
    private const double MaxExchangedLifetimeSeconds = 259200;
    private const double ExpirySkewSeconds = 5;

    private ApiSuiteContext _ctx = null!;

    [SetUp]
    public void SetUp() => _ctx = ApiSuiteContext.For(Categories.TokenExchange);

    [Test]
    [Description("TX-009")]
    public async Task Actor_token_requires_type_and_bounded_length()
    {
        var untyped = TxForm.Build(TxTokens.Subject, TokenTypes.AccessToken, actor: TxTokens.M2M, actorType: null);
        using (var missingType = await TxForm.PostAsync(_ctx, untyped))
        {
            await ProblemDetailsAssert.AssertOAuthErrorAsync(missingType, HttpStatusCode.BadRequest, InvalidRequest);
        }

        var oversized = TxForm.Build(
            TxTokens.Subject,
            TokenTypes.AccessToken,
            actor: new string('a', OversizedTokenLength),
            actorType: TokenTypes.AccessToken);
        using var tooLong = await TxForm.PostAsync(_ctx, oversized);
        await ProblemDetailsAssert.AssertOAuthErrorAsync(tooLong, HttpStatusCode.BadRequest, InvalidRequest);
    }

    [Test]
    [Description("TX-010")]
    public async Task Foreign_client_actor_is_rejected()
    {
        var form = TxForm.Build(TxTokens.Subject, TokenTypes.AccessToken, actor: TxTokens.M2M, actorType: TokenTypes.AccessToken);
        using var r = await TxForm.PostAsync(_ctx, form);
        await ProblemDetailsAssert.AssertOAuthErrorAsync(r, HttpStatusCode.BadRequest, InvalidClient);
    }

    [Test]
    [Description("TX-011")]
    public async Task Own_client_actor_produces_act_claim()
    {
        var s = _ctx.Settings;
        var txClientId = s.Require(TokenExchangeSuiteSetUp.TxClientIdSymbol);
        var txSecret = s.Require(TokenExchangeSuiteSetUp.TxClientSecretSymbol);

        var actor = await _ctx.Factory.ClientCredentialsAsync(txClientId, txSecret);
        Assert.That(
            actor.IsError,
            Is.False,
            $"TX-011: actor client credentials failed ({actor.ErrorType}, HTTP {(int)actor.HttpStatusCode}, error '{DiagnosticText.Excerpt(actor.Error)}')");
        Assert.That(string.IsNullOrEmpty(actor.AccessToken), Is.False, "TX-011: actor response has no access_token");

        var now = DateTimeOffset.UtcNow;
        var t = await _ctx.Factory.TokenExchangeAsync(
            txClientId,
            txSecret,
            TxTokens.Subject,
            TokenTypes.AccessToken,
            extra: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [ActorTokenParameter] = actor.AccessToken!,
                [ActorTokenTypeParameter] = TokenTypes.AccessToken,
            });
        Assert.That(
            t.IsError,
            Is.False,
            $"TX-011: token exchange failed ({t.ErrorType}, HTTP {(int)t.HttpStatusCode}, error '{DiagnosticText.Excerpt(t.Error)}')");
        Assert.That(string.IsNullOrEmpty(t.AccessToken), Is.False, "TX-011: exchange response has no access_token");

        var subjectExpiry = TxTokens.SubjectJwt.ExpiresAt;
        Assert.That(subjectExpiry.HasValue, Is.True, "TX-011: subject token has no exp claim");
        var bound = Math.Min((subjectExpiry!.Value - now).TotalSeconds + ExpirySkewSeconds, MaxExchangedLifetimeSeconds);
        Assert.That(t.ExpiresIn, Is.GreaterThan(0), "TX-011: expires_in must be positive");
        Assert.That((double)t.ExpiresIn, Is.LessThanOrEqualTo(bound), "TX-011: expires_in exceeds the subject lifetime or the 259200 s cap");

        var j = JwtInspector.Parse(t.AccessToken!);
        var act = j.Act;
        Assert.That(act is { ValueKind: JsonValueKind.Object }, Is.True, "TX-011: act claim is missing or not a JSON object");
        var actClientId = act!.Value.TryGetProperty("client_id", out var clientIdElement) && clientIdElement.ValueKind == JsonValueKind.String
            ? clientIdElement.GetString()
            : null;
        Assert.That(actClientId, Is.EqualTo(txClientId), "TX-011: act.client_id");
    }
}
