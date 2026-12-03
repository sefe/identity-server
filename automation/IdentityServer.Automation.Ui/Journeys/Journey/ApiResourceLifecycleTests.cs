using System.Globalization;
using System.Text.RegularExpressions;
using IdentityServer.Automation.Shared;
using IdentityServer.Automation.Ui.Adapters;
using IdentityServer.Automation.Ui.Infrastructure;
using Microsoft.Playwright;
using NUnit.Framework;
using static Microsoft.Playwright.Assertions;

namespace IdentityServer.Automation.Ui.Journeys.Journey;

/// <summary>UI-J05: API resource identifier validation, create with the verified environment binding, and clone.</summary>
[TestFixture]
[Category(Categories.Deployed)]
[Category(Categories.Journey)]
[Category(Categories.Mutating)]
public sealed class ApiResourceLifecycleTests : BrowserSessionFixture
{
    private const string WriterRole = "Writer";
    private const string NameKind = "api";
    private const string ListRoute = "/apiresources";
    private const string NewRoute = "/apiresources/new";
    private const string EditRoutePrefix = "/apiresources/edit/";
    private const string CloneRoutePrefix = "/apiresources/clone/";
    private const string InvalidIdentifier = "Bad Name";
    private const string PatternError = "Only lowercase letters, digits, and hyphens are allowed.";
    private const string DuplicateIdentifierError = "Please provide a new unique identifier.";
    private const string CloneWarning = "The following properties won't be copied.";
    private static readonly Regex EditUrl = new(@"/apiresources/edit/(\d+)$", RegexOptions.CultureInvariant);

    protected override string SuiteName => Categories.Journey;

    [Test]
    public async Task Writer_sees_api_resource_identifier_validation()
    {
        await SignInAsync(WriterRole);
        var resources = new ApiResourcesPage(Page);
        var display = Namer.Next(NameKind) + " display";

        await OpenCreatePageAsync(resources);
        UiDiagnostics.Step("submit invalid identifier without environment");
        await resources.FillAsync(InvalidIdentifier, display);
        await resources.CreateButton.ClickAsync();

        await Expect(Page.GetByText(PatternError, new() { Exact = true })).ToBeVisibleAsync();
        await Expect(Page).ToHaveURLAsync(AdminUri(NewRoute).AbsoluteUri);
    }

    [Test]
    public async Task Writer_creates_api_resource_and_lands_on_editor()
    {
        await SignInAsync(WriterRole);
        var envDisplay = Settings.Require(BrowserSessionFixture.EnvDisplayNameSymbol);
        var resources = new ApiResourcesPage(Page);
        var a1 = Namer.Next(NameKind);
        var display = a1 + " display";

        await OpenCreatePageAsync(resources);
        UiDiagnostics.Step("create api resource");
        var id = await resources.CreateAsync(a1, display, envDisplay, Bind);
        RegisterApiResourceCleanup(id, a1);

        await Expect(Page).ToHaveURLAsync(AdminUri(EditRoutePrefix + id.ToString(CultureInfo.InvariantCulture)).AbsoluteUri);
        await Expect(resources.Heading(display)).ToBeVisibleAsync();
    }

    [Test]
    public async Task Writer_clones_api_resource()
    {
        await SignInAsync(WriterRole);
        var envDisplay = Settings.Require(BrowserSessionFixture.EnvDisplayNameSymbol);
        var resources = new ApiResourcesPage(Page);
        var a1 = Namer.Next(NameKind);
        var a2 = Namer.Next(NameKind);

        await OpenCreatePageAsync(resources);
        UiDiagnostics.Step("create clone source");
        var a1Id = await resources.CreateAsync(a1, a1 + " display", envDisplay, Bind);
        RegisterApiResourceCleanup(a1Id, a1);

        UiDiagnostics.Step("open clone form");
        await resources.CloneButton.ClickAsync();
        await Expect(Page).ToHaveURLAsync(AdminUri(CloneRoutePrefix + a1Id.ToString(CultureInfo.InvariantCulture)).AbsoluteUri);
        await Expect(resources.CloneHeading).ToBeVisibleAsync();
        await Expect(Page.GetByText(CloneWarning)).ToBeVisibleAsync();
        await Expect(WarningItem("Secrets")).ToBeVisibleAsync();
        await Expect(WarningItem("Role Mappings")).ToBeVisibleAsync();
        await Expect(resources.IdentifierField).ToHaveValueAsync(a1);

        UiDiagnostics.Step("submit clone with the source identifier");
        await resources.CreateButton.ClickAsync();
        await Expect(Page.GetByText(DuplicateIdentifierError, new() { Exact = true })).ToBeVisibleAsync();
        await Expect(Page).ToHaveURLAsync(AdminUri(CloneRoutePrefix + a1Id.ToString(CultureInfo.InvariantCulture)).AbsoluteUri);

        UiDiagnostics.Step("submit clone with a new identifier");
        await resources.IdentifierField.FillAsync(a2);
        await resources.CreateButton.ClickAsync();
        await Expect(Page).ToHaveURLAsync(EditUrl);
        var a2Id = ParseEditId(Page.Url);
        RegisterApiResourceCleanup(a2Id, a2);

        await resources.Shell.ExpectNotificationAsync($"New API Resource '{a2}' created.");
        Assert.That(a2Id, Is.Not.EqualTo(a1Id), "clone must create a new API resource");
    }

    private Task<int> Bind(Func<IPage, Task> trigger) =>
        AssertWriteEnvironmentBindingAsync(Page, EnvironmentPicker.ApiPath, trigger, EnvironmentPicker.Rows);

    private async Task OpenCreatePageAsync(ApiResourcesPage resources)
    {
        UiDiagnostics.Step("open api resource create page");
        await GotoAdminAsync(ListRoute);
        await resources.CreateLink.ClickAsync();
        await Expect(Page).ToHaveURLAsync(AdminUri(NewRoute).AbsoluteUri);
    }

    private void RegisterApiResourceCleanup(int id, string name)
    {
        var route = EditRoutePrefix + id.ToString(CultureInfo.InvariantCulture);
        RegisterCleanup(route, async (pg, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            await GotoAdminAsync(route, pg);
            await new ApiResourcesPage(pg).DeleteAsync(name);
        });
    }

    private ILocator WarningItem(string text) =>
        Page.GetByRole(AriaRole.Listitem).Filter(new() { HasTextRegex = new Regex("^" + Regex.Escape(text) + "$", RegexOptions.CultureInvariant) });

    private static int ParseEditId(string url)
    {
        var match = EditUrl.Match(url);
        if (!match.Success)
        {
            throw new InvalidOperationException("The API resource editor URL did not contain a numeric id.");
        }

        return int.Parse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture);
    }
}
