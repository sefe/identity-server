using System.Net;
using IdentityServer.Automation.Api.Infrastructure;
using IdentityServer.Automation.Shared;

namespace IdentityServer.Automation.Api.Deployed.TokenExchange;

/// <summary>TX-004..007: rejected subject tokens, each with its single source-backed OAuth error code.</summary>
[TestFixture]
[Category(Categories.Deployed)]
[Category(Categories.TokenExchange)]
public sealed class SubjectTokenValidationTests
{
    private const string InvalidRequest = "invalid_request";
    private const string InvalidClient = "invalid_client";
    private const string GarbageCase = "garbage";
    private const string TamperedCase = "tampered";
    private const string GarbageSubject = "aaa.bbb.ccc";
    private const string StepsFile = "steps.txt";
    private static readonly string[] EntraPresenceClaims = { "iss", "aud", "oid", "appid", "scp" };

    private ApiSuiteContext _ctx = null!;

    [SetUp]
    public void SetUp() => _ctx = ApiSuiteContext.For(Categories.TokenExchange);

    [TestCase(GarbageCase)]
    [TestCase(TamperedCase)]
    [Description("TX-004")]
    public async Task Malformed_or_tampered_subject(string variant)
    {
        var subject = variant switch
        {
            GarbageCase => GarbageSubject,
            TamperedCase => JwtInspector.TamperSignature(TxTokens.Subject),
            _ => throw new ArgumentOutOfRangeException(nameof(variant), variant, "unknown TX-004 variant"),
        };

        using var r = await TxForm.PostAsync(_ctx, TxForm.Build(subject, TokenTypes.AccessToken));
        await ProblemDetailsAssert.AssertOAuthErrorAsync(r, HttpStatusCode.BadRequest, InvalidRequest);
    }

    [Test]
    [Description("TX-005")]
    public async Task M2M_subject_is_rejected()
    {
        using var r = await TxForm.PostAsync(_ctx, TxForm.Build(TxTokens.M2M, TokenTypes.AccessToken));
        await ProblemDetailsAssert.AssertOAuthErrorAsync(r, HttpStatusCode.BadRequest, InvalidRequest);
    }

    [Test]
    [Description("TX-006")]
    public async Task Foreign_audience_subject_is_rejected()
    {
        using var r = await TxForm.PostAsync(_ctx, TxForm.Build(TxTokens.ForeignAudience, TokenTypes.AccessToken));
        await ProblemDetailsAssert.AssertOAuthErrorAsync(r, HttpStatusCode.BadRequest, InvalidClient);
    }

    [Test]
    [Description("TX-007")]
    public async Task Entra_app_only_subject_is_rejected()
    {
        string entraSubject;
        try
        {
            entraSubject = await _ctx.Entra.GetAppOnlySubjectTokenAsync();
        }
        catch (PrerequisiteException ex)
        {
            Assert.Fail(string.Join("; ", ex.Codes));
            return;
        }

        var je = JwtInspector.Parse(entraSubject);
        var presence = string.Join(", ", EntraPresenceClaims.Select(name => name + "=" + (je.Claims(name).Count > 0 ? "true" : "false")));
        DiagnosticsSink.ForCurrentTest(_ctx.Settings).AppendLine(StepsFile, "TX-007 entra subject claim presence: " + presence);

        using var r = await TxForm.PostAsync(_ctx, TxForm.Build(entraSubject, TokenTypes.AccessToken));
        await ProblemDetailsAssert.AssertOAuthErrorAsync(r, HttpStatusCode.BadRequest, InvalidRequest);
    }
}
