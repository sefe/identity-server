using System.Text.RegularExpressions;
using Microsoft.Playwright;

namespace IdentityServer.Automation.Ui.Adapters;

/// <summary>
/// Role-mapping import wizard (/applications/edit/{id}/import/roles) and the Export Role Mappings dialog.
/// Files are supplied through the browser file chooser; no CSS file-input locators are used.
/// </summary>
public sealed class RoleImportWizard(IPage p)
{
    public const string HeadingPrefix = "Import Role Mappings for Application";
    public const string SelectFilesButtonName = "Select files...";
    public const string SelectedFileMetadataText = "Selected File Metadata";
    public const string RolesInFileTotalText = "Roles in File, Total";
    public const string PlannedChangesReviewText = "Planned changes review";
    public const string ImportCompletedText = "Import completed successfully!";
    public const string InvalidFileText = "The provided file was not recognized as a valid role mappings data.";
    public const string AddMergeStrategy = "Add (Merge)";
    public const string ExportDialogTitle = "Export Role Mappings";
    public const string ExportButtonName = "Export";
    public const string SecurityGroupType = "Security Group";
    public const string UserObjectIdType = "User Object Id";
    public const string NoTypeMessageText = "Please select at least one role mapping type to export";

    private static readonly Regex HeadingPattern = new("^" + Regex.Escape(HeadingPrefix), RegexOptions.CultureInvariant);

    private readonly IPage _page = p ?? throw new ArgumentNullException(nameof(p));
    private readonly AdminShell _shell = new(p);

    public IPage Page => _page;

    public ILocator Heading => _page.GetByRole(AriaRole.Heading, new() { Level = 3, NameRegex = HeadingPattern });

    public async Task SelectFileAsync(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var fullPath = Path.GetFullPath(path);
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException("Role import file not found.", fullPath);
        }

        var chooser = await _page.RunAndWaitForFileChooserAsync(
            () => Button(SelectFilesButtonName).ClickAsync());
        await chooser.SetFilesAsync(fullPath);
    }

    public ILocator ValidateButton => Button("Validate");
    public ILocator ProceedButton => Button("Proceed");
    public ILocator ImportButton => Button("Import");
    public ILocator CompleteImportButton => Button("Complete Import");
    public ILocator ResetSelectedFileButton => Button("Reset Selected File");

    public ILocator SelectedFileMetadata => Text(SelectedFileMetadataText);
    public ILocator RolesInFileTotal => Text(RolesInFileTotalText);
    public ILocator PlannedChangesReview => Text(PlannedChangesReviewText);
    public ILocator ImportCompleted => Text(ImportCompletedText);
    public ILocator InvalidFile => Text(InvalidFileText);

    public ILocator Strategy => _page.GetByRole(AriaRole.Radio, new() { Name = AddMergeStrategy, Exact = true });

    public ILocator ExportButton => Button(ExportButtonName);

    public ILocator ExportDialog => _shell.Dialog(ExportDialogTitle);

    public ILocator SecurityGroupCheckbox => DialogCheckbox(SecurityGroupType);
    public ILocator UserObjectIdCheckbox => DialogCheckbox(UserObjectIdType);

    public ILocator NoTypeMessage => ExportDialog.GetByText(NoTypeMessageText, new() { Exact = true });

    public async Task OpenExportDialogAsync()
    {
        await ExportButton.ClickAsync();
        await Assertions.Expect(ExportDialog).ToBeVisibleAsync();
    }

    public async Task ClickDialogExportAsync()
    {
        await DialogExportButton.ClickAsync();
    }

    // The validation summary and the field message render the same text; asserting the first occurrence is intentional.
    public async Task ExpectNoTypeMessageAsync()
    {
        await Assertions.Expect(NoTypeMessage.First).ToBeVisibleAsync();
    }

    public async Task<IDownload> ExportAsync()
    {
        var download = await _page.RunAndWaitForDownloadAsync(() => DialogExportButton.ClickAsync());
        await Assertions.Expect(ExportDialog).ToBeHiddenAsync();
        return download;
    }

    private ILocator DialogExportButton =>
        ExportDialog.GetByRole(AriaRole.Button, new() { Name = ExportButtonName, Exact = true });

    private ILocator DialogCheckbox(string name) =>
        ExportDialog.GetByRole(AriaRole.Checkbox, new() { Name = name, Exact = true });

    private ILocator Button(string name) =>
        _page.GetByRole(AriaRole.Button, new() { Name = name, Exact = true });

    private ILocator Text(string text) => _page.GetByText(text, new() { Exact = true });
}
