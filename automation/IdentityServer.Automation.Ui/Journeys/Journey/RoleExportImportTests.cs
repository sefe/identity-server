using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using IdentityServer.Automation.Shared;
using IdentityServer.Automation.Ui.Adapters;
using IdentityServer.Automation.Ui.Infrastructure;
using Microsoft.Playwright;
using NUnit.Framework;
using static Microsoft.Playwright.Assertions;

namespace IdentityServer.Automation.Ui.Journeys.Journey;

/// <summary>UI-J08: role-mapping import (rejection, add-merge, navigation lock) and export download. Signs in as Writer.</summary>
[TestFixture]
[Category(Categories.Deployed)]
[Category(Categories.Journey)]
[Category(Categories.Mutating)]
public sealed class RoleExportImportTests : BrowserSessionFixture
{
    private const string RoleMappingGroupSymbol = "TEST_ROLE_MAPPING_GROUP_ID";
    private const string LeaveConfirmationText = "The entered information will be lost. Are you sure you want to leave?";
    private const string ValidationHeadingText = "File Data Validation";
    private const string ValidatingText = "Validating file data...";
    private const string SecurityGroupMappingType = "SecurityGroup";
    private const string BeforeUnloadDialogType = "beforeunload";

    private static readonly Regex ImportRoute = new(@"/applications/edit/\d+/import/roles$", RegexOptions.CultureInvariant);

    protected override string SuiteName => Categories.Journey;

    [SetUp]
    public void AnswerNativeDialogs() => Page.Dialog += OnNativeDialog;

    [Test]
    public async Task Import_rejects_unparseable_file()
    {
        var app = await CreateApplicationAsync();
        var wizard = await OpenImportAsync(app);
        var file = TempFile("invalid");
        try
        {
            await File.WriteAllTextAsync(file, "this is not role mappings json");
            await wizard.SelectFileAsync(file);

            await Expect(wizard.InvalidFile).ToBeVisibleAsync();
            // RoleImportWizard.razor renders Validate only after a successful parse, so an unparseable file cannot advance.
            await Expect(wizard.ValidateButton).ToHaveCountAsync(0);
            await Expect(wizard.ProceedButton).ToHaveCountAsync(0);
            await Expect(wizard.SelectedFileMetadata).ToHaveCountAsync(0);

            await wizard.ResetSelectedFileButton.ClickAsync();
            await Expect(wizard.InvalidFile).ToHaveCountAsync(0);
            await Expect(wizard.ResetSelectedFileButton).ToHaveCountAsync(0);
        }
        finally
        {
            DeleteQuietly(file);
        }
    }

    [Test]
    public async Task Import_validates_reviews_and_applies_add_merge()
    {
        var app = await CreateApplicationAsync();
        var role = Namer.NextCompact("rl");
        await ImportAsync(app, role);
    }

    [Test]
    public async Task Navigation_lock_confirms_leaving_mid_import()
    {
        var app = await CreateApplicationAsync();
        var wizard = await OpenImportAsync(app);
        var file = TempFile("import");
        try
        {
            await WriteImportFileAsync(file, app, Namer.NextCompact("rl"));
            await wizard.SelectFileAsync(file);
            await Expect(wizard.SelectedFileMetadata).ToBeVisibleAsync();

            var shell = new AdminShell(Page);
            await shell.NavLink(AdminShell.Applications).ClickAsync();
            await Expect(shell.Dialog(LeaveConfirmationText)).ToBeVisibleAsync();
            await shell.CancelAsync(LeaveConfirmationText);

            await Expect(Page).ToHaveURLAsync(ImportRoute);
            await Expect(wizard.Heading).ToBeVisibleAsync();
            await Expect(wizard.SelectedFileMetadata).ToBeVisibleAsync();
        }
        finally
        {
            DeleteQuietly(file);
        }
    }

    [Test]
    public async Task Export_downloads_selected_role_mappings()
    {
        var app = await CreateApplicationAsync();
        var role = Namer.NextCompact("rl");
        await ImportAsync(app, role);

        var wizard = new RoleImportWizard(Page);
        await wizard.OpenExportDialogAsync();
        await Expect(wizard.SecurityGroupCheckbox).ToBeCheckedAsync();
        await Expect(wizard.UserObjectIdCheckbox).ToBeCheckedAsync();

        await wizard.SecurityGroupCheckbox.UncheckAsync();
        await wizard.UserObjectIdCheckbox.UncheckAsync();
        // The type checkboxes do not notify the form, so AtLeastOneSelectedValidation reports on the submit attempt.
        await wizard.ClickDialogExportAsync();
        await wizard.ExpectNoTypeMessageAsync();
        await Expect(wizard.ExportDialog).ToBeVisibleAsync();

        await wizard.SecurityGroupCheckbox.CheckAsync();
        await wizard.UserObjectIdCheckbox.CheckAsync();
        var download = await wizard.ExportAsync();

        var suggested = download.SuggestedFilename;
        Assert.That(suggested, Does.StartWith("roleMappings_Client_" + app.ClientId + "_"));
        Assert.That(suggested, Does.EndWith(".json"));

        var saved = TempFile("export");
        try
        {
            await download.SaveAsAsync(saved);
            using var document = JsonDocument.Parse(await File.ReadAllTextAsync(saved));
            var root = document.RootElement;
            Assert.That(root.GetProperty("Metadata").GetProperty("Entity").GetProperty("Name").GetString(), Is.EqualTo(app.ClientId));

            var exported = root.GetProperty("Roles").EnumerateArray()
                .Where(r => string.Equals(r.GetProperty("RoleName").GetString(), role, StringComparison.Ordinal))
                .ToList();
            Assert.That(exported, Has.Count.EqualTo(1), "exported roles named " + role);

            var hasGroupMapping = exported[0].GetProperty("Mappings").EnumerateArray().Any(m =>
                string.Equals(m.GetProperty("MappingType").GetString(), SecurityGroupMappingType, StringComparison.Ordinal)
                && string.Equals(m.GetProperty("Value").GetString(), app.GroupId, StringComparison.OrdinalIgnoreCase));
            Assert.That(hasGroupMapping, Is.True, "exported role carries the imported SecurityGroup mapping");
        }
        finally
        {
            DeleteQuietly(saved);
        }
    }

    private Task<int> Bind(Func<IPage, Task> trigger) =>
        AssertWriteEnvironmentBindingAsync(Page, EnvironmentPicker.ApiPath, trigger, EnvironmentPicker.Rows);

    private async Task<TestApplication> CreateApplicationAsync()
    {
        var envDisplay = Settings.Require(EnvDisplayNameSymbol);
        var groupId = Settings.Require(RoleMappingGroupSymbol);
        await SignInAsync(EntraCredentials.WriterRole);
        var clientId = Namer.Next("app");
        var display = "UI role import " + clientId;

        await GotoAdminAsync("/applications");
        var applications = new ApplicationsPage(Page);
        await applications.CreateLink.ClickAsync();
        var id = await applications.CreateAsync(clientId, display, envDisplay, Bind);
        RegisterCleanup(EditRoute(id), async (page, _) =>
        {
            await GotoAdminAsync(EditRoute(id), page);
            await new ApplicationEditor(page).DeleteAsync(clientId);
        });

        await Expect(new ApplicationEditor(Page).Heading(display)).ToBeVisibleAsync();
        return new TestApplication(id, clientId, display, groupId);
    }

    private async Task<RoleImportWizard> OpenImportAsync(TestApplication app)
    {
        await new ApplicationEditor(Page).RoleMappingsImportLink.ClickAsync();
        await Expect(Page).ToHaveURLAsync(ImportRoute);
        var wizard = new RoleImportWizard(Page);
        await Expect(wizard.Heading).ToHaveTextAsync(RoleImportWizard.HeadingPrefix + " '" + app.Display + "'");
        return wizard;
    }

    private async Task ImportAsync(TestApplication app, string role)
    {
        var wizard = await OpenImportAsync(app);
        var file = TempFile("import");
        try
        {
            await WriteImportFileAsync(file, app, role);

            await wizard.SelectFileAsync(file);
            await Expect(wizard.SelectedFileMetadata).ToBeVisibleAsync();
            await Expect(RolesInFileTotalValue(wizard)).ToHaveTextAsync("1");

            await wizard.ValidateButton.ClickAsync();
            await Expect(Page.GetByText(ValidationHeadingText, new() { Exact = true })).ToBeVisibleAsync();
            await Expect(Page.GetByText(ValidatingText, new() { Exact = true })).ToBeHiddenAsync();
            await wizard.ProceedButton.ClickAsync();

            await Expect(wizard.PlannedChangesReview).ToBeVisibleAsync();
            await Expect(wizard.Strategy).ToBeCheckedAsync();
            await Expect(Page.GetByRole(AriaRole.Row).Filter(new() { HasText = role })).Not.ToHaveCountAsync(0);

            await wizard.ImportButton.ClickAsync();
            await Expect(wizard.ImportCompleted).ToBeVisibleAsync();
            await wizard.CompleteImportButton.ClickAsync();

            await Expect(Page).ToHaveURLAsync(new Regex(Regex.Escape(EditRoute(app.Id)) + "$", RegexOptions.CultureInvariant));
            await Expect(new ApplicationEditor(Page).Heading(app.Display)).ToBeVisibleAsync();
            // The role name appears in the role list and again in its mapping row.
            await Expect(Page.GetByText(role, new() { Exact = true }).First).ToBeVisibleAsync();
        }
        finally
        {
            DeleteQuietly(file);
        }
    }

    private ILocator RolesInFileTotalValue(RoleImportWizard wizard) =>
        Page.GetByRole(AriaRole.Row).Filter(new() { Has = wizard.RolesInFileTotal }).GetByRole(AriaRole.Cell);

    private static async Task WriteImportFileAsync(string path, TestApplication app, string role)
    {
        var payload = new
        {
            Metadata = new { Entity = new { Name = app.ClientId, Type = "Client" } },
            Roles = new[]
            {
                new
                {
                    RoleName = role,
                    Mappings = new[] { new { MappingType = SecurityGroupMappingType, Value = app.GroupId } },
                },
            },
        };
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(payload));
    }

    private string TempFile(string kind) =>
        Path.Combine(Path.GetTempPath(), "role-" + kind + "-" + Namer.RunId8 + "-" + Guid.NewGuid().ToString("N") + ".json");

    private static void DeleteQuietly(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TestContext.Progress.WriteLine("temporary file not deleted: " + ex.GetType().Name);
        }
    }

    // NavigationLock sets ConfirmExternalNavigation, so the full-page UI cleanup leaving the import page raises beforeunload.
    // Every other native dialog is dismissed, as Playwright does when no handler is attached.
    private static void OnNativeDialog(object? sender, IDialog dialog) => _ = AnswerNativeDialogAsync(dialog);

    private static async Task AnswerNativeDialogAsync(IDialog dialog)
    {
        try
        {
            if (string.Equals(dialog.Type, BeforeUnloadDialogType, StringComparison.Ordinal))
            {
                await dialog.AcceptAsync();
            }
            else
            {
                await dialog.DismissAsync();
            }
        }
        catch (PlaywrightException ex)
        {
            TestContext.Progress.WriteLine("native dialog not answered: " + ex.GetType().Name);
        }
    }

    private static string EditRoute(int id) => "/applications/edit/" + id.ToString(CultureInfo.InvariantCulture);

    private sealed record TestApplication(int Id, string ClientId, string Display, string GroupId);
}
