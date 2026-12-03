using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Playwright;

namespace IdentityServer.Automation.Ui.Adapters;

/// <summary>
/// System Permission create, environment and role-grant adapter, plus UI-only revoke actions for class cleanup.
/// Texts mirror Pages/SystemPermission/*.razor, Components/SystemPermission/*.razor and SystemOwnerService.
/// </summary>
public sealed class SystemPermissionsPage(IPage p)
{
    public const string CreateLinkText = "Create New System Permission";
    public const string SystemNameLabel = "System Name";
    public const string DescriptionLabel = "Description";
    public const string EnvironmentsPlaceholder = "Click here to add environments";
    public const string UserSearchPlaceholder = "Search";
    public const string NoUsersText = "No users matching criteria.";
    public const string AddUserButton = "Add User";
    public const string AssignRoleButton = "Assign Role";
    public const string DeleteButtonText = "Delete";
    public const string DeleteConfirmationText = "Are you sure you want to delete this system permission?";
    public const string Reader = "Reader";
    public const string Writer = "Writer";

    public static readonly IReadOnlyList<string> RoleOptions = [Reader, Writer];
    public static readonly Regex EditUrl = new(@"/systempermissions/edit/(\d+)$", RegexOptions.CultureInvariant);
    public static readonly Regex ListUrl = new(@"/systempermissions$", RegexOptions.CultureInvariant);

    private static readonly Regex NonEmpty = new(@"\S", RegexOptions.CultureInvariant);

    private readonly IPage _page = p ?? throw new ArgumentNullException(nameof(p));
    private readonly AdminShell _shell = new(p);

    public IPage Page => _page;

    public AdminShell Shell => _shell;

    public ILocator ListHeading => _page.GetByRole(AriaRole.Heading, new() { Name = AdminShell.SystemPermissions, Exact = true, Level = 3 });

    public ILocator CreateLink => _page.GetByRole(AriaRole.Link, new() { Name = CreateLinkText, Exact = true });

    public ILocator SystemNameInput => _page.GetByLabel(SystemNameLabel);

    public ILocator DescriptionInput => _page.GetByLabel(DescriptionLabel);

    public ILocator CreateButton => _page.GetByRole(AriaRole.Button, new() { Name = "Create", Exact = true });

    public ILocator DeleteButton => _page.GetByRole(AriaRole.Button, new() { Name = DeleteButtonText, Exact = true });

    /// <summary>The environments TelerikMultiSelect input; the only combobox on the edit page while the role picker is closed.</summary>
    public ILocator EnvironmentsPicker => _page.GetByRole(AriaRole.Combobox);

    /// <summary>Visible only while no environment is selected; Telerik drops the placeholder once values exist.</summary>
    public ILocator EmptyEnvironmentsInput => _page.GetByPlaceholder(EnvironmentsPlaceholder, new() { Exact = true });

    public ILocator NoUsers => _page.GetByText(NoUsersText, new() { Exact = true });

    public ILocator EditHeading(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return _page.GetByRole(AriaRole.Heading, new() { Name = $"System Permission '{name}'", Exact = true, Level = 3 });
    }

    /// <summary>The environment card; the product renders a plain div.card identified only by its 'Roles - {env}' heading.</summary>
    public ILocator RolesCard(string env)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(env);
        return _page.Locator("div.card").Filter(new()
        {
            Has = _page.GetByRole(AriaRole.Heading, new() { Name = $"Roles - {env}", Exact = true }),
        });
    }

    public ILocator RoleRow(string env, string user, string role)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(user);
        RequireRole(role);
        return RolesCard(env).GetByRole(AriaRole.Row)
            .Filter(new() { Has = _page.GetByRole(AriaRole.Cell, new() { Name = user, Exact = true }) })
            .Filter(new() { Has = _page.GetByRole(AriaRole.Cell, new() { Name = role, Exact = true }) });
    }

    public ILocator RolePicker(string env)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(env);
        return _shell.Dialog($"New System Permission Role for '{env}'");
    }

    public async Task OpenAsync()
    {
        await _shell.NavLink(AdminShell.SystemPermissions).ClickAsync();
        await Assertions.Expect(_page).ToHaveURLAsync(ListUrl);
        await Assertions.Expect(ListHeading).ToBeVisibleAsync();
    }

    public async Task<int> CreateAsync(string name, string? description = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        await OpenAsync();
        await CreateLink.ClickAsync();
        await SystemNameInput.FillAsync(name);
        await DescriptionInput.FillAsync(string.IsNullOrWhiteSpace(description) ? $"Automation system permission {name}" : description);
        await CreateButton.ClickAsync();
        await _shell.ExpectNotificationAsync($"New System Permission '{name}' Created.");
        await Assertions.Expect(_page).ToHaveURLAsync(EditUrl);
        await Assertions.Expect(EditHeading(name)).ToBeVisibleAsync();
        var match = EditUrl.Match(_page.Url);
        if (!match.Success)
        {
            throw new InvalidOperationException("The System Permission edit URL did not contain an identifier.");
        }

        return int.Parse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture);
    }

    public async Task AddEnvironmentAsync(string env)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(env);
        await Assertions.Expect(RolesCard(env)).ToHaveCountAsync(0);
        var option = await OpenEnvironmentOptionAsync(env);
        await option.ClickAsync();
        await _shell.ExpectNotificationAsync($"Environment '{env}' created.");
        await Assertions.Expect(RolesCard(env)).ToBeVisibleAsync();
    }

    public async Task<ILocator> OpenRolePickerAsync(string env, string role)
    {
        RequireRole(role);
        await RolesCard(env).GetByRole(AriaRole.Button, new() { Name = AddUserButton, Exact = true }).ClickAsync();
        var picker = RolePicker(env);
        await Assertions.Expect(picker).ToBeVisibleAsync();
        await Assertions.Expect(picker.GetByRole(AriaRole.Cell)).ToHaveTextAsync(RoleOptions);
        await picker.GetByText(role, new() { Exact = true }).ClickAsync();
        await Assertions.Expect(picker.GetByRole(AriaRole.Heading, new() { Name = $"Role: {role}", Exact = true })).ToBeVisibleAsync();
        return picker;
    }

    public async Task SearchUsersAsync(ILocator picker, string text)
    {
        ArgumentNullException.ThrowIfNull(picker);
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        await picker.GetByPlaceholder(UserSearchPlaceholder).FillAsync(text);
    }

    public async Task CloseRolePickerAsync(ILocator picker)
    {
        ArgumentNullException.ThrowIfNull(picker);
        await picker.GetByRole(AriaRole.Button, new() { Name = "Close", Exact = true }).ClickAsync();
        await Assertions.Expect(picker).ToBeHiddenAsync();
    }

    /// <param name="promotesExistingReader">True when the user already holds Reader in this environment and Writer is granted; the product then updates instead of granting.</param>
    public async Task AddUserAsync(string env, string role, string user, bool promotesExistingReader = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(user);
        RequireRole(role);
        if (promotesExistingReader && role != Writer)
        {
            throw new ArgumentException("Only a Writer grant promotes an existing Reader.", nameof(promotesExistingReader));
        }

        var picker = await OpenRolePickerAsync(env, role);
        await SearchUsersAsync(picker, user);
        var userRow = picker.GetByRole(AriaRole.Row).Filter(new() { Has = _page.GetByText(user, new() { Exact = true }) });
        await userRow.GetByRole(AriaRole.Checkbox).CheckAsync();
        await picker.GetByRole(AriaRole.Button, new() { Name = AssignRoleButton, Exact = true }).ClickAsync();
        await Assertions.Expect(picker).ToBeHiddenAsync();
        await _shell.ExpectNotificationAsync(promotesExistingReader
            ? $"Updated '{user}' in {env} to Writer."
            : $"Granted {role} Role to '{user}' in {env}.");
        await Assertions.Expect(RoleRow(env, user, role)).ToBeVisibleAsync();
    }

    public async Task RemoveRoleAsync(string env, string user, string role)
    {
        var row = RoleRow(env, user, role);
        await Assertions.Expect(row).ToBeVisibleAsync();
        await row.GetByRole(AriaRole.Button).ClickAsync();
        await _shell.ConfirmAsync($"The user '{user}'");
        await _shell.ExpectNotificationAsync($"{role} Role for '{user}' in {env} removed.");
        await Assertions.Expect(row).ToHaveCountAsync(0);
    }

    public async Task RemoveEnvironmentAsync(string env)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(env);
        await Assertions.Expect(RolesCard(env)).ToBeVisibleAsync();
        var option = await OpenEnvironmentOptionAsync(env);
        await option.ClickAsync();
        await _shell.ConfirmAsync($"Are you sure you want to delete the '{env}' environment with all assignments?");
        await _shell.ExpectNotificationAsync($"Environment '{env}' removed.");
        await Assertions.Expect(RolesCard(env)).ToHaveCountAsync(0);
    }

    public async Task DeleteAsync(string name)
    {
        await Assertions.Expect(EditHeading(name)).ToBeVisibleAsync();
        await DeleteButton.ClickAsync();
        await _shell.ConfirmAsync(DeleteConfirmationText);
        await _shell.ExpectNotificationAsync($"System Permission '{name}' Deleted.");
        await Assertions.Expect(_page).ToHaveURLAsync(ListUrl);
    }

    private async Task<ILocator> OpenEnvironmentOptionAsync(string env)
    {
        await EnvironmentsPicker.ClickAsync();
        await Assertions.Expect(EnvironmentsPicker).ToHaveAttributeAsync("aria-controls", NonEmpty);
        var listId = await EnvironmentsPicker.GetAttributeAsync("aria-controls");
        if (string.IsNullOrWhiteSpace(listId))
        {
            throw new InvalidOperationException("The environments picker does not reference its option list.");
        }

        return _page.Locator($"[id=\"{listId}\"]").GetByRole(AriaRole.Option, new() { Name = env, Exact = true });
    }

    private static void RequireRole(string role)
    {
        if (role != Reader && role != Writer)
        {
            throw new ArgumentOutOfRangeException(nameof(role), role, "System Permission roles are exactly Reader and Writer.");
        }
    }
}
