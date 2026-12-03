using Microsoft.Playwright;

namespace IdentityServer.Automation.Ui.Adapters;

/// <summary>
/// Admin Portal shell: navigation, notifications, confirmation dialogs, error alerts, access denial and log in/out.
/// Role and text locators only; waits rely on Playwright auto-waiting and Expect.
/// </summary>
public sealed class AdminShell(IPage p)
{
    public const string Applications = "Applications";
    public const string ApiResources = "API Resources";
    public const string SystemPermissions = "System Permissions";
    public const string ConfirmButton = "Confirm";
    public const string CancelButton = "Cancel";
    public const string AccessDeniedText = "Access denied";

    private readonly IPage _page = p ?? throw new ArgumentNullException(nameof(p));

    public IPage Page => _page;

    public ILocator NavLink(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return _page.GetByRole(AriaRole.Link, new() { Name = name, Exact = true });
    }

    public async Task ExpectNotificationAsync(string text)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        await Assertions.Expect(_page.GetByText(text, new() { Exact = true })).ToBeVisibleAsync();
    }

    public ILocator Dialog(string text)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        return _page.GetByRole(AriaRole.Dialog).Filter(new() { HasText = text });
    }

    public Task ConfirmAsync(string dialogText, string button = ConfirmButton) => AnswerDialogAsync(dialogText, button);

    public Task CancelAsync(string dialogText) => AnswerDialogAsync(dialogText, CancelButton);

    public ILocator ErrorAlert => _page.GetByRole(AriaRole.Alert);

    public ILocator AccessDenied => _page.GetByText(AccessDeniedText);

    public ILocator LoginButton => _page.GetByRole(AriaRole.Button, new() { Name = "Log in", Exact = true });

    public ILocator HeadingH3 => _page.GetByRole(AriaRole.Heading, new() { Level = 3 });

    public async Task LogOutAsync()
    {
        await _page.GetByRole(AriaRole.Button, new() { Name = "Log out", Exact = true }).ClickAsync();
    }

    private async Task AnswerDialogAsync(string dialogText, string button)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(button);
        var dialog = Dialog(dialogText);
        await dialog.GetByRole(AriaRole.Button, new() { Name = button, Exact = true }).ClickAsync();
        await Assertions.Expect(dialog).ToBeHiddenAsync();
    }
}
