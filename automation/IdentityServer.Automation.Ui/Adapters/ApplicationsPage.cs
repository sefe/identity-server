using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Playwright;

namespace IdentityServer.Automation.Ui.Adapters;

/// <summary>Applications list and create-form adapter. The environment is chosen through EnvironmentPicker with the binding check.</summary>
public sealed class ApplicationsPage(IPage p)
{
    private static readonly Regex EditRoute = new(@"/applications/edit/(\d+)$", RegexOptions.CultureInvariant);

    private readonly IPage _page = p ?? throw new ArgumentNullException(nameof(p));

    public ILocator CreateLink => _page.GetByRole(AriaRole.Link, new() { Name = "Create New Application", Exact = true });

    public ILocator Identifier => _page.GetByLabel("Identifier");

    public ILocator DisplayName => _page.GetByLabel("Display Name");

    public ILocator Description => _page.GetByLabel("Description");

    public EnvironmentPicker Picker => new(_page);

    public ILocator CreateButton => _page.GetByRole(AriaRole.Button, new() { Name = "Create", Exact = true });

    public GridComponent Grid => new(_page);

    public ILocator ValidationMessage(string text)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        return _page.GetByText(text, new() { Exact = true });
    }

    public async Task FillAsync(string id, string display, string? desc = null)
    {
        ArgumentNullException.ThrowIfNull(id);
        ArgumentNullException.ThrowIfNull(display);
        await Identifier.FillAsync(id);
        await DisplayName.FillAsync(display);
        if (desc is not null)
        {
            await Description.FillAsync(desc);
        }
    }

    public Task<int> SelectPermissionAsync(string envDisplay, Func<Func<IPage, Task>, Task<int>> bind) =>
        Picker.SelectAsync(envDisplay, bind);

    public async Task<int> CreateAsync(string id, string display, string envDisplay, Func<Func<IPage, Task>, Task<int>> bind, string? desc = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        await FillAsync(id, display, desc);
        await SelectPermissionAsync(envDisplay, bind);
        await CreateButton.ClickAsync();
        await new AdminShell(_page).ExpectNotificationAsync($"Application '{id}' created.");
        await _page.WaitForURLAsync(EditRoute);
        var match = EditRoute.Match(_page.Url);
        if (!match.Success)
        {
            throw new InvalidOperationException("Created application URL does not match /applications/edit/{id}.");
        }

        return int.Parse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture);
    }
}
