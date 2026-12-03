using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.Playwright;
using NUnit.Framework;

namespace IdentityServer.Automation.Shared;

/// <summary>
/// One Admin Portal test account. Values are read only through the declared-symbol-checked Require accessor
/// (ADMIN_READER_*, ADMIN_WRITER_* and ADMIN_ADMIN_* USERNAME/PASSWORD) and are registered for redaction as soon as
/// they are read. ToString returns the role only.
/// </summary>
public sealed record EntraCredentials(string Role, string Username, string Password)
{
    public const string ReaderRole = "Reader";
    public const string WriterRole = "Writer";
    public const string AdminRole = "Admin";

    private static readonly string[] KnownRoles = { ReaderRole, WriterRole, AdminRole };

    public static EntraCredentials FromSettings(AutomationSettings s, string role)
    {
        ArgumentNullException.ThrowIfNull(s);
        var requested = role?.Trim();
        var canonical = KnownRoles.FirstOrDefault(r => string.Equals(r, requested, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException($"unknown role: {requested}", nameof(role));
        var symbolRole = canonical.ToUpperInvariant();
        var username = s.Require($"ADMIN_{symbolRole}_USERNAME");
        SecretRegistry.Register(username);
        var password = s.Require($"ADMIN_{symbolRole}_PASSWORD");
        SecretRegistry.Register(password);
        return new EntraCredentials(canonical, username, password);
    }

    public override string ToString() => Role;
}

/// <summary>A sign-in failure reported by code only. The message never carries values, URLs or page text.</summary>
public sealed class EntraLoginFailedException : Exception
{
    public const string MfaOrConsentRequired = "ENTRA_MFA_OR_CONSENT_REQUIRED";
    public const string CredentialsRejectedPrefix = "ENTRA_CREDENTIALS_REJECTED";
    public const string TimedOut = "ENTRA_TIMEOUT";
    public const string ProviderDisplayNameMissing = "PREREQ_MISSING:IDS_EXTERNAL_PROVIDER_DISPLAY_NAME";

    public EntraLoginFailedException(string code)
        : base(code) => Code = code;

    public string Code { get; }

    public static string CredentialsRejected(string role) =>
        CredentialsRejectedPrefix + ":" + (role ?? string.Empty).ToUpperInvariant();
}

/// <summary>
/// Completes an interactive sign-in: the IdentityServer login page (the External Account heading and the configured
/// provider link), then the Microsoft Entra ID screens (username, Next, password, Sign in, 'Stay signed in?' No and
/// 'Pick an account').
/// MFA exemption: the test accounts must be excluded from MFA and consent prompts by Conditional Access. A prompt is
/// reported as ENTRA_MFA_OR_CONSENT_REQUIRED. It is a failure, never a skip outcome.
/// Waits use page events and locators only, each bounded to one second, inside an overall Stopwatch deadline of
/// LoginTimeoutSeconds that ends in ENTRA_TIMEOUT. There are no fixed sleeps.
/// Credentials are typed only on login.microsoftonline.com. Nothing is captured or logged once the password has been
/// typed, and no screenshot is taken once any credential has been typed. Locators are role, label and text based only.
/// </summary>
public static class EntraLoginAdapter
{
    public const string EntraHost = "login.microsoftonline.com";
    public const string ProviderDisplayNameSymbol = "IDS_EXTERNAL_PROVIDER_DISPLAY_NAME";
    public const string ExternalAccountHeading = "External Account";
    public const string IdsLoginPath = "/Account/Login";

    private const float PollWindowMs = 1000;
    private const float ScreenshotTimeoutMs = 5000;
    private const RegexOptions MatchOptions = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private static readonly TimeSpan RepeatAfter = TimeSpan.FromSeconds(5);
    private static readonly Regex UsernameName = new("email|phone|skype", MatchOptions);
    private static readonly Regex PasswordLabel = new("^(Enter (the )?)?password", MatchOptions);
    private static readonly Regex AnotherAccountName = new("Use another account", MatchOptions);
    private static readonly Regex RejectedText = new(
        "account or password is incorrect|password is incorrect|couldn.t find an account|username may be incorrect|account doesn.t exist|account has been locked|sign-in was blocked",
        MatchOptions);
    private static readonly Regex MfaOrConsentText = new(
        "Approve sign.in request|Verify your identity|Enter code|More information required|Let.s keep your account secure|Help us protect your account|Permissions requested|Need admin approval|Approval required",
        MatchOptions);

    private enum LoginStage
    {
        None,
        IdsLogin,
        MfaOrConsent,
        Rejected,
        StaySignedIn,
        PickAccount,
        Password,
        Username,
    }

    /// <summary>
    /// Drives the login until isDone accepts the current URL or the deadline passes. Each iteration either acts once on
    /// the detected screen or waits up to one second, on the URL when an action is pending or on the combined control
    /// locator otherwise. Timeouts from those waits are caught and the state is evaluated again.
    /// </summary>
    public static async Task CompleteAsync(
        IPage page,
        EntraCredentials creds,
        AutomationSettings s,
        Func<Uri, bool> isDone,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(page);
        ArgumentNullException.ThrowIfNull(creds);
        ArgumentNullException.ThrowIfNull(s);
        ArgumentNullException.ThrowIfNull(isDone);

        var controls = new LoginControls(page);
        var state = new LoginState();
        var deadline = TimeSpan.FromSeconds(Math.Max(1, s.Automation.LoginTimeoutSeconds));
        var actionTimeout = (float)Math.Max(1000, s.Automation.BrowserExpectTimeoutMs);
        var clock = Stopwatch.StartNew();

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var current = CurrentUri(page);
            if (current is not null && isDone(current))
            {
                return;
            }

            if (page.IsClosed)
            {
                throw new InvalidOperationException("login page closed before sign-in completed");
            }

            if (clock.Elapsed >= deadline)
            {
                throw await FailAsync(page, s, state, EntraLoginFailedException.TimedOut);
            }

            var stage = await DetectStageAsync(controls, current, s);
            if (stage == LoginStage.MfaOrConsent)
            {
                throw await FailAsync(page, s, state, EntraLoginFailedException.MfaOrConsentRequired);
            }

            if (stage == LoginStage.Rejected)
            {
                throw await FailAsync(page, s, state, EntraLoginFailedException.CredentialsRejected(creds.Role));
            }

            var pending = stage != LoginStage.None
                && stage == state.LastStage
                && clock.Elapsed - state.LastActionAt < RepeatAfter;
            if (stage != LoginStage.None && !pending)
            {
                state.LastStage = stage;
                state.LastActionAt = clock.Elapsed;
                await ActAsync(page, controls, stage, creds, s, state, actionTimeout);
                continue;
            }

            var useCombined = !pending && current is not null && (IsEntraHost(current) || IsIdsLogin(current, s));
            await WaitAsync(page, controls.Combined, useCombined, isDone);
        }
    }

    private static async Task<LoginStage> DetectStageAsync(LoginControls c, Uri? current, AutomationSettings s)
    {
        if (current is null)
        {
            return LoginStage.None;
        }

        if (IsIdsLogin(current, s))
        {
            return await AnyVisibleAsync(c.ExternalHeading) ? LoginStage.IdsLogin : LoginStage.None;
        }

        if (!IsEntraHost(current))
        {
            return LoginStage.None;
        }

        if (await AnyVisibleAsync(c.MfaOrConsent))
        {
            return LoginStage.MfaOrConsent;
        }

        if (await AnyVisibleAsync(c.ErrorText))
        {
            return LoginStage.Rejected;
        }

        if (await AnyVisibleAsync(c.StaySignedIn))
        {
            return LoginStage.StaySignedIn;
        }

        if (await AnyVisibleAsync(c.PickAccountHeading) || await AnyVisibleAsync(c.AccountTile))
        {
            return LoginStage.PickAccount;
        }

        if (await AnyVisibleAsync(c.Password))
        {
            return LoginStage.Password;
        }

        return await AnyVisibleAsync(c.Username) ? LoginStage.Username : LoginStage.None;
    }

    private static async Task ActAsync(
        IPage page,
        LoginControls c,
        LoginStage stage,
        EntraCredentials creds,
        AutomationSettings s,
        LoginState state,
        float actionTimeout)
    {
        try
        {
            switch (stage)
            {
                case LoginStage.IdsLogin:
                {
                    var display = s.Optional(ProviderDisplayNameSymbol);
                    if (display is null)
                    {
                        throw await FailAsync(page, s, state, EntraLoginFailedException.ProviderDisplayNameMissing);
                    }

                    await c.ProviderLink(display).ClickAsync(new() { Timeout = actionTimeout });
                    break;
                }

                case LoginStage.StaySignedIn:
                    await c.No.ClickAsync(new() { Timeout = actionTimeout });
                    break;

                case LoginStage.PickAccount:
                    await c.AccountTile.ClickAsync(new() { Timeout = actionTimeout });
                    break;

                case LoginStage.Password:
                {
                    if (!IsEntraHost(CurrentUri(page)))
                    {
                        return;
                    }

                    state.CredentialTyped = true;
                    state.PasswordTyped = true;
                    await c.Password.FillAsync(creds.Password, new() { Timeout = actionTimeout });
                    await c.SignIn.ClickAsync(new() { Timeout = actionTimeout });
                    break;
                }

                case LoginStage.Username:
                {
                    if (!IsEntraHost(CurrentUri(page)))
                    {
                        return;
                    }

                    state.CredentialTyped = true;
                    await c.Username.FillAsync(creds.Username, new() { Timeout = actionTimeout });
                    await c.Next.ClickAsync(new() { Timeout = actionTimeout });
                    break;
                }
            }
        }
        catch (Microsoft.Playwright.TimeoutException)
        {
        }
    }

    private static async Task WaitAsync(IPage page, ILocator combined, bool useCombined, Func<Uri, bool> isDone)
    {
        try
        {
            if (useCombined)
            {
                await combined.WaitForAsync(new() { State = WaitForSelectorState.Visible, Timeout = PollWindowMs });
            }
            else
            {
                await page.WaitForURLAsync(
                    url => Matches(url, isDone),
                    new() { Timeout = PollWindowMs, WaitUntil = WaitUntilState.Commit });
            }
        }
        catch (Microsoft.Playwright.TimeoutException)
        {
        }
        catch (PlaywrightException) when (!page.IsClosed)
        {
        }
    }

    private static async Task<EntraLoginFailedException> FailAsync(IPage page, AutomationSettings s, LoginState state, string code)
    {
        if (!state.PasswordTyped)
        {
            try
            {
                var sink = DiagnosticsSink.ForCurrentTest(s);
                sink.WriteFile("entra-login-failure.txt", code + "\n" + Redactor.RedactUrl(page.Url) + "\n");
                if (!state.CredentialTyped && !page.IsClosed)
                {
                    var png = await page.ScreenshotAsync(new() { FullPage = false, Timeout = ScreenshotTimeoutMs });
                    sink.WriteBytes("entra-login-failure.png", png);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                TestContext.Progress.WriteLine($"entra login diagnostics failed: {ex.GetType().Name}");
            }
        }

        return new EntraLoginFailedException(code);
    }

    private static async Task<bool> AnyVisibleAsync(ILocator locator)
    {
        try
        {
            foreach (var item in await locator.AllAsync())
            {
                if (await item.IsVisibleAsync())
                {
                    return true;
                }
            }
        }
        catch (PlaywrightException)
        {
        }

        return false;
    }

    private static bool Matches(string url, Func<Uri, bool> isDone) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && isDone(uri);

    private static Uri? CurrentUri(IPage page) =>
        Uri.TryCreate(page.Url, UriKind.Absolute, out var uri) ? uri : null;

    private static bool IsEntraHost(Uri? uri) =>
        uri is not null
        && uri.Scheme == Uri.UriSchemeHttps
        && string.Equals(uri.Host, EntraHost, StringComparison.OrdinalIgnoreCase);

    private static bool IsIdsLogin(Uri uri, AutomationSettings s)
    {
        var ids = s.IdsBaseUrl;
        return string.Equals(uri.Host, ids.Host, StringComparison.OrdinalIgnoreCase)
            && uri.Port == ids.Port
            && uri.AbsolutePath.StartsWith(IdsLoginPath, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class LoginState
    {
        public LoginStage LastStage { get; set; } = LoginStage.None;

        public TimeSpan LastActionAt { get; set; }

        public bool CredentialTyped { get; set; }

        public bool PasswordTyped { get; set; }
    }

    private sealed class LoginControls
    {
        private readonly IPage _page;

        public LoginControls(IPage page)
        {
            _page = page;
            ExternalHeading = page.GetByRole(AriaRole.Heading, new() { Name = ExternalAccountHeading, Exact = true });
            Username = page.GetByRole(AriaRole.Textbox, new() { NameRegex = UsernameName });
            Next = page.GetByRole(AriaRole.Button, new() { Name = "Next", Exact = true });
            Password = page.GetByLabel(PasswordLabel);
            SignIn = page.GetByRole(AriaRole.Button, new() { Name = "Sign in", Exact = true });
            StaySignedIn = page.GetByRole(AriaRole.Heading, new() { Name = "Stay signed in?", Exact = true });
            No = page.GetByRole(AriaRole.Button, new() { Name = "No", Exact = true });
            PickAccountHeading = page.GetByRole(AriaRole.Heading, new() { Name = "Pick an account", Exact = true });
            AccountTile = page.GetByRole(AriaRole.Button, new() { NameRegex = AnotherAccountName });
            ErrorText = page.GetByText(RejectedText);
            MfaOrConsent = page.GetByText(MfaOrConsentText);
            Combined = ExternalHeading
                .Or(Username)
                .Or(Password)
                .Or(StaySignedIn)
                .Or(PickAccountHeading)
                .Or(AccountTile)
                .Or(ErrorText)
                .Or(MfaOrConsent);
        }

        public ILocator ExternalHeading { get; }

        public ILocator Username { get; }

        public ILocator Next { get; }

        public ILocator Password { get; }

        public ILocator SignIn { get; }

        public ILocator StaySignedIn { get; }

        public ILocator No { get; }

        public ILocator PickAccountHeading { get; }

        public ILocator AccountTile { get; }

        public ILocator ErrorText { get; }

        public ILocator MfaOrConsent { get; }

        public ILocator Combined { get; }

        public ILocator ProviderLink(string display) =>
            _page.GetByRole(AriaRole.Link, new() { Name = display, Exact = true });
    }
}
