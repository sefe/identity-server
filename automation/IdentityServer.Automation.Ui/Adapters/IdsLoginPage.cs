using Microsoft.Playwright;

namespace IdentityServer.Automation.Ui.Adapters;

/// <summary>
/// Read-only adapter for the IdentityServer account pages (UI-J02). It exposes navigation and locators only:
/// it never clicks an external provider link and never types credentials.
/// </summary>
public sealed class IdsLoginPage(IPage p, Uri idsBase)
{
    public const string LoginPath = "Account/Login";
    public const string LogoutPath = "Account/Logout";
    public const string ChooseLoginText = "Choose how to login";
    public const string LoggedOutMessage = "You are now logged out";
    public const string YesButtonName = "Yes";

    private readonly IPage _page = p ?? throw new ArgumentNullException(nameof(p));
    private readonly Uri _base = NormalizeBase(idsBase);

    public IPage Page => _page;

    public Uri LoginUri => new(_base, LoginPath);

    public Uri LogoutUri => new(_base, LogoutPath);

    public ILocator ChooseText => _page.GetByText(ChooseLoginText, new() { Exact = true });

    public ILocator LoggedOutText => _page.GetByText(LoggedOutMessage, new() { Exact = true });

    public ILocator YesButton => _page.GetByRole(AriaRole.Button, new() { Name = YesButtonName, Exact = true });

    public Task<IResponse?> GotoLoginAsync() => _page.GotoAsync(LoginUri.AbsoluteUri);

    public Task<IResponse?> GotoLogoutAsync() => _page.GotoAsync(LogoutUri.AbsoluteUri);

    public ILocator Heading(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return _page.GetByRole(AriaRole.Heading, new() { Name = name, Exact = true });
    }

    public ILocator ProviderLink(string displayName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(displayName);
        return _page.GetByRole(AriaRole.Link, new() { Name = displayName, Exact = true });
    }

    private static Uri NormalizeBase(Uri idsBase)
    {
        ArgumentNullException.ThrowIfNull(idsBase);
        if (!idsBase.IsAbsoluteUri)
        {
            throw new ArgumentException("IDS base URL must be absolute", nameof(idsBase));
        }

        var text = idsBase.GetLeftPart(UriPartial.Path);
        return text.EndsWith('/') ? new Uri(text) : new Uri(text + "/");
    }
}
