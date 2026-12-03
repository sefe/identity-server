using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using IdentityServer.Automation.Shared;
using Microsoft.Playwright;
using NUnit.Framework;
using static Microsoft.Playwright.Assertions;

namespace IdentityServer.Automation.Ui.Infrastructure;

/// <summary>Named UI failure codes. Details are redacted before they reach assertion output.</summary>
public static class UiFailures
{
    public const string EntraMfaOrConsent = "ENTRA_MFA_OR_CONSENT_REQUIRED";
    public const string RoleMapping = "PREREQ_ROLE_MAPPING";
    public const string MissingPrefix = "PREREQ_MISSING";
    public const string CleanupLeftoverPrefix = "CLEANUP_LEFTOVER";
    public const string ErrorBanner = "UI_ERROR_BANNER";

    public static string Missing(string symbol) => MissingPrefix + ":" + symbol;

    public static string Leftover(string route) => CleanupLeftoverPrefix + ":" + Redactor.RedactText(route);

    [DoesNotReturn]
    public static void Fail(string code, string? detail = null)
    {
        var message = string.IsNullOrWhiteSpace(detail) ? code : code + ": " + Redactor.RedactText(detail);
        Assert.Fail(message);
        throw new AssertionException(message);
    }

    [DoesNotReturn]
    public static T Fail<T>(string code, string? detail = null)
    {
        Fail(code, detail);
        return default!;
    }
}

/// <summary>Per-test step log, sensitive-content tracking and redacted failure capture.</summary>
public static class UiDiagnostics
{
    public const string EntraHost = "login.microsoftonline.com";
    public const string SensitiveScopeReason = "SENSITIVE_SCOPE";
    public const string EntraHostReason = "ENTRA_HOST";
    private const float CaptureTimeoutMs = 10_000;
    private static readonly ConcurrentDictionary<string, SensitiveState> States = new(StringComparer.Ordinal);

    public static bool IsSensitive => States.TryGetValue(CurrentTestId(), out var state) && state.IsActive;

    public static bool WasSensitive => States.TryGetValue(CurrentTestId(), out var state) && state.WasEntered;

    /// <summary>Records an action name such as 'open editor'. Names never carry values.</summary>
    public static void Step(string name)
    {
        try
        {
            var stamp = DateTime.UtcNow.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);
            DiagnosticsSink.ForCurrentTest().AppendLine("steps.txt", stamp + " " + Redactor.RedactText(name));
        }
        catch (Exception ex)
        {
            Report("step", ex);
        }
    }

    public static SensitiveScopeHandle SensitiveScope() => new(CurrentTestId());

    public static void EndTest() => States.TryRemove(CurrentTestId(), out _);

    public static async Task AssertNoErrorBannerAsync(IPage page, string? step = null)
    {
        ArgumentNullException.ThrowIfNull(page);
        var banner = page.GetByRole(AriaRole.Alert).Filter(new LocatorFilterOptions { HasText = "Error!" });
        try
        {
            await Expect(banner).ToHaveCountAsync(0);
        }
        catch (PlaywrightException)
        {
            UiFailures.Fail(UiFailures.ErrorBanner, (string.IsNullOrWhiteSpace(step) ? "unnamed step" : step) + " at " + DescribeLocation(page));
        }
    }

    public static string DescribeLocation(IPage? page) => DescribeLocation(SafeUrl(page));

    public static string DescribeLocation(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return "<unknown>";
        }

        return Redactor.RedactText(uri.AbsolutePath);
    }

    public static async Task CaptureFailureAsync(IPage page, IReadOnlyList<string> console)
    {
        DiagnosticsSink sink;
        try
        {
            sink = DiagnosticsSink.ForCurrentTest();
        }
        catch (Exception ex)
        {
            Report("sink", ex);
            return;
        }

        var url = SafeUrl(page);
        TryWrite("url", () => sink.WriteFile("url.txt", Redactor.RedactUrl(url)));
        TryWrite("console", () =>
        {
            var lines = console ?? Array.Empty<string>();
            var text = Redactor.RedactText(string.Join('\n', lines));
            sink.WriteFile("console.txt", Redactor.Truncate(text, sink.Options.MaxBodyBytes));
        });

        if (page is null)
        {
            return;
        }

        var reason = SuppressionReason(url);
        if (reason is not null)
        {
            TryWrite("suppressed", () => sink.WriteFile("capture-suppressed.txt", reason));
            return;
        }

        try
        {
            var png = await page.ScreenshotAsync(new PageScreenshotOptions { FullPage = true, Timeout = CaptureTimeoutMs });
            var after = SuppressionReason(SafeUrl(page));
            if (after is not null)
            {
                TryWrite("suppressed", () => sink.WriteFile("capture-suppressed.txt", after));
                return;
            }

            sink.WriteBytes("failure.png", png);
        }
        catch (Exception ex)
        {
            Report("screenshot", ex);
        }

        try
        {
            var aria = await page.Locator("body").AriaSnapshotAsync(new LocatorAriaSnapshotOptions { Timeout = CaptureTimeoutMs });
            var after = SuppressionReason(SafeUrl(page));
            if (after is not null)
            {
                TryWrite("suppressed", () => sink.WriteFile("capture-suppressed.txt", after));
                return;
            }

            sink.WriteFile("aria.txt", Redactor.Truncate(Redactor.RedactText(aria), sink.Options.MaxBodyBytes));
        }
        catch (Exception ex)
        {
            Report("aria", ex);
        }
    }

    internal static string CurrentTestId() => TestContext.CurrentContext.Test.ID ?? string.Empty;

    internal static SensitiveState StateFor(string testId) => States.GetOrAdd(testId, _ => new SensitiveState());

    internal static bool TryGetState(string testId, [NotNullWhen(true)] out SensitiveState? state) => States.TryGetValue(testId, out state);

    private static string? SuppressionReason(string? url)
    {
        if (IsSensitive)
        {
            return SensitiveScopeReason;
        }

        return IsEntraHost(url) ? EntraHostReason : null;
    }

    private static bool IsEntraHost(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return false;
        }

        return string.Equals(uri.Host, EntraHost, StringComparison.OrdinalIgnoreCase)
            || uri.Host.EndsWith("." + EntraHost, StringComparison.OrdinalIgnoreCase);
    }

    private static string SafeUrl(IPage? page)
    {
        try
        {
            return page?.Url ?? string.Empty;
        }
        catch (Exception)
        {
            return string.Empty;
        }
    }

    private static void TryWrite(string stage, Action write)
    {
        try
        {
            write();
        }
        catch (Exception ex)
        {
            Report(stage, ex);
        }
    }

    private static void Report(string stage, Exception ex)
    {
        try
        {
            TestContext.Progress.WriteLine("UiDiagnostics " + stage + " capture skipped: " + ex.GetType().Name);
        }
        catch (Exception)
        {
            // Diagnostics must never fail a test on their own.
        }
    }
}

/// <summary>Marks a secret dialog. Call MarkContentCleared only after the dialog is confirmed hidden.</summary>
public sealed class SensitiveScopeHandle : IDisposable
{
    private readonly string _testId;
    private bool _cleared;
    private int _disposed;

    internal SensitiveScopeHandle(string testId)
    {
        _testId = testId;
        UiDiagnostics.StateFor(testId).Enter();
    }

    public void MarkContentCleared()
    {
        if (Volatile.Read(ref _disposed) == 0)
        {
            _cleared = true;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (UiDiagnostics.TryGetState(_testId, out var state))
        {
            state.Exit(_cleared);
        }
    }
}

internal sealed class SensitiveState
{
    private readonly object _gate = new();
    private int _depth;
    private bool _entered;
    private bool _unclear;

    public bool IsActive
    {
        get
        {
            lock (_gate)
            {
                return _depth > 0 || _unclear;
            }
        }
    }

    public bool WasEntered
    {
        get
        {
            lock (_gate)
            {
                return _entered;
            }
        }
    }

    public void Enter()
    {
        lock (_gate)
        {
            _depth++;
            _entered = true;
        }
    }

    public void Exit(bool cleared)
    {
        lock (_gate)
        {
            if (_depth > 0)
            {
                _depth--;
            }

            if (!cleared)
            {
                _unclear = true;
            }
        }
    }
}
