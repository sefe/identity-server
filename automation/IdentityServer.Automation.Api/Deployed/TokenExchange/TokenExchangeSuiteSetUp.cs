using IdentityServer.Automation.Api.Infrastructure;
using IdentityServer.Automation.Shared;

namespace IdentityServer.Automation.Api.Deployed.TokenExchange;

/// <summary>
/// TokenExchange suite set-up. ENTRA_TENANT_ID, ENTRA_SUBJECT_CLIENT_ID, ENTRA_SUBJECT_CLIENT_SECRET and ENTRA_SUBJECT_SCOPE are
/// required by the whole suite in suites.json: when any of them is absent the base prerequisite guard fails every TokenExchange
/// test with PREREQ_MISSING before this hook runs. This file never reads them. The Entra app-only subject token is acquired
/// lazily by TX-007 through ctx.Entra.GetAppOnlySubjectTokenAsync, so an Entra token endpoint failure at run time fails only TX-007.
/// </summary>
[SetUpFixture]
public sealed class TokenExchangeSuiteSetUp : ApiSuiteFixtureBase
{
    internal const string TxClientIdSymbol = "IDS_TX_CLIENT_ID";
    internal const string TxClientSecretSymbol = "IDS_TX_CLIENT_SECRET";
    internal const string SubjectClientIdSymbol = "IDS_TX_SUBJECT_CLIENT_ID";
    internal const string SubjectRedirectSymbol = "IDS_TX_SUBJECT_REDIRECT_URI";
    internal const string SubjectScopeSymbol = "IDS_TX_SUBJECT_SCOPE";

    protected override string SuiteName => Categories.TokenExchange;

    protected override async Task OnContextReadyAsync(ApiSuiteContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        try
        {
            await AcquireSuiteTokensAsync(ctx);
        }
        catch (PrerequisiteException ex)
        {
            Assert.Fail(string.Join("; ", ex.Codes));
        }
        catch (EntraLoginFailedException ex)
        {
            Assert.Fail(ex.Code);
        }
    }

    private static async Task AcquireSuiteTokensAsync(ApiSuiteContext ctx)
    {
        var s = ctx.Settings;
        var txClientId = s.Require(TxClientIdSymbol);
        var subjectClientId = s.Require(SubjectClientIdSymbol);

        var subject = await ctx.GetUserAccessTokenAsync(
            ApiSuiteContext.ReaderRole,
            new UserTokenRequest(subjectClientId, s.RequireRedirectHost(SubjectRedirectSymbol), s.Require(SubjectScopeSymbol)));
        var subjectJwt = JwtInspector.Parse(subject);
        JwtInspector.AssertTxIssuerPrecondition(subjectJwt);
        JwtInspector.AssertFirstAudienceExactly(subjectJwt, txClientId);
        if (string.IsNullOrEmpty(subjectJwt.Oid ?? subjectJwt.Subject)
            || !string.Equals(subjectJwt.ClientId, subjectClientId, StringComparison.Ordinal))
        {
            Assert.Fail(PrerequisiteCodes.Invalid + ":" + SubjectClientIdSymbol);
        }

        var foreign = await ctx.GetUserAccessTokenAsync(ApiSuiteContext.ReaderRole);
        if (string.Equals(JwtInspector.Parse(foreign).FirstAudience, txClientId, StringComparison.Ordinal))
        {
            Assert.Fail(PrerequisiteCodes.Invalid + ":" + ApiSuiteContext.AdminRedirectSymbol);
        }

        var m2m = await ctx.GetM2MTokenAsync();

        TxTokens.Subject = subject;
        TxTokens.SubjectJwt = subjectJwt;
        TxTokens.ForeignAudience = foreign;
        TxTokens.M2M = m2m;
    }
}

/// <summary>Suite tokens set once by TokenExchangeSuiteSetUp. Messages name the member only, never a value.</summary>
internal static class TxTokens
{
    private static string? _subject;
    private static JwtInspector? _subjectJwt;
    private static string? _foreignAudience;
    private static string? _m2m;

    /// <summary>Reader token from the IDS_TX_SUBJECT_* client; its first audience is IDS_TX_CLIENT_ID.</summary>
    public static string Subject
    {
        get => Read(ref _subject, nameof(Subject));
        set => InitOnce(ref _subject, value, nameof(Subject));
    }

    public static JwtInspector SubjectJwt
    {
        get => Read(ref _subjectJwt, nameof(SubjectJwt));
        set => InitOnce(ref _subjectJwt, value, nameof(SubjectJwt));
    }

    /// <summary>Reader token from the Admin portal client; its first audience is not IDS_TX_CLIENT_ID.</summary>
    public static string ForeignAudience
    {
        get => Read(ref _foreignAudience, nameof(ForeignAudience));
        set => InitOnce(ref _foreignAudience, value, nameof(ForeignAudience));
    }

    public static string M2M
    {
        get => Read(ref _m2m, nameof(M2M));
        set => InitOnce(ref _m2m, value, nameof(M2M));
    }

    private static T Read<T>(ref T? field, string name)
        where T : class =>
        Volatile.Read(ref field) ?? throw new AssertionException("TokenExchange suite token not initialised: " + name);

    private static void InitOnce<T>(ref T? field, T value, string name)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(value, name);
        if (Interlocked.CompareExchange(ref field, value, null) is not null)
        {
            throw new InvalidOperationException("TokenExchange suite token already set: " + name);
        }
    }
}

/// <summary>Raw RFC 8693 token-exchange requests for the TokenExchange tests, posted with the IDS_TX_CLIENT_* credentials.</summary>
internal static class TxForm
{
    public const string GrantType = "urn:ietf:params:oauth:grant-type:token-exchange";

    /// <summary>Builds the form with grant_type first. Null members are omitted; empty strings are sent as given.</summary>
    public static List<KeyValuePair<string, string>> Build(
        string? subject = null,
        string? subjectType = null,
        string? actor = null,
        string? actorType = null)
    {
        var form = new List<KeyValuePair<string, string>> { new("grant_type", GrantType) };
        Add(form, "subject_token", subject);
        Add(form, "subject_token_type", subjectType);
        Add(form, "actor_token", actor);
        Add(form, "actor_token_type", actorType);
        return form;
    }

    /// <summary>Posts to the discovered token endpoint with IDS_TX_CLIENT_ID and the given secret, or IDS_TX_CLIENT_SECRET when none is given.</summary>
    public static Task<HttpResponseMessage> PostAsync(
        ApiSuiteContext ctx,
        IEnumerable<KeyValuePair<string, string>> form,
        string? secret = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        ArgumentNullException.ThrowIfNull(form);
        var s = ctx.Settings;
        return ctx.Factory.PostTokenRawAsync(
            form,
            s.Require(TokenExchangeSuiteSetUp.TxClientIdSymbol),
            secret ?? s.Require(TokenExchangeSuiteSetUp.TxClientSecretSymbol),
            ct);
    }

    private static void Add(List<KeyValuePair<string, string>> form, string name, string? value)
    {
        if (value is not null)
        {
            form.Add(new KeyValuePair<string, string>(name, value));
        }
    }
}
