using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using IdentityServer.Automation.Api.Infrastructure;
using IdentityServer.Automation.Shared;

namespace IdentityServer.Automation.Api.Deployed.Anonymous;

[TestFixture]
[Category(Categories.Deployed)]
[Category(Categories.Anonymous)]
public sealed class SecurityBoundaryTests
{
    private const string ExternalChallengeRoute = "/ExternalLogin/Challenge";
    private const string LoginRoute = "/Account/Login";
    private const string AdminRootRoute = "/";
    private const string AttackerHost = "attacker.invalid";
    private const string OffsiteReturnUrl = "https://attacker.invalid/";
    private const string PlaceholderScheme = "x";
    private const string StepsFile = "steps.txt";

    private static readonly Regex ExternalChallengeHref = new(
        @"href\s*=\s*""(?<href>[^""]*/ExternalLogin/Challenge[^""]*)""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(2));

    private ApiSuiteContext _ctx = null!;

    [OneTimeSetUp]
    public void ResolveContext() => _ctx = ApiSuiteContext.For(Categories.Anonymous);

    // RISK-SEC-04: every offsite or script return URL is rejected before any challenge or redirect.
    [TestCase("https://attacker.invalid/")]
    [TestCase("//attacker.invalid")]
    [TestCase("/\\attacker.invalid")]
    [TestCase("javascript:alert(1)")]
    public async Task External_challenge_rejects_offsite_return_urls(string returnUrl)
    {
        const string where = "RISK-SEC-04 GET " + ExternalChallengeRoute;
        var route = ExternalChallengeRoute + "?scheme=" + PlaceholderScheme + "&returnUrl=" + Uri.EscapeDataString(returnUrl);

        using var r = await _ctx.Factory.GetRawAsync(route);

        Assert.That(r.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), where);
        Assert.That(r.Content.Headers.ContentType?.MediaType, Is.EqualTo(ProblemDetailsAssert.ProblemJson), where + ": media type");
        Assert.That(r.Headers.Location, Is.Null, where + ": must not carry a Location header");

        var root = await ProblemDetailsAssert.ReadJsonAsync(r);
        Assert.That(root.ValueKind, Is.EqualTo(JsonValueKind.Object), where + ": problem body must be a JSON object");
        Assert.That(StatusMember(root), Is.EqualTo(400), where + ": problem 'status' member");
        ProblemDetailsAssert.AssertNoInternals(root);
    }

    // RISK-SEC-04: the external-provider link rendered for an offsite returnUrl must not lead off-site.
    [Test]
    public async Task Login_page_external_link_does_not_carry_offsite_return_url()
    {
        const string loginWhere = "RISK-SEC-04 GET " + LoginRoute;
        string html;
        using (var login = await _ctx.Factory.GetRawAsync(LoginRoute + "?returnUrl=" + Uri.EscapeDataString(OffsiteReturnUrl)))
        {
            Assert.That(login.StatusCode, Is.EqualTo(HttpStatusCode.OK), loginWhere);
            html = await login.Content.ReadAsStringAsync();
        }

        var match = ExternalChallengeHref.Match(html);
        Assert.That(match.Success, Is.True, "no external login link");
        var href = WebUtility.HtmlDecode(match.Groups["href"].Value);

        const string where = "RISK-SEC-04 GET " + ExternalChallengeRoute + " (from login page link)";
        using var r = await _ctx.Factory.GetRawAsync(href);
        var status = ((int)r.StatusCode).ToString(CultureInfo.InvariantCulture);
        var sink = DiagnosticsSink.ForCurrentTest(_ctx.Settings);
        var location = r.Headers.Location;
        if (location is null)
        {
            sink.AppendLine(StepsFile, $"{where}: HTTP {status}, no Location");
            return;
        }

        var resolved = location.IsAbsoluteUri ? location : new Uri(_ctx.Settings.IdsBaseUrl, location);
        sink.AppendLine(StepsFile, $"{where}: HTTP {status}, Location host {resolved.Host}");
        Assert.That(resolved.Host, Is.Not.EqualTo(AttackerHost).IgnoreCase, where + ": Location must not point to the offsite host");
    }

    // RISK-SEC-05: SecurityHeadersAttribute hardening on the IdentityServer login page.
    [Test]
    public async Task Ids_login_page_sends_hardening_headers()
    {
        using var r = await _ctx.Factory.GetRawAsync(LoginRoute);
        var where = "RISK-SEC-05 GET " + LoginRoute + " (HTTP " + ((int)r.StatusCode).ToString(CultureInfo.InvariantCulture) + ")";

        var contentTypeOptions = HeaderValue(r, "X-Content-Type-Options");
        var frameOptions = HeaderValue(r, "X-Frame-Options");
        var csp = HeaderValue(r, "Content-Security-Policy") ?? string.Empty;
        var referrerPolicy = HeaderValue(r, "Referrer-Policy");

        Assert.Multiple(() =>
        {
            Assert.That(contentTypeOptions, Is.EqualTo("nosniff"), where + ": X-Content-Type-Options");
            Assert.That(frameOptions, Is.EqualTo("DENY"), where + ": X-Frame-Options");
            Assert.That(csp, Does.Contain("frame-ancestors 'none'"), where + ": Content-Security-Policy");
            Assert.That(referrerPolicy, Is.EqualTo("no-referrer"), where + ": Referrer-Policy");
        });
    }

    // RISK-SEC-05: the Admin host sends HSTS on the SPA root and on the health endpoint.
    [TestCase(AdminRootRoute)]
    [TestCase(AdminRoutes.Health)]
    public async Task Admin_responses_send_hsts(string route)
    {
        using var r = await _ctx.AdminAs(null).GetAsync(route);
        var where = "RISK-SEC-05 Admin GET " + route + " (HTTP " + ((int)r.StatusCode).ToString(CultureInfo.InvariantCulture) + ")";

        var hsts = HeaderValue(r, "Strict-Transport-Security");
        Assert.That(hsts, Is.Not.Null, where + ": Strict-Transport-Security header missing");
        Assert.That(MaxAgeSeconds(hsts!), Is.GreaterThan(0), where + ": Strict-Transport-Security max-age");
    }

    private static string? HeaderValue(HttpResponseMessage r, string name)
    {
        if (r.Headers.TryGetValues(name, out var values) || r.Content.Headers.TryGetValues(name, out values))
        {
            return string.Join(", ", values);
        }

        return null;
    }

    private static long MaxAgeSeconds(string hsts)
    {
        foreach (var directive in hsts.Split(';'))
        {
            var parts = directive.Split('=', 2);
            if (parts.Length == 2
                && string.Equals(parts[0].Trim(), "max-age", StringComparison.OrdinalIgnoreCase)
                && long.TryParse(parts[1].Trim().Trim('"'), NumberStyles.None, CultureInfo.InvariantCulture, out var seconds))
            {
                return seconds;
            }
        }

        return -1;
    }

    private static int? StatusMember(JsonElement root) =>
        root.TryGetProperty("status", out var status)
        && status.ValueKind == JsonValueKind.Number
        && status.TryGetInt32(out var value)
            ? value
            : null;
}
