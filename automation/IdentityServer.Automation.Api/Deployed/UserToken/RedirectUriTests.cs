using IdentityServer.Automation.Api.Infrastructure;
using IdentityServer.Automation.Shared;

namespace IdentityServer.Automation.Api.Deployed.UserToken;

/// <summary>
/// USR-005: a loopback redirect is accepted on any port (RFC 8252 section 7.3), and a loopback redirect with a different path
/// is never followed. Both run anonymously through CaptureAuthorizeAsync, which intercepts the redirect inside the browser.
/// </summary>
[TestFixture]
[Category(Categories.Deployed)]
[Category(Categories.UserToken)]
public sealed class RedirectUriTests
{
    private const string LoopbackRedirectSymbol = "IDS_LOOPBACK_REDIRECT_URI";
    private const string LoopbackClientSymbol = "IDS_LOOPBACK_CLIENT_ID";
    private const string OpenIdScope = "openid";
    private const string LoginPath = "/Account/Login";
    private const string AuthorizePath = "/connect/authorize";
    private const int DynamicPortMin = 49152;
    private const int DynamicPortMaxExclusive = 65536;

    private ApiSuiteContext _ctx = null!;

    [OneTimeSetUp]
    public void ResolveContext() => _ctx = ApiSuiteContext.For(Categories.UserToken);

    [Test]
    public async Task Loopback_redirect_accepts_any_port()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var b = _ctx.Settings.RequireRedirectHost(LoopbackRedirectSymbol);
        var client = _ctx.Settings.Require(LoopbackClientSymbol);
        var ids = _ctx.Settings.IdsBaseUrl.Host;
        var port = Random.Shared.Next(DynamicPortMin, DynamicPortMaxExclusive);
        var uri = new UriBuilder(b) { Port = port }.Uri;

        var c = await _ctx.UserTokens.CaptureAuthorizeAsync(
            new AuthorizeProbe(
                client,
                uri,
                OpenIdScope,
                StopWhen: u => IsHost(u, ids) && u.AbsolutePath.StartsWith(LoginPath, StringComparison.OrdinalIgnoreCase)),
            creds: null,
            ct: ct);

        Assert.That(c.Error is null, Is.True, "USR-005a: authorize returned an error redirect for a loopback redirect on a dynamic port");
        Assert.That(c.RedirectHits, Is.EqualTo(0), "USR-005a: the loopback redirect was hit before sign-in");
        Assert.That(Uri.TryCreate(c.FinalUrlRedacted, UriKind.Absolute, out var final), Is.True, "USR-005a: final url is not an absolute URI");
        Assert.That(
            final!.AbsolutePath.StartsWith(LoginPath, StringComparison.OrdinalIgnoreCase),
            Is.True,
            "USR-005a: expected the IDS login page; final url: " + c.FinalUrlRedacted);
    }

    [Test]
    public async Task Loopback_path_mismatch_is_not_redirected()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var b = _ctx.Settings.RequireRedirectHost(LoopbackRedirectSymbol);
        var client = _ctx.Settings.Require(LoopbackClientSymbol);
        var ids = _ctx.Settings.IdsBaseUrl.Host;
        var uri = new UriBuilder(b) { Path = "/" + _ctx.RunId8 + "-other" }.Uri;

        var c = await _ctx.UserTokens.CaptureAuthorizeAsync(
            new AuthorizeProbe(
                client,
                uri,
                OpenIdScope,
                StopWhen: u => IsHost(u, ids) && !u.AbsolutePath.StartsWith(AuthorizePath, StringComparison.OrdinalIgnoreCase)),
            creds: null,
            ct: ct);

        Assert.That(c.RedirectHits, Is.EqualTo(0), "USR-005b: IDS redirected to a loopback URI whose path is not registered");
        Assert.That(Uri.TryCreate(c.FinalUrlRedacted, UriKind.Absolute, out var final), Is.True, "USR-005b: final url is not an absolute URI");
        Assert.That(IsHost(final!, ids), Is.True, "USR-005b: expected to stay on the IDS host; final url: " + c.FinalUrlRedacted);
    }

    private static bool IsHost(Uri u, string host) => string.Equals(u.Host, host, StringComparison.OrdinalIgnoreCase);
}
