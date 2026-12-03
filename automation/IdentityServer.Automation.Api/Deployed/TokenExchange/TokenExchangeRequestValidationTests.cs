using System.Net;
using IdentityServer.Automation.Api.Infrastructure;
using IdentityServer.Automation.Shared;

namespace IdentityServer.Automation.Api.Deployed.TokenExchange;

/// <summary>TX-001..003: RFC 8693 request-shape and client-authentication errors with exact OAuth error codes.</summary>
[TestFixture]
[Category(Categories.Deployed)]
[Category(Categories.TokenExchange)]
public sealed class TokenExchangeRequestValidationTests
{
    private const string InvalidRequest = "invalid_request";
    private const string InvalidClient = "invalid_client";
    private const string IdTokenType = "urn:ietf:params:oauth:token-type:id_token";
    private const int OversizedTokenLength = 4097;

    private ApiSuiteContext _ctx = null!;

    [SetUp]
    public void SetUp() => _ctx = ApiSuiteContext.For(Categories.TokenExchange);

    [Test]
    [Description("TX-001")]
    [TestCase(null)]
    [TestCase(IdTokenType)]
    public async Task Subject_token_type_missing_or_unsupported(string? subjectTokenType)
    {
        var form = TxForm.Build(TxTokens.Subject, subjectTokenType);
        using var r = await TxForm.PostAsync(_ctx, form);
        await ProblemDetailsAssert.AssertOAuthErrorAsync(r, HttpStatusCode.BadRequest, InvalidRequest);
    }

    [Test]
    [Description("TX-002")]
    public async Task Subject_token_missing_or_oversized()
    {
        var missing = TxForm.Build(subject: null, subjectType: TokenTypes.AccessToken);
        using (var missingResponse = await TxForm.PostAsync(_ctx, missing))
        {
            await ProblemDetailsAssert.AssertOAuthErrorAsync(missingResponse, HttpStatusCode.BadRequest, InvalidRequest);
        }

        var oversized = TxForm.Build(new string('a', OversizedTokenLength), TokenTypes.AccessToken);
        using var oversizedResponse = await TxForm.PostAsync(_ctx, oversized);
        await ProblemDetailsAssert.AssertOAuthErrorAsync(oversizedResponse, HttpStatusCode.BadRequest, InvalidRequest);
    }

    [Test]
    [Description("TX-003")]
    public async Task Wrong_tx_client_secret()
    {
        var form = TxForm.Build(TxTokens.Subject, TokenTypes.AccessToken);
        using var r = await TxForm.PostAsync(_ctx, form, "wrong-" + _ctx.RunId8);
        await ProblemDetailsAssert.AssertOAuthErrorAsync(r, HttpStatusCode.BadRequest, InvalidClient);
    }
}
