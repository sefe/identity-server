using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Duende.IdentityModel.Client;
using IdentityServer.Automation.Shared;
using Microsoft.Playwright;

namespace IdentityServer.Automation.Api.Infrastructure;

/// <summary>RFC 7636 helpers. Verifiers use the base64url alphabet, which is a subset of the unreserved characters.</summary>
public static class Pkce
{
    public const string MethodS256 = "S256";
    private const int VerifierEntropyBytes = 32;
    private const int StateEntropyBytes = 16;

    /// <summary>43 characters from 32 random bytes.</summary>
    public static string CreateVerifier() => Base64Url(RandomNumberGenerator.GetBytes(VerifierEntropyBytes));

    /// <summary>S256 challenge: base64url(SHA-256(ASCII(verifier))) without padding.</summary>
    public static string Challenge(string verifier)
    {
        ArgumentException.ThrowIfNullOrEmpty(verifier);
        return Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
    }

    public static string NewState() => Base64Url(RandomNumberGenerator.GetBytes(StateEntropyBytes));

    public static string NewNonce() => Base64Url(RandomNumberGenerator.GetBytes(StateEntropyBytes));

    internal static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

public sealed record UserTokenRequest(string ClientId, Uri RedirectUri, string Scope);

/// <summary>Tokens issued to a test user. ToString never shows token values.</summary>
public sealed record UserTokens(string AccessToken, string? IdToken, DateTimeOffset ExpiresAt)
{
    public override string ToString() =>
        $"UserTokens(AccessToken = {Redactor.Mask}, IdToken = {(IdToken is null ? "none" : Redactor.Mask)}, ExpiresAt = {ExpiresAt.ToString("O", CultureInfo.InvariantCulture)})";
}

/// <summary>
/// One authorize request. A null CodeChallenge or Method means a fresh verifier with S256; an empty string omits that
/// parameter. StopWhen ends the wait when the browser reaches a matching URL without hitting the redirect.
/// </summary>
public sealed record AuthorizeProbe(
    string ClientId,
    Uri RedirectUri,
    string Scope,
    string? CodeChallenge = null,
    string? Method = null,
    IReadOnlyDictionary<string, string>? Extra = null,
    Func<Uri, bool>? StopWhen = null);

/// <summary>The outcome of one authorize request. ToString never shows the code or the verifier.</summary>
public sealed record AuthorizeCapture(
    string? Code,
    string? Error,
    string? State,
    string? Verifier,
    string FinalUrlRedacted,
    int RedirectHits)
{
    public override string ToString() =>
        $"AuthorizeCapture(Code = {Hidden(Code)}, Error = {Redactor.RedactText(Error ?? "none")}, State = {(State is null ? "none" : "present")}, Verifier = {Hidden(Verifier)}, FinalUrl = {FinalUrlRedacted}, RedirectHits = {RedirectHits.ToString(CultureInfo.InvariantCulture)})";

    private static string Hidden(string? value) => value is null ? "none" : Redactor.Mask;
}

/// <summary>Process-wide user token cache keyed by role and client id. An entry is refreshed once it is within the skew of expiry.</summary>
public static class RoleTokenCache
{
    public static readonly TimeSpan DefaultRefreshSkew = TimeSpan.FromSeconds(300);
    private static readonly ConcurrentDictionary<string, Entry> Entries = new(StringComparer.Ordinal);

    public static async Task<UserTokens> GetAsync(
        string role,
        string clientId,
        Func<Task<UserTokens>> factory,
        TimeSpan? refreshSkew = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(role);
        ArgumentException.ThrowIfNullOrEmpty(clientId);
        ArgumentNullException.ThrowIfNull(factory);
        var skew = refreshSkew ?? DefaultRefreshSkew;
        var entry = Entries.GetOrAdd(role.Trim().ToUpperInvariant() + "|" + clientId, _ => new Entry());
        var cached = entry.Tokens;
        if (IsFresh(cached, skew))
        {
            return cached;
        }

        await entry.Gate.WaitAsync(ct);
        try
        {
            cached = entry.Tokens;
            if (IsFresh(cached, skew))
            {
                return cached;
            }

            var fresh = await factory();
            if (fresh is null)
            {
                throw new InvalidOperationException("token factory returned no tokens");
            }

            SecretRegistry.Register(fresh.AccessToken);
            SecretRegistry.Register(fresh.IdToken);
            entry.Tokens = fresh;
            return fresh;
        }
        finally
        {
            entry.Gate.Release();
        }
    }

    public static void Reset() => Entries.Clear();

    private static bool IsFresh([NotNullWhen(true)] UserTokens? tokens, TimeSpan skew) =>
        tokens is not null && tokens.ExpiresAt - skew > DateTimeOffset.UtcNow;

    private sealed class Entry
    {
        public volatile UserTokens? Tokens;

        public SemaphoreSlim Gate { get; } = new(1, 1);
    }
}

/// <summary>
/// User tokens through the authorization code flow with PKCE, driven by a headless Chromium login.
/// The redirect is intercepted inside the browser context and answered locally, so the code never leaves the runner.
/// No traces, storage state, screenshots or codes are written to disk. Waits are event based, with no fixed sleeps.
/// Tests that need a raw code, an error redirect or a loopback redirect use CaptureAuthorizeAsync and never start
/// their own browser.
/// </summary>
public sealed class PkceUserTokenProvider
{
    public const string ResponseTypeCode = "code";
    public const string RedirectSymbol = "REDIRECT_URI";
    private const string AdminBaseUrlSymbol = "ADMIN_BASE_URL";
    private const string CapturedBody = "captured";
    private const string CapturedContentType = "text/plain";
    private const string BrowserLocale = "en-US";
    private const int ViewportWidth = 1280;
    private const int ViewportHeight = 800;
    private const float MinimumWaitMs = 1000;
    private const int ErrorExcerptBytes = 512;
    private const string RedirectGuidance =
        "The redirect URI must be loopback (http or https) or an https URI on the IDS_BASE_URL or ADMIN_BASE_URL host, without user info or fragment.";

    private static readonly string[] LoopbackHosts = { "localhost", "127.0.0.1", "[::1]" };
    private readonly AutomationSettings _settings;
    private readonly ProtocolClientFactory _factory;

    public PkceUserTokenProvider(AutomationSettings settings, ProtocolClientFactory factory)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(factory);
        _settings = settings;
        _factory = factory;
    }

    /// <summary>Signs the user in, redeems the code as a public client with the verifier and returns the registered tokens.</summary>
    public async Task<UserTokens> AcquireAsync(UserTokenRequest req, EntraCredentials creds, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(req);
        ArgumentNullException.ThrowIfNull(creds);
        var capture = await CaptureAuthorizeAsync(new AuthorizeProbe(req.ClientId, req.RedirectUri, req.Scope), creds, ct);
        if (capture.Error is not null)
        {
            throw new AssertionException("authorize error: " + Redactor.RedactText(capture.Error));
        }

        if (capture.Code is null || capture.Verifier is null)
        {
            throw new AssertionException("authorize returned no code");
        }

        var endpoint = await _factory.TokenEndpointAsync(ct);
        var response = await _factory.Http.RequestAuthorizationCodeTokenAsync(
            new AuthorizationCodeTokenRequest
            {
                Address = endpoint,
                ClientId = req.ClientId,
                Code = capture.Code,
                RedirectUri = RedirectValue(req.RedirectUri),
                CodeVerifier = capture.Verifier,
                ClientCredentialStyle = ClientCredentialStyle.PostBody,
            },
            ct);
        SecretRegistry.Register(response.AccessToken);
        SecretRegistry.Register(response.IdentityToken);
        SecretRegistry.Register(response.RefreshToken);
        if (response.IsError || string.IsNullOrEmpty(response.AccessToken))
        {
            throw new AssertionException(
                $"authorization code redemption failed ({response.ErrorType}, HTTP {(int)response.HttpStatusCode}): {Excerpt(response.Error)}");
        }

        var lifetime = Math.Max(0, response.ExpiresIn);
        return new UserTokens(response.AccessToken, response.IdentityToken, DateTimeOffset.UtcNow.AddSeconds(lifetime));
    }

    /// <summary>
    /// Runs one authorize request in a fresh headless browser context and captures the redirect without letting it reach
    /// the network. Returns once the redirect is captured or StopWhen matches, bounded by LoginTimeoutSeconds.
    /// </summary>
    public async Task<AuthorizeCapture> CaptureAuthorizeAsync(AuthorizeProbe probe, EntraCredentials? creds, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(probe);
        ArgumentException.ThrowIfNullOrEmpty(probe.ClientId);
        ArgumentNullException.ThrowIfNull(probe.RedirectUri);
        RequireAllowedRedirect(probe.RedirectUri);
        ct.ThrowIfCancellationRequested();

        string? verifier = null;
        string? challenge;
        if (probe.CodeChallenge is null)
        {
            verifier = Pkce.CreateVerifier();
            SecretRegistry.Register(verifier);
            challenge = Pkce.Challenge(verifier);
        }
        else
        {
            challenge = probe.CodeChallenge.Length == 0 ? null : probe.CodeChallenge;
        }

        var method = probe.Method is null ? Pkce.MethodS256 : probe.Method.Length == 0 ? null : probe.Method;
        var state = Pkce.NewState();
        var nonce = Pkce.NewNonce();
        var authorizeUrl = await BuildAuthorizeUrlAsync(probe, state, nonce, challenge, method, ct);

        var timeout = TimeSpan.FromSeconds(Math.Max(1, _settings.Automation.LoginTimeoutSeconds));
        var clock = Stopwatch.StartNew();
        var redirect = new RedirectCapture(probe.RedirectUri);
        var stopWhen = probe.StopWhen;

        using var playwright = await Microsoft.Playwright.Playwright.CreateAsync();
        IBrowser? browser = null;
        IBrowserContext? context = null;
        try
        {
            browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions { Headless = true });
            context = await browser.NewContextAsync(new BrowserNewContextOptions
            {
                ViewportSize = new ViewportSize { Width = ViewportWidth, Height = ViewportHeight },
                Locale = BrowserLocale,
                IgnoreHTTPSErrors = false,
            });
            context.SetDefaultTimeout(Math.Max(MinimumWaitMs, _settings.Automation.BrowserExpectTimeoutMs));
            context.SetDefaultNavigationTimeout(Math.Max(MinimumWaitMs, _settings.Automation.BrowserNavigationTimeoutMs));
            await context.RouteAsync(redirect.Matches, redirect.HandleAsync);

            var page = await context.NewPageAsync();
            await NavigateAsync(page, authorizeUrl, redirect, stopWhen);
            if (creds is not null && !redirect.Completed)
            {
                await EntraLoginAdapter.CompleteAsync(
                    page,
                    creds,
                    _settings,
                    url => redirect.Completed || (stopWhen is not null && stopWhen(url)),
                    ct);
            }

            var reached = await WaitForOutcomeAsync(page, redirect, stopWhen, Remaining(clock, timeout), ct);
            var finalUrl = Redactor.RedactUrl(page.Url);
            if (!reached)
            {
                throw new AssertionException(
                    $"authorize capture timed out after {timeout.TotalSeconds:F0}s (redirect hits {redirect.Hits}); final url: {finalUrl}");
            }

            return ToCapture(redirect, state, verifier, finalUrl);
        }
        finally
        {
            await CloseQuietlyAsync(context);
            await CloseQuietlyAsync(browser);
        }
    }

    private async Task<string> BuildAuthorizeUrlAsync(
        AuthorizeProbe probe,
        string state,
        string nonce,
        string? challenge,
        string? method,
        CancellationToken ct)
    {
        var discovery = await _factory.GetDiscoveryAsync(ct);
        if (discovery.IsError)
        {
            throw new AssertionException($"discovery failed ({discovery.ErrorType}): {Excerpt(discovery.Error)}");
        }

        var endpoint = discovery.AuthorizeEndpoint;
        if (string.IsNullOrWhiteSpace(endpoint))
        {
            throw new AssertionException("discovery document has no authorization_endpoint");
        }

        Parameters? extra = null;
        if (probe.Extra is { Count: > 0 })
        {
            foreach (var pair in probe.Extra)
            {
                if (Redactor.IsSensitiveName(pair.Key))
                {
                    SecretRegistry.Register(pair.Value);
                }
            }

            extra = new Parameters(probe.Extra);
        }

        return new RequestUrl(endpoint).CreateAuthorizeUrl(
            clientId: probe.ClientId,
            responseType: ResponseTypeCode,
            scope: probe.Scope,
            redirectUri: RedirectValue(probe.RedirectUri),
            state: state,
            nonce: nonce,
            codeChallenge: challenge,
            codeChallengeMethod: method,
            extra: extra);
    }

    private void RequireAllowedRedirect(Uri redirect)
    {
        if (!IsAllowedRedirect(redirect))
        {
            throw new PrerequisiteException(PrerequisiteCodes.Invalid, RedirectSymbol, RedirectGuidance);
        }
    }

    /// <summary>The same rule as AutomationSettings.RequireRedirectHost, applied to a Uri instead of a symbol.</summary>
    private bool IsAllowedRedirect(Uri uri)
    {
        if (!uri.IsAbsoluteUri
            || uri.OriginalString.Contains('#')
            || uri.UserInfo.Length > 0
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            return false;
        }

        if (LoopbackHosts.Contains(uri.Host, StringComparer.OrdinalIgnoreCase))
        {
            return true;
        }

        if (uri.Scheme != Uri.UriSchemeHttps)
        {
            return false;
        }

        return SameHost(uri, _settings.IdsBaseUrl)
            || (_settings.IsDeclared(AdminBaseUrlSymbol) && SameHost(uri, _settings.AdminBaseUrl));
    }

    private static async Task NavigateAsync(IPage page, string authorizeUrl, RedirectCapture redirect, Func<Uri, bool>? stopWhen)
    {
        try
        {
            await page.GotoAsync(authorizeUrl, new PageGotoOptions { WaitUntil = WaitUntilState.Commit });
        }
        catch (PlaywrightException ex)
        {
            if (redirect.Completed || Satisfies(page.Url, stopWhen) || HasNavigated(page.Url))
            {
                return;
            }

            throw new AssertionException($"authorize navigation failed ({ex.GetType().Name}); final url: {Redactor.RedactUrl(page.Url)}");
        }
    }

    /// <summary>Races the captured redirect against StopWhen on the page URL. Returns false when neither happens in time.</summary>
    private static async Task<bool> WaitForOutcomeAsync(
        IPage page,
        RedirectCapture redirect,
        Func<Uri, bool>? stopWhen,
        TimeSpan remaining,
        CancellationToken ct)
    {
        if (redirect.Completed || Satisfies(page.Url, stopWhen))
        {
            return true;
        }

        Task outcome = redirect.Outcome;
        if (stopWhen is not null)
        {
            var urlReached = page.WaitForURLAsync(
                url => Satisfies(url, stopWhen),
                new PageWaitForURLOptions { Timeout = (float)remaining.TotalMilliseconds, WaitUntil = WaitUntilState.Commit });
            Observe(urlReached);
            outcome = Task.WhenAny(redirect.Outcome, urlReached);
        }

        try
        {
            await outcome.WaitAsync(remaining, ct);
        }
        catch (System.TimeoutException)
        {
        }

        return redirect.Completed || Satisfies(page.Url, stopWhen);
    }

    private static AuthorizeCapture ToCapture(RedirectCapture redirect, string expectedState, string? verifier, string finalUrl)
    {
        string? code = null;
        string? error = null;
        string? returnedState = null;
        var result = redirect.Result;
        if (result is not null)
        {
            code = EmptyToNull(result.Code);
            error = EmptyToNull(result.Error);
            returnedState = result.State;
        }

        if (code is not null)
        {
            SecretRegistry.Register(code);
            if (!string.Equals(returnedState, expectedState, StringComparison.Ordinal))
            {
                throw new AssertionException("authorize state mismatch");
            }
        }

        SecretRegistry.Register(verifier);
        return new AuthorizeCapture(code, error, returnedState, verifier, finalUrl, redirect.Hits);
    }

    private static RedirectResult ParseRedirect(string url)
    {
        string? code = null;
        string? state = null;
        string? error = null;
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Query.Length > 1)
        {
            foreach (var part in uri.Query[1..].Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var separator = part.IndexOf('=');
                var name = Decode(separator < 0 ? part : part[..separator]);
                var value = separator < 0 ? string.Empty : Decode(part[(separator + 1)..]);
                switch (name)
                {
                    case "code":
                        code ??= value;
                        break;
                    case "state":
                        state ??= value;
                        break;
                    case "error":
                        error ??= value;
                        break;
                }
            }
        }

        return new RedirectResult(code, state, error);
    }

    private static string Decode(string value) => Uri.UnescapeDataString(value.Replace('+', ' '));

    private static string? EmptyToNull(string? value) => string.IsNullOrEmpty(value) ? null : value;

    private static string RedirectValue(Uri redirect) => redirect.OriginalString;

    private static string Excerpt(string? text) => Redactor.Truncate(Redactor.RedactText(text), ErrorExcerptBytes);

    private static bool SameHost(Uri candidate, Uri root) =>
        string.Equals(candidate.IdnHost, root.IdnHost, StringComparison.OrdinalIgnoreCase);

    private static bool SameEndpoint(Uri candidate, Uri target) =>
        string.Equals(candidate.Scheme, target.Scheme, StringComparison.OrdinalIgnoreCase)
        && SameHost(candidate, target)
        && candidate.Port == target.Port
        && string.Equals(candidate.AbsolutePath, target.AbsolutePath, StringComparison.Ordinal);

    private static bool Satisfies(string url, Func<Uri, bool>? stopWhen) =>
        stopWhen is not null && Uri.TryCreate(url, UriKind.Absolute, out var uri) && stopWhen(uri);

    private static bool HasNavigated(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp);

    private static TimeSpan Remaining(Stopwatch clock, TimeSpan timeout)
    {
        var left = timeout - clock.Elapsed;
        var floor = TimeSpan.FromMilliseconds(MinimumWaitMs);
        return left > floor ? left : floor;
    }

    private static void Observe(Task task) =>
        _ = task.ContinueWith(
            static t => _ = t.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

    private static async Task CloseQuietlyAsync(IAsyncDisposable? target)
    {
        if (target is null)
        {
            return;
        }

        try
        {
            await target.DisposeAsync();
        }
        catch (PlaywrightException)
        {
        }
    }

    private sealed record RedirectResult(string? Code, string? State, string? Error)
    {
        public override string ToString() => "RedirectResult";
    }

    /// <summary>Intercepts requests to exactly the redirect endpoint and answers them locally.</summary>
    private sealed class RedirectCapture
    {
        private readonly Uri _target;
        private readonly TaskCompletionSource<RedirectResult> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _hits;

        public RedirectCapture(Uri target) => _target = target;

        public Task<RedirectResult> Outcome => _completion.Task;

        public bool Completed => _completion.Task.IsCompleted;

        public int Hits => Volatile.Read(ref _hits);

        public RedirectResult? Result => _completion.Task.IsCompletedSuccessfully ? _completion.Task.Result : null;

        public bool Matches(string url) =>
            Uri.TryCreate(url, UriKind.Absolute, out var candidate) && SameEndpoint(candidate, _target);

        public async Task HandleAsync(IRoute route)
        {
            Interlocked.Increment(ref _hits);
            var result = ParseRedirect(route.Request.Url);
            SecretRegistry.Register(result.Code);
            _completion.TrySetResult(result);
            try
            {
                await route.FulfillAsync(new RouteFulfillOptions
                {
                    Status = 200,
                    ContentType = CapturedContentType,
                    Body = CapturedBody,
                });
            }
            catch (PlaywrightException)
            {
            }
        }
    }
}
