using System.Globalization;
using System.Text.RegularExpressions;
using IdentityServer.Automation.Ui.Infrastructure;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace IdentityServer.Automation.Ui.Adapters;

/// <summary>
/// Client secret card on the application editor. The shown-once value is asserted inside a SensitiveScope
/// with a pattern only; this adapter never reads it.
/// </summary>
public sealed class SecretList(IPage p)
{
    public const string EmptyMessage = "This application doesn't have any client secrets.";
    public const string AddButtonName = "Add New Secret";
    public const string DescriptionLabel = "Description";
    public const string ValidityYearsLabel = "Validity Period (years)";
    public const string CreateButtonName = "Create";
    public const string ValueDialogTitle = "New Secret Value";
    public const string ShownOnceWarning = "Warning! The secret value is only displayed once.";
    public const string ValueTextboxName = "Value of the created secret";
    public const string CopyButtonName = "Copy";
    public const string CopiedMessage = "The secret value was copied to the clipboard!";
    public const string CloseButtonName = "Close";
    public const string DeleteQuestion = "Are you sure you want to delete this secret?";

    private static readonly Regex AnyValue = new(".+", RegexOptions.CultureInvariant);

    private readonly IPage _page = p ?? throw new ArgumentNullException(nameof(p));
    private readonly AdminShell _shell = new(p);

    public ILocator EmptyText => _page.GetByText(EmptyMessage, new() { Exact = true });

    public ILocator AddButton => _page.GetByRole(AriaRole.Button, new() { Name = AddButtonName, Exact = true });

    public ILocator Description => _page.GetByLabel(DescriptionLabel, new() { Exact = true });

    public ILocator ValidityYears => _page.GetByLabel(ValidityYearsLabel, new() { Exact = true });

    public ILocator CreateButton => _page.GetByRole(AriaRole.Button, new() { Name = CreateButtonName, Exact = true });

    public ILocator ValueDialog => _shell.Dialog(ValueDialogTitle);

    public ILocator ValueTextbox => _page.GetByRole(AriaRole.Textbox, new() { Name = ValueTextboxName, Exact = true });

    public ILocator Hint(int max) =>
        _page.GetByText("Maximum: " + max.ToString(CultureInfo.InvariantCulture) + " years", new() { Exact = true });

    public ILocator Row(string desc)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(desc);
        return _page.GetByRole(AriaRole.Row).Filter(new() { HasText = desc });
    }

    public async Task CreateAndVerifyShownOnceAsync(string desc, int? years = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(desc);
        UiDiagnostics.Step("fill new secret form");
        await Description.FillAsync(desc);
        if (years is int validity)
        {
            await ValidityYears.FillAsync(validity.ToString(CultureInfo.InvariantCulture));
            await ValidityYears.PressAsync("Tab");
        }

        using var s = UiDiagnostics.SensitiveScope();
        UiDiagnostics.Step("create secret");
        await CreateButton.ClickAsync();
        await _shell.ExpectNotificationAsync("New secret '" + desc + "' Created.");

        var dialog = ValueDialog;
        await Expect(dialog.GetByText(ShownOnceWarning)).ToBeVisibleAsync();
        await Expect(dialog.GetByRole(AriaRole.Textbox, new() { Name = ValueTextboxName, Exact = true })).ToHaveValueAsync(AnyValue);

        UiDiagnostics.Step("copy secret value");
        await dialog.GetByRole(AriaRole.Button, new() { Name = CopyButtonName, Exact = true }).ClickAsync();
        await _shell.ExpectNotificationAsync(CopiedMessage);

        UiDiagnostics.Step("close secret value dialog");
        await dialog.GetByRole(AriaRole.Button, new() { Name = CloseButtonName, Exact = true }).ClickAsync();
        await Expect(dialog).ToBeHiddenAsync();
        s.MarkContentCleared();
    }

    public async Task DeleteAsync(string desc)
    {
        var row = Row(desc);
        await Expect(row).ToHaveCountAsync(1);
        UiDiagnostics.Step("delete secret");
        // The product renders the delete control as the row's only, icon-only button without an accessible name.
        await row.GetByRole(AriaRole.Button).ClickAsync();
        await _shell.ConfirmAsync(DeleteQuestion);
        await _shell.ExpectNotificationAsync("Secret '" + desc + "' Deleted.");
        await Expect(row).ToHaveCountAsync(0);
    }
}
