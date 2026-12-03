using System.Globalization;
using IdentityServer.Automation.Shared;
using IdentityServer.Automation.Ui.Adapters;
using IdentityServer.Automation.Ui.Infrastructure;
using Microsoft.Playwright;
using NUnit.Framework;
using static Microsoft.Playwright.Assertions;

namespace IdentityServer.Automation.Ui.Journeys.Journey;

/// <summary>UI-J07: application history listing, search filter and undo (cancel keeps state, confirm reverts). Signs in as Writer.</summary>
[TestFixture]
[Category(Categories.Deployed)]
[Category(Categories.Journey)]
[Category(Categories.Mutating)]
public sealed class HistoryUndoTests : BrowserSessionFixture
{
    private const string DisplayNameField = "Display Name";

    protected override string SuiteName => Categories.Journey;

    [Test]
    public async Task History_lists_display_name_change()
    {
        var app = await CreateRenamedApplicationAsync();
        var history = await OpenHistoryAsync(app);

        await Expect(history.RowByText(DisplayNameField)).Not.ToHaveCountAsync(0);
        var renameRow = RenameRow(history, app);
        await Expect(renameRow).ToHaveCountAsync(1);

        await history.SearchAsync(Namer.RunId8 + "-nomatch");
        await Expect(history.NoMatch).ToBeVisibleAsync();
        await Expect(renameRow).ToHaveCountAsync(0);

        await history.Grid.ResetAllFiltersAsync();
        await Expect(history.NoMatch).ToBeHiddenAsync();
        await Expect(renameRow).ToHaveCountAsync(1);
        await Expect(history.Search).ToHaveValueAsync(string.Empty);
    }

    [Test]
    public async Task Undo_cancel_keeps_state_and_confirm_reverts()
    {
        var app = await CreateRenamedApplicationAsync();
        var history = await OpenHistoryAsync(app);
        var renameRow = RenameRow(history, app);
        await Expect(renameRow).ToHaveCountAsync(1);
        var undoSuccess = Page.GetByText(HistoryTimeline.UndoSuccessText, new() { Exact = true });

        await history.OpenUndoAsync(renameRow);
        await Expect(history.UndoDialog).ToContainTextAsync(app.Renamed);
        await Expect(history.UndoDialog).ToContainTextAsync(app.Original);
        await history.CancelUndoAsync();
        await Expect(undoSuccess).ToHaveCountAsync(0);
        await Expect(history.UndoButton(renameRow)).ToBeVisibleAsync();

        await history.OpenUndoAsync(renameRow);
        await history.ConfirmUndoAsync();

        await GotoAdminAsync(EditRoute(app.Id));
        var editor = new ApplicationEditor(Page);
        await Expect(editor.Heading(app.Original)).ToBeVisibleAsync();
    }

    private Task<int> Bind(Func<IPage, Task> trigger) =>
        AssertWriteEnvironmentBindingAsync(Page, EnvironmentPicker.ApiPath, trigger, EnvironmentPicker.Rows);

    private async Task<RenamedApplication> CreateRenamedApplicationAsync()
    {
        var envDisplay = Settings.Require(EnvDisplayNameSymbol);
        await SignInAsync(EntraCredentials.WriterRole);
        var clientId = Namer.Next("app");
        var original = "UI history " + clientId;
        var renamed = "UI history renamed " + clientId;

        await GotoAdminAsync("/applications");
        var applications = new ApplicationsPage(Page);
        await applications.CreateLink.ClickAsync();
        var id = await applications.CreateAsync(clientId, original, envDisplay, Bind);
        RegisterCleanup(EditRoute(id), async (page, _) =>
        {
            await GotoAdminAsync(EditRoute(id), page);
            await new ApplicationEditor(page).DeleteAsync(clientId);
        });

        var editor = new ApplicationEditor(Page);
        await Expect(editor.Heading(original)).ToBeVisibleAsync();
        await editor.EditDisplayNameAsync(renamed);
        await Expect(editor.Heading(renamed)).ToBeVisibleAsync();
        return new RenamedApplication(id, clientId, original, renamed);
    }

    private async Task<HistoryTimeline> OpenHistoryAsync(RenamedApplication app)
    {
        await GotoAdminAsync("/applications/" + app.Id.ToString(CultureInfo.InvariantCulture) + "/history");
        var history = new HistoryTimeline(Page);
        await history.WaitReadyAsync(app.ClientId);
        return history;
    }

    // The create row can show only the original display name; the rename row alone carries the new one.
    private static ILocator RenameRow(HistoryTimeline history, RenamedApplication app) =>
        history.RowByText(DisplayNameField).Filter(new LocatorFilterOptions { HasText = app.Renamed });

    private static string EditRoute(int id) => "/applications/edit/" + id.ToString(CultureInfo.InvariantCulture);

    private sealed record RenamedApplication(int Id, string ClientId, string Original, string Renamed);
}
