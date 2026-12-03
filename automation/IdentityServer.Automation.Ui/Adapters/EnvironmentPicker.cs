using System.Text.Json;
using IdentityServer.Automation.Ui.Infrastructure;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace IdentityServer.Automation.Ui.Adapters;

/// <summary>
/// Adapter for the Telerik system-permission environment picker. Binding is proven by the fixture waiter, which accepts only
/// the filtered datasource read carrying the whole display name; unfiltered preload and open reads never satisfy it.
/// </summary>
public sealed class EnvironmentPicker(IPage p)
{
    public const string ApiPath = "/api/systempermissionenvironment/datasource";
    public const string InvalidDisplayCode = "PREREQ_INVALID:" + BrowserSessionFixture.EnvDisplayNameSymbol;
    private const string ComboboxName = "System Permission";
    private const string FilterPlaceholder = "Search a system permission...";

    // Substring match: the label carries a required ' *' marker. Strict mode fails closed on more than one match.
    public ILocator Combobox => p.GetByRole(AriaRole.Combobox, new() { Name = ComboboxName });

    public ILocator Filter => p.GetByPlaceholder(FilterPlaceholder, new() { Exact = true });

    public ILocator Option(string display) => p.GetByRole(AriaRole.Option, new() { Name = display, Exact = true });

    /// <summary>Projects currentPageData rows of SystemPermissionEnvironmentDtoRead into (Id, DisplayName).</summary>
    public static IEnumerable<(int Id, string Display)> Rows(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("currentPageData", out var data)
            || data.ValueKind != JsonValueKind.Array)
        {
            return UiFailures.Fail<List<(int Id, string Display)>>(InvalidDisplayCode);
        }

        var rows = new List<(int Id, string Display)>(data.GetArrayLength());
        foreach (var row in data.EnumerateArray())
        {
            rows.Add(ReadRow(row));
        }

        return rows;
    }

    public async Task OpenAsync()
    {
        await Combobox.ClickAsync();
        await Expect(Filter).ToBeVisibleAsync();
    }

    /// <summary>One fill with the whole display, so the debounced filtered read carries it exactly.</summary>
    public async Task FilterAsync(string display)
    {
        ArgumentException.ThrowIfNullOrEmpty(display);
        await Filter.FillAsync(display);
    }

    public async Task ChooseAsync(string display)
    {
        ArgumentException.ThrowIfNullOrEmpty(display);
        await Option(display).ClickAsync();
        await Expect(Combobox).ToContainTextAsync(display);
    }

    /// <summary>
    /// Opens the picker, runs the filter inside the journey's binding wrapper (which registers the waiter before the trigger)
    /// and chooses the option. Returns the id verified by the binding.
    /// </summary>
    public async Task<int> SelectAsync(string display, Func<Func<IPage, Task>, Task<int>> bind)
    {
        ArgumentException.ThrowIfNullOrEmpty(display);
        ArgumentNullException.ThrowIfNull(bind);
        await OpenAsync();
        var id = await bind(_ => FilterAsync(display));
        await ChooseAsync(display);
        return id;
    }

    private static (int Id, string Display) ReadRow(JsonElement row)
    {
        if (row.ValueKind == JsonValueKind.Object
            && row.TryGetProperty("id", out var id)
            && id.ValueKind == JsonValueKind.Number
            && id.TryGetInt32(out var value)
            && row.TryGetProperty("systemPermissionName", out var name)
            && name.ValueKind == JsonValueKind.String
            && row.TryGetProperty("environment", out var environment)
            && environment.ValueKind == JsonValueKind.String)
        {
            return (value, name.GetString() + " (" + environment.GetString() + ")");
        }

        return UiFailures.Fail<(int Id, string Display)>(InvalidDisplayCode);
    }
}
