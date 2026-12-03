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
/// UI-J09: System Permission name validation, environment set-up with Reader-then-Writer grants, and the empty user search.
/// Signs in as Admin. Grants go only to the dedicated assignee and are revoked by class cleanup.
/// </summary>
[TestFixture]
[Category(Categories.Deployed)]
[Category(Categories.Journey)]
[Category(Categories.Mutating)]
public sealed class SystemPermissionRoleTests : BrowserSessionFixture
{
    public const string EnvironmentSymbol = "TEST_SP_ENVIRONMENT_NAME";
    public const string AssigneeSymbol = "TEST_ROLE_ASSIGNEE_DISPLAY_NAME";
    private const string PatternError = "Only lowercase letters, digits, and hyphens are allowed.";
    private const string MaxLengthError = "Name cannot exceed 50 characters.";
    private const string EmptyRolesText = "None";
    private const int MaxNameLength = 50;

    protected override string SuiteName => Categories.Journey;

    [OneTimeSetUp]
    public void VerifyClassInputs() =>
        PrerequisiteGuard.RequireClassInputs(Settings, EnvironmentSymbol, AssigneeSymbol);

    [Test]
    public async Task System_permission_name_validation()
    {
        await SignInAsync(EntraCredentials.AdminRole);
        var sp = new SystemPermissionsPage(Page);
        var name = Namer.Next("sp");
        var tooLong = (name + "-" + new string('x', MaxNameLength)).Substring(0, MaxNameLength + 1);
        var patternError = Page.GetByText(PatternError, new() { Exact = true });
        var lengthError = Page.GetByText(MaxLengthError, new() { Exact = true });

        await sp.OpenAsync();
        await sp.CreateLink.ClickAsync();
        await sp.DescriptionInput.FillAsync("Automation validation " + name);

        await SubmitNameAsync(sp, "Bad Name");
        await Expect(patternError).ToBeVisibleAsync();
        await Expect(lengthError).ToHaveCountAsync(0);
        await ExpectNotCreatedAsync(sp, "Bad Name");

        await SubmitNameAsync(sp, tooLong);
        await Expect(lengthError).ToBeVisibleAsync();
        await Expect(patternError).ToHaveCountAsync(0);
        await ExpectNotCreatedAsync(sp, tooLong);
    }

    [Test]
    public async Task Admin_creates_system_permission_and_assigns_reader_then_writer()
    {
        var env = Settings.Require(EnvironmentSymbol);
        var user = Settings.Require(AssigneeSymbol);
        await SignInAsync(EntraCredentials.AdminRole);
        var sp = new SystemPermissionsPage(Page);
        var name = Namer.Next("sp");

        var id = await CreatePermissionAsync(sp, name);
        await Expect(Page).ToHaveURLAsync(new Regex("/systempermissions/edit/" + id.ToString(CultureInfo.InvariantCulture) + "$", RegexOptions.CultureInvariant));
        await Expect(sp.EditHeading(name)).ToBeVisibleAsync();

        await AddEnvironmentAsync(sp, id, env);
        await Expect(sp.RolesCard(env).GetByText(EmptyRolesText, new() { Exact = true })).ToBeVisibleAsync();

        var picker = await sp.OpenRolePickerAsync(env, SystemPermissionsPage.Reader);
        await Expect(picker.GetByRole(AriaRole.Heading, new() { Name = "Role: " + SystemPermissionsPage.Reader, Exact = true })).ToBeVisibleAsync();
        await sp.SearchUsersAsync(picker, user);
        var userRow = picker.GetByRole(AriaRole.Row).Filter(new() { Has = Page.GetByText(user, new() { Exact = true }) });
        await userRow.GetByRole(AriaRole.Checkbox).CheckAsync();
        await Expect(picker.GetByText("Users: 1 selected", new() { Exact = true })).ToBeVisibleAsync();
        await picker.GetByRole(AriaRole.Button, new() { Name = SystemPermissionsPage.AssignRoleButton, Exact = true }).ClickAsync();
        await Expect(picker).ToBeHiddenAsync();
        await sp.Shell.ExpectNotificationAsync($"Granted {SystemPermissionsPage.Reader} Role to '{user}' in {env}.");
        await Expect(sp.RoleRow(env, user, SystemPermissionsPage.Reader)).ToBeVisibleAsync();
        var grant = RegisterRoleCleanup(id, env, user, SystemPermissionsPage.Reader);

        await sp.AddUserAsync(env, SystemPermissionsPage.Writer, user, promotesExistingReader: true);
        grant.Role = SystemPermissionsPage.Writer;
        await Expect(UserRows(sp, env, user)).ToHaveCountAsync(1);
        await Expect(sp.RoleRow(env, user, SystemPermissionsPage.Reader)).ToHaveCountAsync(0);
    }

    [Test]
    public async Task Role_picker_shows_empty_user_search()
    {
        var env = Settings.Require(EnvironmentSymbol);
        await SignInAsync(EntraCredentials.AdminRole);
        var sp = new SystemPermissionsPage(Page);
        var id = await CreatePermissionAsync(sp, Namer.Next("sp"));
        await AddEnvironmentAsync(sp, id, env);

        var picker = await sp.OpenRolePickerAsync(env, SystemPermissionsPage.Reader);
        await sp.SearchUsersAsync(picker, Namer.RunId8 + "-nouser");
        await Expect(sp.NoUsers).ToBeVisibleAsync();
        await Expect(picker.GetByRole(AriaRole.Button, new() { Name = SystemPermissionsPage.AssignRoleButton, Exact = true })).ToHaveCountAsync(0);
        await sp.CloseRolePickerAsync(picker);
        await Expect(sp.RolesCard(env).GetByText(EmptyRolesText, new() { Exact = true })).ToBeVisibleAsync();
    }

    private static async Task SubmitNameAsync(SystemPermissionsPage sp, string name)
    {
        await sp.SystemNameInput.FillAsync(name);
        await sp.CreateButton.ClickAsync();
    }

    private async Task ExpectNotCreatedAsync(SystemPermissionsPage sp, string name)
    {
        await Expect(Page.GetByText($"New System Permission '{name}' Created.", new() { Exact = true })).ToHaveCountAsync(0);
        await Expect(Page).Not.ToHaveURLAsync(SystemPermissionsPage.EditUrl);
        await Expect(sp.CreateButton).ToBeVisibleAsync();
    }

    private async Task<int> CreatePermissionAsync(SystemPermissionsPage sp, string name)
    {
        var id = await sp.CreateAsync(name);
        RegisterClassCleanup(EditRoute(id), async (page, _) =>
        {
            var cleanup = await OpenEditAsync(page, id);
            await cleanup.DeleteAsync(name);
        });
        return id;
    }

    private async Task AddEnvironmentAsync(SystemPermissionsPage sp, int id, string env)
    {
        await sp.AddEnvironmentAsync(env);
        RegisterClassCleanup(EditRoute(id) + " environment", async (page, _) =>
        {
            var cleanup = await OpenEditAsync(page, id);
            await cleanup.RemoveEnvironmentAsync(env);
        });
    }

    private RoleGrant RegisterRoleCleanup(int id, string env, string user, string role)
    {
        var grant = new RoleGrant(role);
        RegisterClassCleanup(EditRoute(id) + " role", async (page, _) =>
        {
            // The product refuses to remove an environment's only Writer on its own (SystemPermissionEnvironmentInfo.RoleDeletion);
            // the environment cleanup, which runs next, removes that grant with all assignments.
            if (grant.Role == SystemPermissionsPage.Writer)
            {
                return;
            }

            var cleanup = await OpenEditAsync(page, id);
            await cleanup.RemoveRoleAsync(env, user, grant.Role);
        });
        return grant;
    }

    private async Task<SystemPermissionsPage> OpenEditAsync(IPage page, int id)
    {
        await GotoAdminAsync(EditRoute(id), page);
        return new SystemPermissionsPage(page);
    }

    private static ILocator UserRows(SystemPermissionsPage sp, string env, string user) =>
        sp.RolesCard(env).GetByRole(AriaRole.Row)
            .Filter(new() { Has = sp.Page.GetByRole(AriaRole.Cell, new() { Name = user, Exact = true }) });

    private static string EditRoute(int id) => "/systempermissions/edit/" + id.ToString(CultureInfo.InvariantCulture);

    private sealed class RoleGrant(string role)
    {
        public string Role { get; set; } = role;
    }
}
