using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace IdentityServer.Automation.Ui.Adapters;

/// <summary>API Resources list, create, editor, clone and delete adapter. The environment is chosen through EnvironmentPicker.</summary>
public sealed class ApiResourcesPage(IPage p)
{
    public const string CreateLinkName = "Create New API Resource";
    public const string DeleteConfirmText = "Are you sure you want to delete this api resource?";

    private static readonly Regex EditUrl = new(@"/apiresources/edit/(\d+)$", RegexOptions.CultureInvariant);
    private static readonly Regex CloneTitle = new("^Cloning API Resource", RegexOptions.CultureInvariant);

    private readonly IPage _page = p ?? throw new ArgumentNullException(nameof(p));

    public AdminShell Shell => new(_page);

    public GridComponent Grid => new(_page);

    public EnvironmentPicker Picker => new(_page);

    public ILocator CreateLink => _page.GetByRole(AriaRole.Link, new() { Name = CreateLinkName, Exact = true });

    // Substring match: RequiredFieldLabel appends a required marker to these labels.
    public ILocator IdentifierField => _page.GetByLabel("Identifier");

    public ILocator DisplayNameField => _page.GetByLabel("Display Name");

    public ILocator DescriptionField => _page.GetByLabel("Description", new() { Exact = true });

    public ILocator CreateButton => _page.GetByRole(AriaRole.Button, new() { Name = "Create", Exact = true });

    public ILocator CloneButton => _page.GetByRole(AriaRole.Button, new() { Name = "Clone", Exact = true });

    public ILocator DeleteButton => _page.GetByRole(AriaRole.Button, new() { Name = "Delete", Exact = true });

    // The clone title is rendered as span.h3 without a heading role.
    public ILocator CloneHeading => _page.GetByText(CloneTitle);

    public ILocator Heading(string display)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(display);
        return _page.GetByRole(AriaRole.Heading, new() { Name = $"API Resource '{display}'", Exact = true, Level = 3 });
    }

    public async Task FillAsync(string id, string display, string? desc = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentException.ThrowIfNullOrWhiteSpace(display);
        await IdentifierField.FillAsync(id);
        await DisplayNameField.FillAsync(display);
        if (desc is not null)
        {
            await DescriptionField.FillAsync(desc);
        }
    }

    public Task<int> SelectPermissionAsync(string envDisplay, Func<Func<IPage, Task>, Task<int>> bind) =>
        Picker.SelectAsync(envDisplay, bind);

    public async Task<int> CreateAsync(string id, string display, string envDisplay, Func<Func<IPage, Task>, Task<int>> bind, string? desc = null)
    {
        await FillAsync(id, display, desc);
        await SelectPermissionAsync(envDisplay, bind);
        await CreateButton.ClickAsync();
        await Shell.ExpectNotificationAsync($"API Resource '{id}' created.");
        return await ExpectEditUrlAsync();
    }

    public async Task<int> CloneAsync(string newId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(newId);
        await CloneButton.ClickAsync();
        await Expect(CloneHeading).ToBeVisibleAsync();
        // The clone form prefills the source identifier asynchronously; filling earlier would be overwritten.
        await Expect(IdentifierField).Not.ToHaveValueAsync(string.Empty);
        await IdentifierField.FillAsync(newId);
        await CreateButton.ClickAsync();
        await Shell.ExpectNotificationAsync($"New API Resource '{newId}' created.");
        return await ExpectEditUrlAsync();
    }

    public async Task DeleteAsync(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        await DeleteButton.ClickAsync();
        await Shell.ConfirmAsync(DeleteConfirmText);
        await Shell.ExpectNotificationAsync($"Api Resource '{id}' deleted.");
    }

    private async Task<int> ExpectEditUrlAsync()
    {
        await Expect(_page).ToHaveURLAsync(EditUrl);
        var match = EditUrl.Match(_page.Url);
        if (!match.Success)
        {
            throw new InvalidOperationException("The API resource editor URL did not contain a numeric id.");
        }

        return int.Parse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture);
    }
}
