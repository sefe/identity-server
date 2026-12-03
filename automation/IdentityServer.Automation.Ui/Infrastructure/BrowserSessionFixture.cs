using System.Text.Json;
using IdentityServer.Automation.Shared;
using Microsoft.Playwright;
using NUnit.Framework;
using NUnit.Framework.Interfaces;

namespace IdentityServer.Automation.Ui.Infrastructure;

/// <summary>
/// Base class for browser journeys. One Chromium instance per class; a fresh context, page and cleanup registry per test.
/// Cleanup drives the Admin Portal UI only. Waits rely on auto-waiting, Expect, URL, locator and response waits; there are
/// no fixed sleeps.
/// </summary>
[Category(Categories.Deployed)]
[Category(Categories.Browser)]
public abstract class BrowserSessionFixture
{
    public const string CaptureTracesSymbol = "AUTOMATION_CAPTURE_TRACES";
    public const string EnvDisplayNameSymbol = "TEST_SYSTEM_PERMISSION_ENV_DISPLAY_NAME";
    public const string EnvIdSymbol = "TEST_SYSTEM_PERMISSION_ENV_ID";
    public const string UiRoutePrefix = "ui:";
    public const string SignedOutText = "You have logged out of Identity Server.";
    private const string HomeUrlGlob = "**/home";
    private const string AuthenticationPathPrefix = "/authentication";
    private const string TraceFileName = "trace.zip";
    private const int MaxFilterDepth = 32;
    private const int MaxConsoleLines = 200;

    private readonly object _gate = new();
    private readonly List<ClassCleanupEntry> _classCleanups = new();
    private readonly List<string> _console = new();
    private IPlaywright? _playwright;
    private IBrowser? _browser;
    private IBrowserContext? _context;
    private IPage? _page;
    private CleanupRegistry? _cleanup;
    private TestDataNamer? _namer;
    private bool _tracingActive;

    /// <summary>Categories.Anonymous or Categories.Journey; equals the suites.json suite name.</summary>
    protected abstract string SuiteName { get; }

    protected AutomationSettings Settings => SuiteSetUpFixtureBase.Settings(SuiteName);

    protected IPlaywright PlaywrightSession => _playwright ?? throw Unavailable("playwright");

    protected IBrowser Browser => _browser ?? throw Unavailable("browser");

    protected IBrowserContext Context => _context ?? throw Unavailable("context");

    protected IPage Page => _page ?? throw Unavailable("page");

    protected CleanupRegistry Cleanup => _cleanup ?? throw Unavailable("cleanup");

    protected TestDataNamer Namer
    {
        get
        {
            var settings = Settings;
            if (settings.Suite is not { Mutating: true })
            {
                throw new InvalidOperationException("NAMER_UNAVAILABLE:" + SuiteName);
            }

            lock (_gate)
            {
                return _namer ??= TestDataNamer.FromSettings(settings);
            }
        }
    }

    /// <summary>
    /// True when the JSON body carries a string value equal (ordinal) to filterValue anywhere in its object and array tree.
    /// Null, empty or invalid JSON gives false. Pure; never logs.
    /// </summary>
    public static bool IsFilteredRequest(string? postData, string filterValue)
    {
        if (string.IsNullOrEmpty(postData) || string.IsNullOrEmpty(filterValue))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(postData);
            return ContainsString(document.RootElement, filterValue, 0);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    [OneTimeSetUp]
    public async Task LaunchBrowserAsync()
    {
        var settings = Settings;
        _playwright = await Microsoft.Playwright.Playwright.CreateAsync();
        _browser = await _playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions { Headless = settings.Automation.Browser.Headless });
    }

    [SetUp]
    public async Task OpenBrowserContextAsync()
    {
        var settings = Settings;
        lock (_gate)
        {
            _console.Clear();
        }

        _tracingActive = false;
        _cleanup = new CleanupRegistry(settings);
        _context = await Browser.NewContextAsync(ContextOptions(settings));
        ApplyTimeouts(_context, settings);
        Assertions.SetDefaultExpectTimeout(settings.Automation.BrowserExpectTimeoutMs);
        _page = await _context.NewPageAsync();
        _page.Console += (_, message) => AppendConsole(message.Type, message.Text);
        _page.PageError += (_, error) => AppendConsole("pageerror", error);

        if (TraceCaptureRequested(settings) && settings.Suite is { Secrets.Count: 0 })
        {
            await StartTracingAsync();
        }
    }

    [TearDown]
    public async Task CloseBrowserContextAsync()
    {
        IReadOnlyList<string> leftovers = Array.Empty<string>();
        try
        {
            if (_cleanup is not null)
            {
                try
                {
                    leftovers = await _cleanup.RunAsync();
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Report("cleanup", ex);
                }
            }

            var failed = TestContext.CurrentContext.Result.Outcome.Status == TestStatus.Failed || leftovers.Count > 0;
            if (failed && _page is not null)
            {
                await UiDiagnostics.CaptureFailureAsync(_page, ConsoleSnapshot());
            }

            if (_tracingActive)
            {
                await StopTracingAsync(keep: failed && !UiDiagnostics.WasSensitive);
            }
        }
        finally
        {
            var context = _context;
            _context = null;
            _page = null;
            _cleanup = null;
            _tracingActive = false;
            if (context is not null)
            {
                try
                {
                    await context.CloseAsync();
                }
                catch (PlaywrightException ex)
                {
                    Report("context close", ex);
                }
            }

            UiDiagnostics.EndTest();
        }

        CleanupRegistry.AssertNoLeftovers(leftovers);
    }

    [OneTimeTearDown]
    public async Task CloseBrowserAsync()
    {
        IReadOnlyList<string> leftovers = Array.Empty<string>();
        try
        {
            leftovers = await RunClassCleanupAsync();
        }
        finally
        {
            var browser = _browser;
            _browser = null;
            if (browser is not null)
            {
                try
                {
                    await browser.CloseAsync();
                }
                catch (PlaywrightException ex)
                {
                    Report("browser close", ex);
                }
            }

            _playwright?.Dispose();
            _playwright = null;
        }

        CleanupRegistry.AssertNoLeftovers(leftovers);
    }

    /// <summary>Registers a per-test UI cleanup action that runs against the test page in TearDown (LIFO, 30s each).</summary>
    protected void RegisterCleanup(string uiRoute, Func<IPage, CancellationToken, Task> action)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(uiRoute);
        ArgumentNullException.ThrowIfNull(action);
        var page = Page;
        Cleanup.Register(ToUiRoute(uiRoute), ct => action(page, ct));
    }

    /// <summary>Registers a class-scoped UI cleanup action, run in OneTimeTearDown by a fresh Admin session (LIFO, 30s each).</summary>
    protected void RegisterClassCleanup(string uiRoute, Func<IPage, CancellationToken, Task> action)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(uiRoute);
        ArgumentNullException.ThrowIfNull(action);
        lock (_gate)
        {
            _classCleanups.Add(new ClassCleanupEntry(ToUiRoute(uiRoute), action));
        }
    }

    /// <summary>
    /// Signs in as Reader, Writer or Admin. Any active trace on the page's context is discarded first, so no trace covers
    /// the identity provider pages, the password fill or the token callback. Tracing restarts afterwards only on the
    /// per-test page when trace capture is requested.
    /// </summary>
    protected async Task SignInAsync(string role, IPage? page = null)
    {
        var target = page ?? Page;
        var settings = Settings;
        var perTestPage = _page is not null && ReferenceEquals(target, _page);
        if (_tracingActive && _context is not null && ReferenceEquals(target.Context, _context))
        {
            await StopTracingAsync(keep: false);
            UiDiagnostics.Step("trace discarded before sign-in");
        }

        var credentials = EntraCredentials.FromSettings(settings, role);
        UiDiagnostics.Step("sign in as " + credentials.Role);
        await target.GotoAsync(AdminUri("/").AbsoluteUri);
        await target.GetByRole(AriaRole.Button, new() { Name = "Log in", Exact = true }).ClickAsync();
        await target.WaitForURLAsync(url => !IsAdminLanding(url), new() { WaitUntil = WaitUntilState.Commit });
        await EntraLoginAdapter.CompleteAsync(
            target,
            credentials,
            settings,
            uri => IsAdminOrigin(uri) && !uri.AbsolutePath.StartsWith(AuthenticationPathPrefix, StringComparison.OrdinalIgnoreCase));
        await target.WaitForURLAsync(HomeUrlGlob);
        UiDiagnostics.Step("signed in as " + credentials.Role);

        if (perTestPage && !_tracingActive && TraceCaptureRequested(settings))
        {
            await StartTracingAsync();
        }
    }

    /// <summary>Clicks 'Log out', confirms the IdentityServer prompt when shown and expects the Admin signed-out page.</summary>
    protected async Task SignOutAsync(IPage? page = null)
    {
        var target = page ?? Page;
        var timeout = (float)Math.Max(1, Settings.Automation.LoginTimeoutSeconds) * 1000;
        UiDiagnostics.Step("sign out");
        await target.GetByRole(AriaRole.Button, new() { Name = "Log out", Exact = true }).ClickAsync();
        var confirm = target.GetByRole(AriaRole.Button, new() { Name = "Yes", Exact = true });
        var signedOut = target.GetByText(SignedOutText, new() { Exact = true });
        await confirm.Or(signedOut).First.WaitForAsync(new() { State = WaitForSelectorState.Visible, Timeout = timeout });
        if (await confirm.IsVisibleAsync())
        {
            await confirm.ClickAsync();
        }

        await Assertions.Expect(signedOut).ToBeVisibleAsync(new() { Timeout = timeout });
        UiDiagnostics.Step("signed out");
    }

    protected async Task<IResponse?> GotoAdminAsync(string relativePath, IPage? page = null)
    {
        var target = page ?? Page;
        return await target.GotoAsync(AdminUri(relativePath).AbsoluteUri);
    }

    /// <summary>Resolves a path against ADMIN_BASE_URL. Absolute URLs must be on an allowed host and on the Admin host.</summary>
    protected Uri AdminUri(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        var admin = Settings.AdminBaseUrl;
        Uri target;
        if (path.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || path.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            target = AllowedUri(path);
        }
        else
        {
            if (!Uri.TryCreate(admin, path.TrimStart('/'), out var combined))
            {
                throw new ArgumentException("URL_NOT_ALLOWED: invalid Admin path", nameof(path));
            }

            target = combined;
        }

        if (!SameOrigin(target, admin))
        {
            throw new ArgumentException("URL_NOT_ADMIN: only the Admin host is accepted here", nameof(path));
        }

        return target;
    }

    /// <summary>Accepts an absolute URL only on the IDS, Admin or Entra hosts.</summary>
    protected Uri AllowedUri(string url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri) || !IsAllowedOrigin(uri))
        {
            throw new ArgumentException("URL_NOT_ALLOWED: only the IDS, Admin and Entra hosts may be opened", nameof(url));
        }

        return uri;
    }

    /// <summary>
    /// Proves that TEST_SYSTEM_PERMISSION_ENV_DISPLAY_NAME maps to exactly one writable environment whose id is
    /// TEST_SYSTEM_PERMISSION_ENV_ID. The waiter is registered before the trigger runs and matches only the filtered
    /// datasource read: a POST to adminApiPath on the Admin host whose JSON body carries the display name. The picker's
    /// unfiltered preload and open reads never match, whenever they arrive. The trigger must type the whole display name
    /// into the picker filter in one fill. Returns the verified id.
    /// </summary>
    protected async Task<int> AssertWriteEnvironmentBindingAsync(
        IPage page,
        string adminApiPath,
        Func<IPage, Task> trigger,
        Func<JsonElement, IEnumerable<(int Id, string Display)>> rows)
    {
        ArgumentNullException.ThrowIfNull(page);
        ArgumentNullException.ThrowIfNull(trigger);
        ArgumentNullException.ThrowIfNull(rows);
        if (string.IsNullOrWhiteSpace(adminApiPath) || !adminApiPath.StartsWith("/api/", StringComparison.Ordinal))
        {
            throw new ArgumentException("adminApiPath must start with /api/", nameof(adminApiPath));
        }

        var settings = Settings;
        var display = settings.Require(EnvDisplayNameSymbol);
        var envId = settings.RequirePositiveInt(EnvIdSymbol);
        var admin = settings.AdminBaseUrl;
        var triggered = false;
        IResponse response;
        try
        {
            response = await page.RunAndWaitForResponseAsync(
                async () =>
                {
                    await trigger(page);
                    triggered = true;
                },
                r => IsFilteredDatasourceResponse(r, admin, adminApiPath, display),
                new PageRunAndWaitForResponseOptions { Timeout = settings.Automation.BrowserNavigationTimeoutMs });
        }
        catch (Microsoft.Playwright.TimeoutException) when (triggered)
        {
            throw BindingFailure("filtered environment list not observed");
        }

        if (response.Status != 200)
        {
            throw BindingFailure("status " + response.Status);
        }

        var body = await response.BodyAsync();
        int count;
        bool idMatches;
        try
        {
            using var document = JsonDocument.Parse(new ReadOnlyMemory<byte>(body));
            var matches = rows(document.RootElement)
                .Where(row => string.Equals(row.Display, display, StringComparison.Ordinal))
                .ToList();
            count = matches.Count;
            idMatches = count == 1 && matches[0].Id == envId;
        }
        catch (JsonException)
        {
            throw BindingFailure("response is not JSON");
        }

        if (!idMatches)
        {
            throw BindingFailure("matches " + count);
        }

        UiDiagnostics.Step("environment binding verified");
        return envId;
    }

    private static bool IsFilteredDatasourceResponse(IResponse response, Uri admin, string adminApiPath, string display)
    {
        var request = response.Request;
        if (!string.Equals(request.Method, "POST", StringComparison.Ordinal))
        {
            return false;
        }

        if (!Uri.TryCreate(response.Url, UriKind.Absolute, out var uri)
            || !SameOrigin(uri, admin)
            || !string.Equals(uri.AbsolutePath, adminApiPath, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return IsFilteredRequest(request.PostData, display);
    }

    private static bool ContainsString(JsonElement element, string value, int depth)
    {
        if (depth > MaxFilterDepth)
        {
            return false;
        }

        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                return string.Equals(element.GetString(), value, StringComparison.Ordinal);
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    if (ContainsString(property.Value, value, depth + 1))
                    {
                        return true;
                    }
                }

                return false;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    if (ContainsString(item, value, depth + 1))
                    {
                        return true;
                    }
                }

                return false;
            default:
                return false;
        }
    }

    private static Exception BindingFailure(string detail)
    {
        var message = PrerequisiteCodes.Invalid + ":" + EnvDisplayNameSymbol + " (" + detail + ")";
        Assert.Fail(message);
        return new InvalidOperationException(message);
    }

    private async Task<IReadOnlyList<string>> RunClassCleanupAsync()
    {
        ClassCleanupEntry[] entries;
        lock (_gate)
        {
            entries = _classCleanups.ToArray();
            _classCleanups.Clear();
        }

        if (entries.Length == 0)
        {
            return Array.Empty<string>();
        }

        if (_browser is null)
        {
            return Unrun(entries);
        }

        IBrowserContext? context = null;
        try
        {
            var settings = Settings;
            context = await _browser.NewContextAsync(ContextOptions(settings));
            ApplyTimeouts(context, settings);
            var page = await context.NewPageAsync();
            try
            {
                await SignInAsync(EntraCredentials.AdminRole, page);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Report("class cleanup sign-in", ex);
                return Unrun(entries);
            }

            var registry = new CleanupRegistry(settings);
            foreach (var entry in entries)
            {
                registry.Register(entry.Route, ct => entry.Action(page, ct));
            }

            return await registry.RunAsync();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Report("class cleanup", ex);
            return Unrun(entries);
        }
        finally
        {
            if (context is not null)
            {
                try
                {
                    await context.CloseAsync();
                }
                catch (PlaywrightException ex)
                {
                    Report("class cleanup context close", ex);
                }
            }
        }
    }

    private static IReadOnlyList<string> Unrun(ClassCleanupEntry[] entries)
    {
        var codes = new List<string>(entries.Length);
        for (var i = entries.Length - 1; i >= 0; i--)
        {
            codes.Add(CleanupRegistry.LeftoverCode + ":" + Redactor.RedactText(entries[i].Route));
        }

        return codes;
    }

    private async Task StartTracingAsync()
    {
        await Context.Tracing.StartAsync(new TracingStartOptions { Screenshots = true, Snapshots = true, Sources = false });
        _tracingActive = true;
    }

    private async Task StopTracingAsync(bool keep)
    {
        var context = _context;
        _tracingActive = false;
        if (context is null)
        {
            return;
        }

        try
        {
            if (keep)
            {
                var directory = DiagnosticsSink.ForCurrentTest(Settings).DirectoryPath;
                Directory.CreateDirectory(directory);
                await context.Tracing.StopAsync(new TracingStopOptions { Path = Path.Combine(directory, TraceFileName) });
            }
            else
            {
                await context.Tracing.StopAsync();
            }
        }
        catch (Exception ex) when (ex is PlaywrightException or IOException or UnauthorizedAccessException)
        {
            Report("trace stop", ex);
        }
    }

    private static bool TraceCaptureRequested(AutomationSettings settings) =>
        settings.IsDeclared(CaptureTracesSymbol) && settings.Flag(CaptureTracesSymbol);

    private static BrowserNewContextOptions ContextOptions(AutomationSettings settings)
    {
        var browser = settings.Automation.Browser;
        return new BrowserNewContextOptions
        {
            ViewportSize = new ViewportSize { Width = browser.ViewportWidth, Height = browser.ViewportHeight },
            Locale = browser.Locale,
            TimezoneId = "UTC",
            IgnoreHTTPSErrors = false,
        };
    }

    private static void ApplyTimeouts(IBrowserContext context, AutomationSettings settings)
    {
        context.SetDefaultNavigationTimeout(settings.Automation.BrowserNavigationTimeoutMs);
        context.SetDefaultTimeout(settings.Automation.BrowserExpectTimeoutMs);
    }

    private void AppendConsole(string kind, string? text)
    {
        var line = Redactor.RedactText(kind + ": " + (text ?? string.Empty));
        lock (_gate)
        {
            if (_console.Count < MaxConsoleLines)
            {
                _console.Add(line);
            }
        }
    }

    private IReadOnlyList<string> ConsoleSnapshot()
    {
        lock (_gate)
        {
            return _console.ToArray();
        }
    }

    private bool IsAdminOrigin(Uri uri) => SameOrigin(uri, Settings.AdminBaseUrl);

    private bool IsAdminLanding(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && IsAdminOrigin(uri)
        && (uri.AbsolutePath.Length == 0 || uri.AbsolutePath == "/");

    private bool IsAllowedOrigin(Uri uri)
    {
        var settings = Settings;
        return SameOrigin(uri, settings.AdminBaseUrl) || SameOrigin(uri, settings.IdsBaseUrl) || IsEntraOrigin(uri);
    }

    private static bool IsEntraOrigin(Uri uri) =>
        uri.IsAbsoluteUri
        && uri.Scheme == Uri.UriSchemeHttps
        && string.Equals(uri.Host, EntraLoginAdapter.EntraHost, StringComparison.OrdinalIgnoreCase);

    private static bool SameOrigin(Uri candidate, Uri root) =>
        candidate.IsAbsoluteUri
        && string.Equals(candidate.Scheme, root.Scheme, StringComparison.OrdinalIgnoreCase)
        && string.Equals(candidate.IdnHost, root.IdnHost, StringComparison.OrdinalIgnoreCase)
        && candidate.Port == root.Port;

    private static string ToUiRoute(string route) =>
        route.StartsWith(UiRoutePrefix, StringComparison.Ordinal) ? route : UiRoutePrefix + route;

    private static InvalidOperationException Unavailable(string what) =>
        new("BROWSER_SESSION_UNAVAILABLE:" + what);

    private static void Report(string stage, Exception ex)
    {
        try
        {
            TestContext.Progress.WriteLine("BrowserSessionFixture " + stage + " failed: " + ex.GetType().Name);
        }
        catch (Exception)
        {
            // Reporting must never replace the original outcome.
        }
    }

    private sealed record ClassCleanupEntry(string Route, Func<IPage, CancellationToken, Task> Action);
}
