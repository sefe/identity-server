using Microsoft.Playwright;

namespace IdentityServer.Automation.Ui.Adapters;

/// <summary>Telerik grid adapter using role-based rows, headers, toolbar buttons and search.</summary>
public sealed class GridComponent
{
    public const string ResetAllFiltersName = "Reset all filters";
    public const string ResetGridName = "Reset grid";

    private readonly IPage _page;

    public GridComponent(IPage page)
    {
        _page = page ?? throw new ArgumentNullException(nameof(page));
    }

    public ILocator Root => _page.GetByRole(AriaRole.Grid).First;

    /// <summary>Rows that contain at least one gridcell, so header rows are excluded.</summary>
    public ILocator DataRows => Root.GetByRole(AriaRole.Row).Filter(new LocatorFilterOptions { Has = _page.GetByRole(AriaRole.Gridcell) });

    public ILocator ResetAllFiltersButton => _page.GetByRole(AriaRole.Button, new() { Name = ResetAllFiltersName, Exact = true });

    public ILocator ResetGridButton => _page.GetByRole(AriaRole.Button, new() { Name = ResetGridName, Exact = true });

    public ILocator Header(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return Root.GetByRole(AriaRole.Columnheader, new() { Name = name, Exact = true });
    }

    public ILocator Search(string placeholder)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(placeholder);
        return _page.GetByPlaceholder(placeholder, new() { Exact = true });
    }

    public ILocator EmptyText(string text)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        return Root.GetByText(text, new() { Exact = true });
    }

    public ILocator RowByText(string text)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        return DataRows.Filter(new LocatorFilterOptions { HasText = text });
    }

    public async Task WaitReadyAsync(string header)
    {
        await Assertions.Expect(Header(header)).ToBeVisibleAsync();
    }

    public async Task SearchAsync(string placeholder, string term)
    {
        ArgumentNullException.ThrowIfNull(term);
        var box = Search(placeholder);
        await box.FillAsync(term);
        await box.PressAsync("Enter");
    }

    public Task ResetAllFiltersAsync() => ResetAllFiltersButton.ClickAsync();

    public Task ResetGridAsync() => ResetGridButton.ClickAsync();
}
