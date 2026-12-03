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
/// UI-J04: application validation, create, inline edit, duplicate identifier, clone, dirty cancel and unknown id.
/// Every environment choice passes the TEST_SYSTEM_PERMISSION_ENV_ID binding check; created data is deleted through the UI.
/// </summary>
[TestFixture]
[Category(Categories.Deployed)]
[Category(Categories.Journey)]
[Category(Categories.Mutating)]
public sealed class ApplicationLifecycleTests : BrowserSessionFixture
{
    private const string ApplicationsRoute = "/applications";
    private const string NewRoute = "/applications/new";
    private const string EditRoutePrefix = "/applications/edit/";
    private const string CloneRoutePrefix = "/applications/clone/";
    private const string UnknownEditRoute = "/applications/edit/2147483647";
    private const string NameKind = "app";
    private const string PatternError = "Only lowercase letters, digits, and hyphens are allowed.";
    private const string IdentifierLengthError = "Identifier cannot exceed 50 characters.";
    private const string DisplayNameRequiredError = "The Display Name field is required.";
    private const string DisplayNameLengthError = "Display name cannot be empty or exceed 100 characters.";
    private const string NewIdentifierRequired = "Please provide a new unique identifier.";
    private const string NotCopiedText = "won't be copied";
    private const string LeaveDirtyText = "The entered information will be lost. Are you sure you want to leave?";
    private const string ErrorMarker = "Error!";
    private const string GrantName = "Client Credentials";
    private const string AddGrantButton = "+";
    private const string CancelButtonName = "Cancel";
    private static readonly Regex EditUrl = new(@"/applications/edit/(\d+)(?:[/?#]|$)", RegexOptions.CultureInvariant);
    private static readonly string[] CloneExclusions = { "Secrets", "API Scopes", "CORS Origins", "Redirect URIs (except localhost)" };

    protected override string SuiteName => Categories.Journey;

    private string EnvDisplay => Settings.Require(EnvDisplayNameSymbol);

    [Test]
    public async Task Writer_sees_inline_identifier_validation()
    {
        await SignInAsync(EntraCredentials.WriterRole);
        var applications = await OpenCreateFormAsync();

        UiDiagnostics.Step("submit invalid identifier and empty display name");
        await applications.FillAsync("Bad_ID!", string.Empty);
        await applications.CreateButton.ClickAsync();
        await Expect(applications.ValidationMessage(PatternError)).ToBeVisibleAsync();
        await Expect(applications.ValidationMessage(DisplayNameRequiredError)).ToBeVisibleAsync();

        UiDiagnostics.Step("submit over-length identifier and display name");
        await applications.FillAsync(new string('a', 51), new string('d', 101));
        await applications.CreateButton.ClickAsync();
        await Expect(applications.ValidationMessage(IdentifierLengthError)).ToBeVisibleAsync();
        await Expect(applications.ValidationMessage(DisplayNameLengthError)).ToBeVisibleAsync();
        await Expect(applications.ValidationMessage(PatternError)).ToHaveCountAsync(0);
        await Expect(applications.ValidationMessage(DisplayNameRequiredError)).ToHaveCountAsync(0);

        await Expect(Page).ToHaveURLAsync(AdminUri(NewRoute).AbsoluteUri);
    }

    [Test]
    public async Task Writer_creates_application_and_lands_on_editor()
    {
        await SignInAsync(EntraCredentials.WriterRole);
        var clientId = Namer.Next(NameKind);
        var display = DisplayFor(clientId);
        var id = await CreateApplicationAsync(clientId, display);

        var editor = new ApplicationEditor(Page);
        await Expect(Page).ToHaveURLAsync(AdminUri(EditRoute(id)).AbsoluteUri);
        await Expect(editor.Heading(display)).ToBeVisibleAsync();
        await Expect(editor.DeleteButton).ToBeVisibleAsync();
        await Expect(editor.CloneButton).ToBeVisibleAsync();
        await Expect(editor.HistoryButton).ToBeVisibleAsync();
    }

    [Test]
    public async Task Writer_edits_display_name_inline()
    {
        await SignInAsync(EntraCredentials.WriterRole);
        var clientId = Namer.Next(NameKind);
        var display = DisplayFor(clientId);
        await CreateApplicationAsync(clientId, display);

        var editor = new ApplicationEditor(Page);
        await Expect(editor.Heading(display)).ToBeVisibleAsync();
        var renamed = display + " renamed";
        UiDiagnostics.Step("edit display name inline");
        await editor.EditDisplayNameAsync(renamed);
        await Expect(editor.Heading(renamed)).ToBeVisibleAsync();
        await Expect(editor.Heading(display)).ToHaveCountAsync(0);
    }

    [Test]
    public async Task Duplicate_identifier_shows_server_error()
    {
        await SignInAsync(EntraCredentials.WriterRole);
        var clientId = Namer.Next(NameKind);
        var firstId = await CreateApplicationAsync(clientId, DisplayFor(clientId));

        UiDiagnostics.Step("submit duplicate identifier");
        var applications = await OpenCreateFormAsync();
        await AddGrantAsync();
        await applications.FillAsync(clientId, DisplayFor(clientId) + " duplicate");
        await applications.SelectPermissionAsync(EnvDisplay, Bind);
        await applications.CreateButton.ClickAsync();

        try
        {
            var shell = new AdminShell(Page);
            await Expect(shell.ErrorAlert.Filter(new() { HasText = ErrorMarker })).ToBeVisibleAsync();
            await Expect(Page).ToHaveURLAsync(AdminUri(NewRoute).AbsoluteUri);
            await Expect(Page.GetByText($"Application '{clientId}' created.", new() { Exact = true })).ToHaveCountAsync(0);
        }
        finally
        {
            RegisterUnexpectedEditor(firstId, clientId);
        }
    }

    [Test]
    public async Task Writer_clones_application_requiring_new_identifier()
    {
        await SignInAsync(EntraCredentials.WriterRole);
        var clientId = Namer.Next(NameKind);
        var display = DisplayFor(clientId);
        var id = await CreateApplicationAsync(clientId, display);

        UiDiagnostics.Step("open clone form");
        await new ApplicationEditor(Page).CloneButton.ClickAsync();
        await Expect(Page).ToHaveURLAsync(AdminUri(CloneRoute(id)).AbsoluteUri);
        var title = new Regex("^Cloning Application '" + Regex.Escape(display) + "'$", RegexOptions.CultureInvariant);
        await Expect(Page.GetByText(title)).ToBeVisibleAsync();
        await Expect(Page.GetByText(NotCopiedText, new() { Exact = true })).ToBeVisibleAsync();
        foreach (var exclusion in CloneExclusions)
        {
            await Expect(ExclusionItem(exclusion)).ToHaveCountAsync(1);
        }

        var form = new ApplicationsPage(Page);
        await Expect(form.Identifier).ToHaveValueAsync(clientId);
        await form.SelectPermissionAsync(EnvDisplay, Bind);

        UiDiagnostics.Step("submit clone with the source identifier");
        await form.CreateButton.ClickAsync();
        await Expect(Page.GetByText(NewIdentifierRequired, new() { Exact = true })).ToBeVisibleAsync();
        await Expect(Page).ToHaveURLAsync(AdminUri(CloneRoute(id)).AbsoluteUri);
        await Expect(Page.GetByText($"New Application '{clientId}' created.", new() { Exact = true })).ToHaveCountAsync(0);

        UiDiagnostics.Step("submit clone with a new identifier");
        var cloneClientId = Namer.Next(NameKind);
        await form.Identifier.FillAsync(cloneClientId);
        await form.CreateButton.ClickAsync();
        await Page.WaitForURLAsync(url => TryParseEditId(url, out var created) && created != id);
        if (!TryParseEditId(Page.Url, out var cloneId))
        {
            throw new InvalidOperationException("The cloned application edit URL did not contain an application id.");
        }

        RegisterApplicationCleanup(cloneId, cloneClientId);
        await new AdminShell(Page).ExpectNotificationAsync($"New Application '{cloneClientId}' created.");
    }

    [Test]
    public async Task Dirty_cancel_asks_confirmation()
    {
        await SignInAsync(EntraCredentials.WriterRole);
        var applications = await OpenCreateFormAsync();
        var shell = new AdminShell(Page);
        var description = "Unsaved description " + Namer.Next(NameKind);
        var formCancel = Page.GetByRole(AriaRole.Button, new() { Name = CancelButtonName, Exact = true });

        UiDiagnostics.Step("change description and cancel, then keep editing");
        await applications.Description.FillAsync(description);
        await formCancel.ClickAsync();
        await Expect(shell.Dialog(LeaveDirtyText)).ToBeVisibleAsync();
        await shell.CancelAsync(LeaveDirtyText);
        await Expect(Page).ToHaveURLAsync(AdminUri(NewRoute).AbsoluteUri);
        await Expect(applications.Description).ToHaveValueAsync(description);

        UiDiagnostics.Step("cancel again and confirm leaving");
        await formCancel.ClickAsync();
        await shell.ConfirmAsync(LeaveDirtyText);
        await Expect(Page).ToHaveURLAsync(AdminUri(ApplicationsRoute).AbsoluteUri);
    }

    [Test]
    public async Task Unknown_application_id_shows_error()
    {
        await SignInAsync(EntraCredentials.ReaderRole);
        await GotoAdminAsync(UnknownEditRoute);

        var shell = new AdminShell(Page);
        var editor = new ApplicationEditor(Page);
        await Expect(shell.ErrorAlert.Filter(new() { HasText = ErrorMarker })).ToBeVisibleAsync();
        await Expect(editor.DeleteButton).ToHaveCountAsync(0);
    }

    private Task<int> Bind(Func<IPage, Task> trigger) =>
        AssertWriteEnvironmentBindingAsync(Page, EnvironmentPicker.ApiPath, trigger, EnvironmentPicker.Rows);

    private async Task<ApplicationsPage> OpenCreateFormAsync()
    {
        UiDiagnostics.Step("open create application form");
        await GotoAdminAsync(ApplicationsRoute);
        var applications = new ApplicationsPage(Page);
        await applications.CreateLink.ClickAsync();
        await Expect(Page).ToHaveURLAsync(AdminUri(NewRoute).AbsoluteUri);
        return applications;
    }

    // ClientDtoCreate.AllowedGrantTypes is NotEmpty; the create form starts with no grant selected.
    private async Task AddGrantAsync()
    {
        var pill = Page.GetByRole(AriaRole.Group, new() { Name = GrantName, Exact = true });
        var add = pill.GetByRole(AriaRole.Button, new() { Name = AddGrantButton, Exact = true });
        await add.ClickAsync();
        await Expect(add).ToHaveCountAsync(0);
    }

    private async Task<int> CreateApplicationAsync(string clientId, string display)
    {
        var applications = await OpenCreateFormAsync();
        await AddGrantAsync();
        UiDiagnostics.Step("create application");
        var id = await applications.CreateAsync(clientId, display, EnvDisplay, Bind);
        RegisterApplicationCleanup(id, clientId);
        return id;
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

    private void RegisterUnexpectedEditor(int knownId, string clientId)
    {
        if (TryParseEditId(Page.Url, out var id) && id != knownId)
        {
            RegisterApplicationCleanup(id, clientId);
        }
    }

    private ILocator ExclusionItem(string text)
    {
        var pattern = @"^\s*" + string.Join(@"\s+", text.Split(' ').Select(Regex.Escape)) + @"\s*$";
        return Page.GetByRole(AriaRole.Listitem).Filter(new() { HasTextRegex = new Regex(pattern, RegexOptions.CultureInvariant) });
    }

    private static string DisplayFor(string clientId) => "Automation " + clientId;

    private static string EditRoute(int id) => EditRoutePrefix + id.ToString(CultureInfo.InvariantCulture);

    private static string CloneRoute(int id) => CloneRoutePrefix + id.ToString(CultureInfo.InvariantCulture);

    private static bool TryParseEditId(string url, out int id)
    {
        id = 0;
        var match = EditUrl.Match(url ?? string.Empty);
        return match.Success && int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out id);
    }
}
