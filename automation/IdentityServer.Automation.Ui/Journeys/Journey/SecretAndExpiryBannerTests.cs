using System.Globalization;
using System.Text.RegularExpressions;
using IdentityServer.Automation.Shared;
using IdentityServer.Automation.Ui.Adapters;
using IdentityServer.Automation.Ui.Infrastructure;
using Microsoft.Playwright;
using NUnit.Framework;
using static Microsoft.Playwright.Assertions;

namespace IdentityServer.Automation.Ui.Journeys.Journey;

/// <summary>
/// UI-J06: shown-once secret value, validity cap, duplicate description, delete confirmation and seeded expiry banners.
/// Created applications are deleted through the UI; the secret value is never read.
/// </summary>
[TestFixture]
[Category(Categories.Deployed)]
[Category(Categories.Journey)]
[Category(Categories.Mutating)]
public sealed class SecretAndExpiryBannerTests : BrowserSessionFixture
{
    private const string ApplicationsRoute = "/applications";
    private const string NewRoute = "/applications/new";
    private const string EditRoutePrefix = "/applications/edit/";
    private const string AppKind = "app";
    private const string SecretKind = "sec";
    private const string GrantName = "Client Credentials";
    private const string AddGrantButton = "+";
    private const string ExpiresHeader = "Expires";
    private const int ExpiresCellIndex = 3;
    private const string ExpiredTitle = "Secrets Expired:";
    private const string ExpiringTitle = "Secrets Expiring Soon:";
    private const string NoExpiryTitle = "Secrets Without Expiration:";
    private const string UtcFormat = "yyyy-MM-dd HH:mm";
    private static readonly Regex UtcDate = new(@"(\d{4}-\d{2}-\d{2} \d{2}:\d{2}) UTC", RegexOptions.CultureInvariant);
    private static readonly string[] BannerTitles = { ExpiredTitle, ExpiringTitle, NoExpiryTitle };

    private int max;
    private string envDisplay = string.Empty;

    protected override string SuiteName => Categories.Journey;

    [SetUp]
    public void ResolvePrerequisites()
    {
        max = PrerequisiteGuard.SecretMaxValidityYears(Settings);
        envDisplay = Settings.Require(EnvDisplayNameSymbol);
    }

    [Test]
    public async Task New_secret_value_is_shown_once_and_copyable()
    {
        await Context.GrantPermissionsAsync(new[] { "clipboard-write" });
        await SignInAsync(EntraCredentials.WriterRole);
        await CreateApplicationAsync();
        var secrets = new SecretList(Page);
        await Expect(secrets.EmptyText).ToBeVisibleAsync();

        var desc = Namer.Next(SecretKind);
        await OpenAddSecretFormAsync(secrets);
        await secrets.Description.FillAsync(desc);
        await secrets.CreateAndVerifyShownOnceAsync(desc);

        UiDiagnostics.Step("reload editor and confirm the value is gone");
        await Page.ReloadAsync();
        await Expect(secrets.Row(desc)).ToHaveCountAsync(1);
        await Expect(secrets.ValueTextbox).ToHaveCountAsync(0);
        await Expect(Page.GetByRole(AriaRole.Columnheader, new() { Name = ExpiresHeader, Exact = true }).First).ToBeVisibleAsync();
        await Expect(ExpiresCell(secrets, desc)).ToContainTextAsync(UtcDate);
        await UiDiagnostics.AssertNoErrorBannerAsync(Page, "after reload");
    }

    [Test]
    public async Task Secret_validity_cannot_exceed_three_years()
    {
        await SignInAsync(EntraCredentials.WriterRole);
        await CreateApplicationAsync();
        var secrets = new SecretList(Page);
        var maxValue = new Regex("^" + max.ToString(CultureInfo.InvariantCulture) + "([.,]0+)?$", RegexOptions.CultureInvariant);

        await OpenAddSecretFormAsync(secrets);
        await Expect(secrets.ValidityYears).ToHaveValueAsync(maxValue);
        await Expect(secrets.Hint(max)).ToBeVisibleAsync();

        UiDiagnostics.Step("enter validity above the maximum");
        await secrets.ValidityYears.FillAsync((max + 1).ToString(CultureInfo.InvariantCulture));
        await secrets.ValidityYears.PressAsync("Tab");
        await Expect(secrets.ValidityYears).ToHaveValueAsync(maxValue);

        var desc = Namer.Next(SecretKind);
        await secrets.Description.FillAsync(desc);
        await secrets.CreateAndVerifyShownOnceAsync(desc);

        UiDiagnostics.Step("check created expiry against the maximum");
        await Expect(secrets.Row(desc)).ToHaveCountAsync(1);
        var cell = ExpiresCell(secrets, desc);
        await Expect(cell).ToContainTextAsync(UtcDate);
        var expires = ParseUtc(await cell.InnerTextAsync());
        var today = DateTime.UtcNow.Date;
        Assert.That(expires.Date, Is.GreaterThan(today));
        Assert.That(expires.Date, Is.LessThanOrEqualTo(today.AddYears(max)));
    }

    [Test]
    public async Task Duplicate_secret_description_is_rejected()
    {
        await SignInAsync(EntraCredentials.WriterRole);
        await CreateApplicationAsync();
        var secrets = new SecretList(Page);
        var lower = Namer.Next(SecretKind);
        var upper = lower.ToUpperInvariant();

        await OpenAddSecretFormAsync(secrets);
        await secrets.Description.FillAsync(upper);
        await secrets.CreateAndVerifyShownOnceAsync(upper);
        await Expect(secrets.Row(upper)).ToHaveCountAsync(1);
        var rows = Page.GetByRole(AriaRole.Row);
        var before = await rows.CountAsync();

        UiDiagnostics.Step("submit description differing only by case and whitespace");
        await OpenAddSecretFormAsync(secrets);
        await secrets.Description.FillAsync(lower + " ");
        await secrets.CreateButton.ClickAsync();
        await Expect(Page.GetByText("Secret '" + lower + "' already exists.", new() { Exact = true }).First).ToBeVisibleAsync();
        await Expect(secrets.Row(upper)).ToHaveCountAsync(1);
        await Expect(rows).ToHaveCountAsync(before);
    }

    [Test]
    public async Task Secret_deletion_requires_confirmation()
    {
        await SignInAsync(EntraCredentials.WriterRole);
        await CreateApplicationAsync();
        var secrets = new SecretList(Page);
        var desc = Namer.Next(SecretKind);

        await OpenAddSecretFormAsync(secrets);
        await secrets.Description.FillAsync(desc);
        await secrets.CreateAndVerifyShownOnceAsync(desc);
        await Expect(secrets.EmptyText).ToHaveCountAsync(0);

        await secrets.DeleteAsync(desc);
        await Expect(secrets.EmptyText).ToBeVisibleAsync();
    }

    [TestCase("UI_SEED_EXPIRED_SECRET_APP_ID", ExpiredTitle, "")]
    [TestCase("UI_SEED_EXPIRING_SECRET_APP_ID", ExpiringTitle, "will expire in less than 60 days.")]
    [TestCase("UI_SEED_NOEXPIRY_SECRET_APP_ID", NoExpiryTitle, "")]
    public async Task Seeded_secret_states_render_matching_banners(string seedSymbol, string title, string detail)
    {
        var id = Settings.RequirePositiveInt(seedSymbol);
        await SignInAsync(EntraCredentials.ReaderRole);
        UiDiagnostics.Step("open seeded application " + seedSymbol);
        await GotoAdminAsync(EditRoute(id));

        var banner = Banner(title);
        await Expect(banner).ToBeVisibleAsync();
        if (detail.Length > 0)
        {
            await Expect(banner).ToContainTextAsync(detail);
        }

        foreach (var other in BannerTitles.Where(t => !string.Equals(t, title, StringComparison.Ordinal)))
        {
            await Expect(Banner(other)).ToHaveCountAsync(0);
        }
    }

    private Task<int> Bind(Func<IPage, Task> t) =>
        AssertWriteEnvironmentBindingAsync(Page, EnvironmentPicker.ApiPath, t, EnvironmentPicker.Rows);

    private async Task<int> CreateApplicationAsync()
    {
        var clientId = Namer.Next(AppKind);
        UiDiagnostics.Step("open create application form");
        await GotoAdminAsync(ApplicationsRoute);
        var applications = new ApplicationsPage(Page);
        await applications.CreateLink.ClickAsync();
        await Expect(Page).ToHaveURLAsync(AdminUri(NewRoute).AbsoluteUri);
        await AddGrantAsync();

        UiDiagnostics.Step("create application");
        var id = await applications.CreateAsync(clientId, "Automation " + clientId, envDisplay, Bind);
        RegisterApplicationCleanup(id, clientId);
        return id;
    }

    // ClientDtoCreate.AllowedGrantTypes is NotEmpty; the create form starts with no grant selected.
    private async Task AddGrantAsync()
    {
        var pill = Page.GetByRole(AriaRole.Group, new() { Name = GrantName, Exact = true });
        var add = pill.GetByRole(AriaRole.Button, new() { Name = AddGrantButton, Exact = true });
        await add.ClickAsync();
        await Expect(add).ToHaveCountAsync(0);
    }

    private void RegisterApplicationCleanup(int id, string clientId)
    {
        var route = EditRoute(id);
        RegisterCleanup(route, async (pg, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            await GotoAdminAsync(route, pg);
            await new ApplicationEditor(pg).DeleteAsync(clientId);
        });
    }

    // The form is hidden after each create, so it is reopened before every new secret.
    private static async Task OpenAddSecretFormAsync(SecretList secrets)
    {
        UiDiagnostics.Step("open new secret form");
        await secrets.AddButton.ClickAsync();
        await Expect(secrets.Description).ToBeVisibleAsync();
    }

    private static ILocator ExpiresCell(SecretList secrets, string desc) =>
        secrets.Row(desc).GetByRole(AriaRole.Cell).Nth(ExpiresCellIndex);

    private ILocator Banner(string title) =>
        Page.GetByRole(AriaRole.Alert).Filter(new() { HasText = title });

    private static string EditRoute(int id) => EditRoutePrefix + id.ToString(CultureInfo.InvariantCulture);

    private static DateTime ParseUtc(string text)
    {
        var match = UtcDate.Match(text ?? string.Empty);
        if (!match.Success)
        {
            throw new AssertionException("The Expires cell did not contain a 'yyyy-MM-dd HH:mm UTC' date.");
        }

        return DateTime.ParseExact(match.Groups[1].Value, UtcFormat, CultureInfo.InvariantCulture, DateTimeStyles.None);
    }
}
