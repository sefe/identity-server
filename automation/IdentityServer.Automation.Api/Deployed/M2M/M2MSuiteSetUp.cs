using IdentityServer.Automation.Api.Infrastructure;
using IdentityServer.Automation.Shared;

namespace IdentityServer.Automation.Api.Deployed.M2M;

/// <summary>
/// M2M suite set-up. After the shared prerequisite guard it verifies that the M2M client issues an m2m token for the
/// identityserver audience and that the limited client issues an m2m token without the clients read scope.
/// Failures carry codes only.
/// </summary>
[SetUpFixture]
public sealed class M2MSuiteSetUp : ApiSuiteFixtureBase
{
    public const string M2MClientIdSymbol = "IDS_M2M_CLIENT_ID";
    public const string LimitedClientIdSymbol = "IDS_LIMITED_CLIENT_ID";
    public const string LimitedClientSecretSymbol = "IDS_LIMITED_CLIENT_SECRET";
    public const string M2MClaim = "m2m";
    public const string M2MClaimValue = "True";
    public const string IdentityServerAudience = "identityserver";
    public const string ClientsReadScope = "identityserver.clients.read";
    public const string M2MInvalidCode = PrerequisiteCodes.Invalid + ":" + M2MClientIdSymbol;
    public const string LimitedInvalidCode = PrerequisiteCodes.Invalid + ":" + LimitedClientIdSymbol;

    protected override string SuiteName => Categories.M2M;

    protected override async Task OnContextReadyAsync(ApiSuiteContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        var failures = new List<string>();
        try
        {
            if (!await IsM2MClientValidAsync(ctx))
            {
                failures.Add(M2MInvalidCode);
            }

            if (!await IsLimitedClientValidAsync(ctx))
            {
                failures.Add(LimitedInvalidCode);
            }
        }
        catch (PrerequisiteException ex)
        {
            failures.AddRange(ex.Codes);
        }

        if (failures.Count > 0)
        {
            Assert.Fail(string.Join("; ", failures.Distinct(StringComparer.Ordinal)));
        }
    }

    private static async Task<bool> IsM2MClientValidAsync(ApiSuiteContext ctx)
    {
        JwtInspector token;
        try
        {
            token = JwtInspector.Parse(await ctx.GetM2MTokenAsync());
        }
        catch (Exception ex) when (ex is AssertionException or HttpRequestException or TaskCanceledException)
        {
            return false;
        }

        return IsM2MToken(token) && token.Audiences.Contains(IdentityServerAudience, StringComparer.Ordinal);
    }

    private static async Task<bool> IsLimitedClientValidAsync(ApiSuiteContext ctx)
    {
        var clientId = ctx.Settings.Require(LimitedClientIdSymbol);
        var secret = ctx.Settings.Require(LimitedClientSecretSymbol);
        JwtInspector token;
        try
        {
            var response = await ctx.Factory.ClientCredentialsAsync(clientId, secret, (string?)null, CancellationToken.None);
            var accessToken = response.AccessToken;
            if (response.IsError || string.IsNullOrEmpty(accessToken))
            {
                return false;
            }

            token = JwtInspector.Parse(accessToken);
        }
        catch (Exception ex) when (ex is AssertionException or HttpRequestException or TaskCanceledException)
        {
            return false;
        }

        return IsM2MToken(token) && !token.Scopes.Contains(ClientsReadScope, StringComparer.Ordinal);
    }

    private static bool IsM2MToken(JwtInspector token) =>
        string.Equals(token.Claim(M2MClaim), M2MClaimValue, StringComparison.Ordinal);
}
