using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Playwright;

namespace IdentityServer.Automation.Ui.Adapters;

/// <summary>
/// Application editor (/applications/edit/{id}): inline edit, clone, delete, switches and role-mapping entry points.
/// Cleanup goes through the UI only.
/// </summary>
public sealed class ApplicationEditor(IPage p)
{
    public const string IsEnabledSwitch = "Is Enabled";
    public const string RequireClientSecretSwitch = "Require Client Secret";
    public const string RequirePkceSwitch = "Require PKCE";
    public const string DeleteConfirmationText = "Are you sure you want to delete this application?";
    public const string EditDisplayNameDialogTitle = "Edit Application Display Name";

    private static readonly Regex EditUrl = new(@"/applications/edit/(\d+)(?:[/?#]|$)", RegexOptions.CultureInvariant);

    private readonly IPage _page = p ?? throw new ArgumentNullException(nameof(p));
    private readonly AdminShell _shell = new(p);

    public AdminShell Shell => _shell;

    public ILocator Heading(string displayName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(displayName);
        return _page.GetByRole(AriaRole.Heading, new() { Level = 3, Name = $"Application '{displayName}'", Exact = true });
    }

    public ILocator Button(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return _page.GetByRole(AriaRole.Button, new() { Name = name, Exact = true });
    }

    public ILocator DeleteButton => Button("Delete");

    public ILocator CloneButton => Button("Clone");

    // ClientSecretList renders a second exact 'History' button; the page header one precedes it in ApplicationEditPage.razor.
    public ILocator HistoryButton => Button("History").First;

    public ILocator ExportButton => Button("Export");

    public ILocator CancelButton => Button("Cancel");

    public ILocator EditPencil => Button("Edit");

    public ILocator Switch(string label)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(label);
        return _page.GetByRole(AriaRole.Switch, new() { Name = label, Exact = true });
    }

    // ClientRoleMapList.razor: 'Role Mappings' is a plain h5 (no region) and Import is a TelerikButton rendered as a button.
    public ILocator RoleMappingsImportLink => Button("Import");

    public async Task EditDisplayNameAsync(string newName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(newName);
        // ClientInfoEdit.razor places the Display Name pencil before the Description pencil; the dialog title check guards the choice.
        await EditPencil.First.ClickAsync();
        var dialog = _shell.Dialog(EditDisplayNameDialogTitle);
        await Assertions.Expect(dialog).ToBeVisibleAsync();
        await dialog.GetByLabel("Display Name").FillAsync(newName);
        await dialog.GetByRole(AriaRole.Button, new() { Name = "Submit", Exact = true }).ClickAsync();
        await _shell.ExpectNotificationAsync("Display Name updated.");
        await Assertions.Expect(dialog).ToBeHiddenAsync();
    }

    public async Task DeleteAsync(string clientId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        await DeleteButton.ClickAsync();
        await _shell.ConfirmAsync(DeleteConfirmationText);
        await _shell.ExpectNotificationAsync($"Application '{clientId}' deleted.");
    }

    public async Task<int> CloneAsync(string newId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(newId);
        if (!TryParseEditId(_page.Url, out var originalId))
        {
            throw new InvalidOperationException("CloneAsync must start on an application edit page (/applications/edit/{id}).");
        }

        await CloneButton.ClickAsync();
        await Assertions.Expect(_page).ToHaveURLAsync(new Regex($@"/applications/clone/{originalId}(?:[/?#]|$)", RegexOptions.CultureInvariant));
        await _page.GetByLabel("Identifier").FillAsync(newId);
        await Button("Create").ClickAsync();
        await _shell.ExpectNotificationAsync($"New Application '{newId}' created.");
        await _page.WaitForURLAsync(url => TryParseEditId(url, out var id) && id != originalId);

        if (!TryParseEditId(_page.Url, out var newApplicationId))
        {
            throw new InvalidOperationException("The cloned application edit URL did not contain an application id.");
        }
        return newApplicationId;
    }

    private static bool TryParseEditId(string url, out int id)
    {
        id = 0;
        var match = EditUrl.Match(url ?? string.Empty);
        return match.Success && int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out id);
    }
}
