using System.Text.RegularExpressions;
using IdentityServer.Automation.Shared;
using IdentityServer.Automation.Ui.Adapters;
using IdentityServer.Automation.Ui.Infrastructure;
using Microsoft.Playwright;
using NUnit.Framework;
using static Microsoft.Playwright.Assertions;

namespace IdentityServer.Automation.Ui.Journeys.Journey;

/// <summary>UI-J03: per-role sign-in, deep-link restore after login and list-grid toolbars with the empty search state.</summary>
[TestFixture]
[Category(Categories.Deployed)]
[Category(Categories.Journey)]
public sealed class SignInAndListGridTests : BrowserSessionFixture
{
    private const string LandingRoute = "/";
    private const string HomeRoute = "/home";
    private const string AuthenticationRoute = "/authentication";
    private const string ApplicationsRoute = "/applications";
    private const string SystemPermissionsRoute = "/systempermissions";
    private const string ApiResourcesRoute = "/apiresources";
    private const string IdentifierHeader = "Identifier";
    private const string EnvironmentHeader = "Environment";
    private const string ResourceSearchPlaceholder = "Search by Identifier, Display Name, System Permission, or Environment";
    private const string SystemPermissionSearchPlaceholder = "Search by Identifier or Description";
    private const string EmptyGridText = "None";
    private const string ApiResourcesHeading = "API Resources";
    private const string LogInButton = "Log in";
    private const string ReaderRole = "Reader";
    private static readonly Regex HelloHeading = new("^Hello,", RegexOptions.CultureInvariant);

    protected override string SuiteName => Categories.Journey;

    [TestCase("Reader", "Reader")]
    [TestCase("Writer", "User")]
    [TestCase("Admin", "Admin")]
    public async Task Role_signs_in_and_home_lists_expected_role_claim(string role, string claim)
    {
        await SignInAsync(role);

        await Expect(Page).ToHaveURLAsync(AdminUri(HomeRoute).AbsoluteUri);
        await Expect(Page.GetByRole(AriaRole.Heading, new() { Level = 1, NameRegex = HelloHeading })).ToBeVisibleAsync();

        var claimItem = Page.GetByRole(AriaRole.Listitem).Filter(new() { HasTextRegex = ExactText(claim) }).First;
        try
        {
            await Expect(claimItem).ToBeVisibleAsync();
        }
        catch (PlaywrightException)
        {
            UiFailures.Fail(UiFailures.RoleMapping + ":" + role);
        }
    }

    [Test]
    public async Task Deep_link_is_restored_after_login()
    {
        var settings = Settings;
        var credentials = EntraCredentials.FromSettings(settings, ReaderRole);
        var landing = AdminUri(LandingRoute);
        var target = AdminUri(ApiResourcesRoute);
        var authenticationPath = AdminUri(AuthenticationRoute).AbsolutePath;
        var loginTimeout = (float)Math.Max(1, settings.Automation.LoginTimeoutSeconds) * 1000;

        UiDiagnostics.Step("open deep link while signed out");
        await GotoAdminAsync(ApiResourcesRoute);
        await Expect(Page).ToHaveURLAsync(landing.AbsoluteUri);

        UiDiagnostics.Step("sign in from landing as " + credentials.Role);
        await Page.GetByRole(AriaRole.Button, new() { Name = LogInButton, Exact = true }).ClickAsync();
        await Page.WaitForURLAsync(url => !IsSamePath(url, landing), new() { WaitUntil = WaitUntilState.Commit });
        await EntraLoginAdapter.CompleteAsync(
            Page,
            credentials,
            settings,
            uri => IsSameOrigin(uri, landing) && !uri.AbsolutePath.StartsWith(authenticationPath, StringComparison.Ordinal));
        UiDiagnostics.Step("signed in, expecting restored deep link");

        await Expect(Page).ToHaveURLAsync(target.AbsoluteUri, new() { Timeout = loginTimeout });
        await Expect(Page.GetByRole(AriaRole.Heading, new() { Level = 3, Name = ApiResourcesHeading, Exact = true })).ToBeVisibleAsync();
    }

    [Test]
    public async Task List_grids_render_toolbar_and_empty_search_state()
    {
        await SignInAsync(ReaderRole);
        var settings = Settings;
        var term = settings.RequireDataPrefix() + "-" + TestDataNamer.ComputeRunId8(settings.RunId) + "-none";

        UiDiagnostics.Step("open applications grid");
        await GotoAdminAsync(ApplicationsRoute);
        var applications = new GridComponent(Page);
        await applications.WaitReadyAsync(IdentifierHeader);
        await Expect(applications.Header(EnvironmentHeader)).ToBeVisibleAsync();
        await Expect(applications.Search(ResourceSearchPlaceholder)).ToBeVisibleAsync();
        await Expect(applications.ResetAllFiltersButton).ToBeVisibleAsync();
        await Expect(applications.ResetGridButton).ToBeVisibleAsync();
        await SearchAndAwaitFilteredReadAsync(applications, ResourceSearchPlaceholder, term, ApplicationsRoute);
        await Expect(applications.EmptyText(EmptyGridText)).ToBeVisibleAsync();
        await UiDiagnostics.AssertNoErrorBannerAsync(Page, "applications search");

        UiDiagnostics.Step("open system permissions grid");
        await GotoAdminAsync(SystemPermissionsRoute);
        var systemPermissions = new GridComponent(Page);
        await systemPermissions.WaitReadyAsync(IdentifierHeader);
        await Expect(systemPermissions.Search(SystemPermissionSearchPlaceholder)).ToBeVisibleAsync();
        await SearchAndAwaitFilteredReadAsync(systemPermissions, SystemPermissionSearchPlaceholder, term, SystemPermissionsRoute);
        await Expect(systemPermissions.EmptyText(EmptyGridText)).ToBeVisibleAsync();
        await UiDiagnostics.AssertNoErrorBannerAsync(Page, "system permissions search");

        UiDiagnostics.Step("open api resources grid");
        await GotoAdminAsync(ApiResourcesRoute);
        var apiResources = new GridComponent(Page);
        await apiResources.WaitReadyAsync(IdentifierHeader);
        await SearchAndAwaitFilteredReadAsync(apiResources, ResourceSearchPlaceholder, term, ApiResourcesRoute);
        await Expect(apiResources.DataRows).ToHaveCountAsync(0);
        await UiDiagnostics.AssertNoErrorBannerAsync(Page, "api resources search");
    }

    /// <summary>Types the term and waits for the datasource read that carries it, so empty-state checks follow the filtered result.</summary>
    private async Task SearchAndAwaitFilteredReadAsync(GridComponent grid, string placeholder, string term, string route)
    {
        UiDiagnostics.Step("search grid " + route);
        var response = await Page.RunAndWaitForResponseAsync(
            () => grid.SearchAsync(placeholder, term),
            r => string.Equals(r.Request.Method, "POST", StringComparison.Ordinal) && IsFilteredRequest(r.Request.PostData, term));
        Assert.That(response.Ok, Is.True, "filtered grid read failed on " + route);
        await Expect(grid.Search(placeholder)).ToHaveValueAsync(term);
    }

    private static Regex ExactText(string text) =>
        new("^" + Regex.Escape(text) + "$", RegexOptions.CultureInvariant);

    private static bool IsSamePath(string url, Uri expected) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && IsSameOrigin(uri, expected)
        && string.Equals(uri.AbsolutePath, expected.AbsolutePath, StringComparison.Ordinal);

    private static bool IsSameOrigin(Uri uri, Uri expected) =>
        Uri.Compare(uri, expected, UriComponents.SchemeAndServer, UriFormat.SafeUnescaped, StringComparison.Ordinal) == 0;
}
