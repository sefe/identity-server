using System.Globalization;
using System.Text.RegularExpressions;
using IdentityServer.Automation.Shared;
using IdentityServer.Automation.Ui.Adapters;
using IdentityServer.Automation.Ui.Infrastructure;
using Microsoft.Playwright;
using NUnit.Framework;

namespace IdentityServer.Automation.Ui.Journeys.Journey;

/// <summary>
/// UI-J10: a Reader sees no create entry points, gets a read-only application editor, is denied the write routes,
/// and logging out ends the Admin Portal session.
/// </summary>
[Category(Categories.Journey)]
public sealed class ReaderReadOnlyAndLogoutTests : BrowserSessionFixture
{
    private const string ReaderRole = "Reader";
    private const string ReadOnlyApplicationIdSymbol = "UI_READONLY_APPLICATION_ID";
    private const string IdentifierColumn = "Identifier";

    // TelerikSwitch element ids from ClientInfoEdit.razor; the label for= association does not name a non-labelable switch.
    private static readonly (string Label, string Id)[] ApplicationSwitches =
    {
        ("Is Enabled", "clientEnabled"),
        ("Require Client Secret", "clientReqSecret"),
        ("Require PKCE", "clientReqPkce"),
    };

    protected override string SuiteName => Categories.Journey;

    [Test]
    public async Task Reader_has_no_create_entry_points()
    {
        await SignInAsync(ReaderRole);
        var shell = new AdminShell(Page);

        await AssertListHasNoCreateLinkAsync(shell, AdminShell.Applications, "Create New Application");
        await AssertListHasNoCreateLinkAsync(shell, AdminShell.ApiResources, "Create New API Resource");
        await AssertListHasNoCreateLinkAsync(shell, AdminShell.SystemPermissions, "Create New System Permission");
    }

    [Test]
    public async Task Reader_editor_is_read_only()
    {
        var applicationId = Settings.RequirePositiveInt(ReadOnlyApplicationIdSymbol)
            .ToString(CultureInfo.InvariantCulture);
        await SignInAsync(ReaderRole);
        var shell = new AdminShell(Page);

        UiDiagnostics.Step("open read-only application editor");
        await GotoAdminAsync("/applications/edit/" + applicationId);
        var clone = Page.GetByRole(AriaRole.Button, new() { Name = "Clone", Exact = true });
        await Assertions.Expect(clone).ToBeVisibleAsync();

        await Assertions.Expect(Page.GetByRole(AriaRole.Button, new() { Name = "Delete", Exact = true })).ToHaveCountAsync(0);
        await Assertions.Expect(Page.GetByRole(AriaRole.Button, new() { Name = "Add New Secret", Exact = true })).ToHaveCountAsync(0);
        await Assertions.Expect(Page.GetByRole(AriaRole.Button, new() { Name = "Import", Exact = true })).ToHaveCountAsync(0);
        await Assertions.Expect(Page.GetByRole(AriaRole.Link, new() { Name = "Import", Exact = true })).ToHaveCountAsync(0);
        await Assertions.Expect(Page.GetByRole(AriaRole.Button, new() { Name = "Edit", Exact = true })).ToHaveCountAsync(0);

        foreach (var (label, id) in ApplicationSwitches)
        {
            await Assertions.Expect(Page.GetByText(label, new() { Exact = true })).ToBeVisibleAsync();
            await Assertions.Expect(Page.Locator("#" + id)).ToBeDisabledAsync();
        }

        UiDiagnostics.Step("clone as reader");
        await clone.ClickAsync();
        await Assertions.Expect(Page).ToHaveURLAsync(AdminPathPattern("/applications/clone/" + applicationId));
        await Assertions.Expect(shell.AccessDenied).ToBeVisibleAsync();
    }

    [TestCase("/applications/new")]
    [TestCase("/apiresources/new")]
    [TestCase("/systempermissions/new")]
    public async Task Reader_direct_write_routes_are_denied(string route)
    {
        await SignInAsync(ReaderRole);
        var shell = new AdminShell(Page);

        UiDiagnostics.Step("open write route " + route);
        await GotoAdminAsync(route);
        await Assertions.Expect(shell.AccessDenied).ToBeVisibleAsync();
        await Assertions.Expect(Page.GetByRole(AriaRole.Button, new() { Name = "Create", Exact = true })).ToHaveCountAsync(0);
    }

    [Test]
    public async Task Logout_ends_session()
    {
        await SignInAsync(ReaderRole);
        var shell = new AdminShell(Page);

        await SignOutAsync();
        await Assertions.Expect(Page).ToHaveURLAsync(AdminPathPattern("/bye"));
        await Assertions.Expect(Page.GetByText(SignedOutText, new() { Exact = true })).ToBeVisibleAsync();
        await Assertions.Expect(Page.GetByRole(AriaRole.Link, new() { Name = "Click here", Exact = true })).ToBeVisibleAsync();

        UiDiagnostics.Step("protected route after logout");
        await GotoAdminAsync("/applications");
        await Assertions.Expect(Page).ToHaveURLAsync(AdminPathPattern("/"));
        await Assertions.Expect(shell.LoginButton).ToBeVisibleAsync();
    }

    private async Task AssertListHasNoCreateLinkAsync(AdminShell shell, string section, string createLink)
    {
        UiDiagnostics.Step("open " + section);
        await shell.NavLink(section).ClickAsync();
        await Assertions.Expect(Page.GetByRole(AriaRole.Heading, new() { Name = section, Exact = true, Level = 3 })).ToBeVisibleAsync();
        await Assertions.Expect(Page.GetByRole(AriaRole.Columnheader, new() { Name = IdentifierColumn }).First).ToBeVisibleAsync();
        await Assertions.Expect(Page.GetByRole(AriaRole.Link, new() { Name = createLink, Exact = true })).ToHaveCountAsync(0);
    }

    private Regex AdminPathPattern(string path) =>
        new("^" + Regex.Escape(AdminUri(path).AbsoluteUri) + "(?:[?#].*)?$", RegexOptions.CultureInvariant);
}
