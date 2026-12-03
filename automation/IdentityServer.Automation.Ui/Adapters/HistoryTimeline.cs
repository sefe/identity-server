using Microsoft.Playwright;

namespace IdentityServer.Automation.Ui.Adapters;

/// <summary>History page and undo adapter: heading, history grid, search, empty state and the undo confirmation dialog.</summary>
public sealed class HistoryTimeline(IPage p)
{
    public const string SearchPlaceholder = "Search all fields...";
    public const string NoMatchText = "No history entries match the current filters.";
    public const string UndoButtonName = "Undo this change";
    public const string UndoDialogTitle = "Undo this change?";
    public const string UndoDialogPreviewText = "The following change will be applied:";
    public const string ConfirmUndoName = "Confirm Undo";
    public const string CancelName = "Cancel";
    public const string UndoSuccessText = "Change undone successfully.";

    public static readonly IReadOnlyList<string> ColumnHeaders = ["Date/Time", "Event", "Entity", "Changed By", "Changes"];

    private readonly IPage _page = p ?? throw new ArgumentNullException(nameof(p));

    public GridComponent Grid { get; } = new GridComponent(p);

    public AdminShell Shell { get; } = new AdminShell(p);

    public ILocator Heading(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return _page.GetByRole(AriaRole.Heading, new() { Level = 3, Name = $"History for '{name}'", Exact = true });
    }

    public ILocator Search => Grid.Search(SearchPlaceholder);

    public ILocator NoMatch => Grid.EmptyText(NoMatchText);

    public ILocator Rows => Grid.DataRows;

    public ILocator RowByText(string text) => Grid.RowByText(text);

    public ILocator UndoButton(ILocator row)
    {
        ArgumentNullException.ThrowIfNull(row);
        return row.GetByRole(AriaRole.Button, new() { Name = UndoButtonName, Exact = true });
    }

    public ILocator UndoDialog => Shell.Dialog(UndoDialogTitle).Filter(new() { HasText = UndoDialogPreviewText });

    public ILocator ConfirmUndoButton => UndoDialog.GetByRole(AriaRole.Button, new() { Name = ConfirmUndoName, Exact = true });

    public ILocator CancelUndoButton => UndoDialog.GetByRole(AriaRole.Button, new() { Name = CancelName, Exact = true });

    public async Task WaitReadyAsync(string name)
    {
        await Assertions.Expect(Heading(name)).ToBeVisibleAsync();
        foreach (var header in ColumnHeaders)
        {
            await Assertions.Expect(Grid.Header(header)).ToBeVisibleAsync();
        }
    }

    public Task SearchAsync(string term) => Grid.SearchAsync(SearchPlaceholder, term);

    public async Task OpenUndoAsync(ILocator row)
    {
        await UndoButton(row).ClickAsync();
        await Assertions.Expect(UndoDialog).ToBeVisibleAsync();
    }

    public async Task ConfirmUndoAsync()
    {
        await Assertions.Expect(ConfirmUndoButton).ToBeEnabledAsync();
        await ConfirmUndoButton.ClickAsync();
        await Shell.ExpectNotificationAsync(UndoSuccessText);
        await Assertions.Expect(UndoDialog).ToBeHiddenAsync();
    }

    public async Task CancelUndoAsync()
    {
        await CancelUndoButton.ClickAsync();
        await Assertions.Expect(UndoDialog).ToBeHiddenAsync();
    }
}
