using IdentityServer.Automation.Shared;
using IdentityServer.Automation.Ui.Adapters;
using IdentityServer.Automation.Ui.Infrastructure;
using Microsoft.Playwright;
using NUnit.Framework;

namespace IdentityServer.Automation.Ui.Journeys.Anonymous;

/// <summary>UI-J01: anonymous deep link to the welcome page, and the PKCE authorize request (TC5, TC6, TC8).</summary>
[TestFixture]
[Category(Categories.Deployed)]
[Category(Categories.Anonymous)]
public sealed class AdminAnonymousRedirectTests : BrowserSessionFixture
{
    private const string RedirectUriSymbol = "ADMIN_OIDC_REDIRECT_URI";
    private const string AuthorizePath = "connect/authorize";
    private const string NotFoundText = "Oops! The page you're looking for doesn't exist.";

    protected override string SuiteName => Categories.Anonymous;

    [Test]
    public async Task Anonymous_deep_link_lands_on_welcome_with_login_button()
    {
        var shell = new AdminShell(Page);

        await GotoAdminAsync("/applications");
        await Assertions.Expect(Page).ToHaveURLAsync(AdminUri("/").AbsoluteUri);
        await Assertions.Expect(shell.LoginButton).ToBeVisibleAsync();
        await Assertions.Expect(shell.NavLink(AdminShell.Applications)).ToHaveCountAsync(0);
        await Assertions.Expect(shell.HeadingH3).ToHaveCountAsync(0);

        var runId8 = TestDataNamer.ComputeRunId8(Settings.RunId);
        await GotoAdminAsync("/does-not-exist-" + runId8);
        await Assertions.Expect(Page.GetByText(NotFoundText, new() { Exact = true })).ToBeVisibleAsync();
    }

    [Test]
    public async Task Login_button_issues_pkce_authorize_request_to_identityserver()
    {
        var settings = Settings;
        var admin = settings.AdminBaseUrl;
        var expectedRedirect = settings.RequireUriUnder(RedirectUriSymbol, admin);
        var authorizePrefix = settings.IdsBaseUrl.AbsoluteUri + AuthorizePath;
        var shell = new AdminShell(Page);

        await GotoAdminAsync("/");
        await Assertions.Expect(shell.LoginButton).ToBeVisibleAsync();

        var request = await Page.RunAndWaitForRequestAsync(
            () => shell.LoginButton.ClickAsync(),
            r => r.Url.StartsWith(authorizePrefix, StringComparison.Ordinal),
            new PageRunAndWaitForRequestOptions { Timeout = settings.Automation.BrowserNavigationTimeoutMs });

        Assert.That(Uri.TryCreate(request.Url, UriKind.Absolute, out var authorize), Is.True, "authorize request URL is not absolute");
        var query = ParseQuery(authorize!.Query);
        var redirect = Value(query, "redirect_uri");
        var redirectParsed = Uri.TryCreate(redirect, UriKind.Absolute, out var redirectUri);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(authorize.AbsolutePath, Is.EqualTo("/" + AuthorizePath), "authorize endpoint path");
            Assert.That(Value(query, "response_type"), Is.EqualTo("code"), "response_type");
            Assert.That(Value(query, "code_challenge_method"), Is.EqualTo("S256"), "code_challenge_method");
            Assert.That(Value(query, "code_challenge"), Is.Not.Null.And.Not.Empty, "code_challenge");
            Assert.That(redirectParsed, Is.True, "redirect_uri must be an absolute URI");
            Assert.That(redirectUri?.AbsoluteUri, Is.EqualTo(expectedRedirect.AbsoluteUri), "redirect_uri must equal " + RedirectUriSymbol);
        }

        await Page.WaitForURLAsync(url => !IsAdminHost(url, admin), new() { WaitUntil = WaitUntilState.Commit });
        Assert.That(Uri.TryCreate(Page.Url, UriKind.Absolute, out var current), Is.True, "page URL is not absolute");
        Assert.That(current!.IdnHost, Is.Not.EqualTo(admin.IdnHost).IgnoreCase, "page must leave the Admin host after Log in");
    }

    private static bool IsAdminHost(string url, Uri admin) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && string.Equals(uri.IdnHost, admin.IdnHost, StringComparison.OrdinalIgnoreCase);

    private static string? Value(IReadOnlyDictionary<string, string> query, string key) =>
        query.TryGetValue(key, out var value) ? value : null;

    private static Dictionary<string, string> ParseQuery(string query)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var index = pair.IndexOf('=');
            var key = Decode(index < 0 ? pair : pair[..index]);
            var value = index < 0 ? string.Empty : Decode(pair[(index + 1)..]);
            values.TryAdd(key, value);
        }

        return values;
    }

    private static string Decode(string value) => Uri.UnescapeDataString(value.Replace('+', ' '));
}
