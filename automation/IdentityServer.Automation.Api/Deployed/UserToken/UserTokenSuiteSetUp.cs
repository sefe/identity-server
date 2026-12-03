using IdentityServer.Automation.Api.Infrastructure;
using IdentityServer.Automation.Shared;

namespace IdentityServer.Automation.Api.Deployed.UserToken;

/// <summary>UserToken suite set-up. The base runs the prerequisite guard, the Chromium check and the Reader role-claim preflight.</summary>
[SetUpFixture]
public sealed class UserTokenSuiteSetUp : ApiSuiteFixtureBase
{
    protected override string SuiteName => Categories.UserToken;
}

/// <summary>
/// Admin Portal public-client authorization code helpers for the UserToken tests. The browser work is done by
/// ctx.UserTokens.CaptureAuthorizeAsync; codes and verifiers are registered secrets and never appear in messages.
/// </summary>
internal static class AdminCode
{
    public const string ClientId = ApiSuiteContext.AdminClientId;
    public const string Scope = "openid profile identityserver.admin";
    public const string GrantType = "authorization_code";

    public static Uri RedirectUri(ApiSuiteContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        return ctx.Settings.RequireUriUnder(ApiSuiteContext.AdminRedirectSymbol, ctx.Settings.AdminBaseUrl);
    }

    public static Task<AuthorizeCapture> CaptureReaderAsync(ApiSuiteContext ctx, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        var probe = new AuthorizeProbe(ClientId, RedirectUri(ctx), Scope);
        return ctx.UserTokens.CaptureAuthorizeAsync(
            probe,
            EntraCredentials.FromSettings(ctx.Settings, EntraCredentials.ReaderRole),
            ct);
    }

    /// <summary>Redeems a code as the public Admin Portal client, without basic credentials. A null verifier omits code_verifier.</summary>
    public static Task<HttpResponseMessage> RedeemAsync(ApiSuiteContext ctx, string code, string? verifier, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        ArgumentNullException.ThrowIfNull(code);
        var form = new List<KeyValuePair<string, string>>
        {
            new("grant_type", GrantType),
            new("code", code),
            new("redirect_uri", RedirectUri(ctx).OriginalString),
            new("client_id", ClientId),
        };
        if (verifier is not null)
        {
            form.Add(new("code_verifier", verifier));
        }

        return ctx.Factory.PostTokenRawAsync(form, null, null, ct);
    }
}
