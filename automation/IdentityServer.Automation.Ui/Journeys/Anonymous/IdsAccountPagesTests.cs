using System.Text.RegularExpressions;
using System.Web;
using IdentityServer.Automation.Shared;
using IdentityServer.Automation.Ui.Adapters;
using IdentityServer.Automation.Ui.Infrastructure;
using Microsoft.Playwright;
using NUnit.Framework;

namespace IdentityServer.Automation.Ui.Journeys.Anonymous;

/// <summary>
/// UI-J02: the IdentityServer login provider list and the anonymous logged-out page. The root redirect is excluded (REC-01).
/// No provider link is followed and no credentials are typed.
/// </summary>
[TestFixture]
[Category(Categories.Deployed)]
[Category(Categories.Anonymous)]
public sealed class IdsAccountPagesTests : BrowserSessionFixture
{
    public const string ExternalProviderSymbol = "IDS_EXTERNAL_PROVIDER_DISPLAY_NAME";
    private const string ChallengePath = "/ExternalLogin/Challenge";
    private const string LoggedOutPath = "/Account/Logout/LoggedOut";

    // The LoggedOut h1 also contains the small 'You are now logged out' text, so its accessible name only starts with 'Logout'.
    private static readonly Regex LogoutHeadingName = new("^Logout(\\s|$)", RegexOptions.CultureInvariant);

    protected override string SuiteName => Categories.Anonymous;

    [Test]
    public async Task Login_page_offers_external_entra_provider()
    {
        var settings = Settings;
        var providerName = settings.Require(ExternalProviderSymbol);
        var idsBase = settings.IdsBaseUrl;
        var login = new IdsLoginPage(Page, idsBase);

        await login.GotoLoginAsync();

        await Assertions.Expect(login.Heading("Login")).ToBeVisibleAsync();
        await Assertions.Expect(login.ChooseText).ToBeVisibleAsync();
        await Assertions.Expect(login.Heading("External Account")).ToBeVisibleAsync();

        var provider = login.ProviderLink(providerName);
        await Assertions.Expect(provider).ToBeVisibleAsync();

        var href = await provider.GetAttributeAsync("href");
        Assert.That(href, Is.Not.Null.And.Not.Empty, "external provider link has no href");
        Assert.That(Uri.TryCreate(new Uri(Page.Url), href!, out var resolved), Is.True, "external provider href does not resolve");
        var scheme = HttpUtility.ParseQueryString(resolved!.Query)["scheme"];

        Assert.Multiple(() =>
        {
            Assert.That(SameOrigin(resolved, idsBase), Is.True, "external provider link must stay on the IDS origin");
            Assert.That(resolved.AbsolutePath, Is.EqualTo(ChallengePath).IgnoreCase, "external provider link path");
            Assert.That(scheme, Is.Not.Null.And.Not.Empty, "external provider link must carry a scheme query value");
        });
    }

    [Test]
    public async Task Anonymous_logout_shows_logged_out_page()
    {
        var idsBase = Settings.IdsBaseUrl;
        var login = new IdsLoginPage(Page, idsBase);

        await login.GotoLogoutAsync();
        await Page.WaitForURLAsync(url => IsLoggedOutUrl(url, idsBase));

        var landed = new Uri(Page.Url);
        Assert.Multiple(() =>
        {
            Assert.That(SameOrigin(landed, idsBase), Is.True, "logout must end on the IDS origin");
            Assert.That(landed.AbsolutePath, Is.EqualTo(LoggedOutPath).IgnoreCase, "logout landing path");
        });

        var heading = Page.GetByRole(AriaRole.Heading, new() { Level = 1, NameRegex = LogoutHeadingName });
        await Assertions.Expect(heading).ToBeVisibleAsync();
        await Assertions.Expect(login.LoggedOutText).ToBeVisibleAsync();
        await Assertions.Expect(login.YesButton).ToHaveCountAsync(0);
    }

    private static bool IsLoggedOutUrl(string url, Uri idsBase) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && SameOrigin(uri, idsBase)
        && string.Equals(uri.AbsolutePath, LoggedOutPath, StringComparison.OrdinalIgnoreCase);

    private static bool SameOrigin(Uri candidate, Uri root) =>
        candidate.IsAbsoluteUri
        && string.Equals(candidate.Scheme, root.Scheme, StringComparison.OrdinalIgnoreCase)
        && string.Equals(candidate.IdnHost, root.IdnHost, StringComparison.OrdinalIgnoreCase)
        && candidate.Port == root.Port;
}
