using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using NUnit.Framework;

namespace IdentityServer.Automation.Shared;

public static class PrerequisiteCodes
{
    public const string Missing = "PREREQ_MISSING";
    public const string Invalid = "PREREQ_INVALID";
    public const string ForbiddenTier = "PREREQ_FORBIDDEN_TIER";
    public const string Ref = "PREREQ_REF";
    public const string Issuer = "PREREQ_ISSUER";
    public const string Browser = "PREREQ_BROWSER";
    public const string Mutation = "PREREQ_MUTATION";
    public const string Undeclared = "PREREQ_UNDECLARED";
    public const string Suite = "PREREQ_SUITE";
}

/// <summary>A prerequisite failure. The message is CODE:SYMBOL (joined by '; ' when aggregated) and never contains values.</summary>
public sealed class PrerequisiteException : Exception
{
    public PrerequisiteException(string code, string symbol, string? guidance = null)
        : this(code, symbol, new[] { code + ":" + symbol }, guidance)
    {
    }

    private PrerequisiteException(string code, string symbol, IReadOnlyList<string> codes, string? guidance)
        : base(string.Join("; ", codes))
    {
        Code = code;
        Symbol = symbol;
        Codes = codes;
        Guidance = guidance;
    }

    public string Code { get; }

    public string Symbol { get; }

    public IReadOnlyList<string> Codes { get; }

    public string? Guidance { get; }

    public static PrerequisiteException Aggregate(IEnumerable<PrerequisiteException> failures)
    {
        ArgumentNullException.ThrowIfNull(failures);
        var list = failures.ToList();
        if (list.Count == 0)
        {
            throw new ArgumentException("at least one failure is required", nameof(failures));
        }

        var codes = list.SelectMany(f => f.Codes).Distinct(StringComparer.Ordinal).ToList();
        var guidance = string.Join(" ", list.Select(f => f.Guidance).Where(g => g is not null).Distinct(StringComparer.Ordinal));
        return new PrerequisiteException(list[0].Code, list[0].Symbol, codes, guidance.Length == 0 ? null : guidance);
    }
}

/// <summary>
/// Fail-fast prerequisite checks. Every failure is reported as a failed fixture or test with codes and symbol names only;
/// nothing here produces a skip outcome, and nothing here uses fixed sleeps.
/// </summary>
public static class PrerequisiteGuard
{
    public const string ChromiumSymbol = "CHROMIUM";

    public const string BrowserInstallGuidance =
        "Chromium for Microsoft.Playwright is not available. From the project directory run: pwsh bin/<Configuration>/net10.0/playwright.ps1 install --with-deps chromium";

    private const string MainRef = "refs/heads/main";
    private const string AdminRedirectSymbol = "ADMIN_OIDC_REDIRECT_URI";

    public static IReadOnlyList<string> Missing(SuiteDefinition suite, SuiteManifest manifest, EnvironmentSnapshot env)
    {
        ArgumentNullException.ThrowIfNull(suite);
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(env);
        var missing = new List<string>();
        foreach (var symbol in manifest.CommonRequired.Concat(suite.Required).Concat(suite.Secrets))
        {
            if (!env.IsSet(symbol) && !missing.Contains(symbol, StringComparer.Ordinal))
            {
                missing.Add(symbol);
            }
        }

        return missing;
    }

    public static void Validate(SuiteDefinition suite, SuiteManifest manifest, AutomationSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var env = settings.Env;
        var failures = new List<PrerequisiteException>();

        foreach (var symbol in Missing(suite, manifest, env))
        {
            failures.Add(new PrerequisiteException(PrerequisiteCodes.Missing, symbol));
        }

        Check(failures, () =>
        {
            if (env.IsSet("IDS_BASE_URL"))
            {
                _ = settings.IdsBaseUrl;
            }
        });
        Check(failures, () =>
        {
            if (env.IsSet("ADMIN_BASE_URL"))
            {
                _ = settings.AdminBaseUrl;
            }
        });

        Check(failures, () =>
        {
            if (env.IsSet("AUTOMATION_TARGET_TIER") && settings.ForbiddenTiers.Contains(settings.TargetTier))
            {
                throw new PrerequisiteException(PrerequisiteCodes.ForbiddenTier, "AUTOMATION_TARGET_TIER");
            }
        });

        Check(failures, () =>
        {
            var envName = settings.IsDeclared("IDS_ENV_NAME") ? settings.Optional("IDS_ENV_NAME") : null;
            if (envName is not null && settings.ForbiddenTiers.Contains(envName.ToUpperInvariant()))
            {
                throw new PrerequisiteException(PrerequisiteCodes.ForbiddenTier, "IDS_ENV_NAME");
            }
        });

        if (env.IsTrue("GITHUB_ACTIONS") && !string.Equals(env.Get("GITHUB_REF"), MainRef, StringComparison.Ordinal))
        {
            failures.Add(new PrerequisiteException(PrerequisiteCodes.Ref, "GITHUB_REF"));
        }

        if (suite.Mutating)
        {
            Check(failures, () =>
            {
                if (!settings.Flag("AUTOMATION_ALLOW_MUTATION"))
                {
                    throw new PrerequisiteException(PrerequisiteCodes.Mutation, "AUTOMATION_ALLOW_MUTATION");
                }
            });
            Check(failures, () => settings.RequirePositiveInt("TEST_SYSTEM_PERMISSION_ENV_ID"));
            Check(failures, () => settings.RequireDataPrefix());
        }

        Check(failures, () =>
        {
            if (settings.IsDeclared(AdminRedirectSymbol) && env.IsSet(AdminRedirectSymbol) && env.IsSet("ADMIN_BASE_URL"))
            {
                settings.RequireUriUnder(AdminRedirectSymbol, settings.AdminBaseUrl);
            }
        });

        var redirectSymbols = settings.DeclaredSymbols
            .Where(s => s.EndsWith("_REDIRECT_URI", StringComparison.Ordinal))
            .OrderBy(s => s, StringComparer.Ordinal)
            .ToList();
        foreach (var symbol in redirectSymbols)
        {
            Check(failures, () =>
            {
                if (env.IsSet(symbol))
                {
                    settings.RequireRedirectHost(symbol);
                }
            });
        }

        Check(failures, () =>
        {
            if (settings.IsDeclared("ENTRA_TENANT_ID") && env.IsSet("ENTRA_TENANT_ID"))
            {
                settings.RequireGuid("ENTRA_TENANT_ID");
            }
        });

        if (failures.Count > 0)
        {
            throw PrerequisiteException.Aggregate(failures);
        }
    }

    public static async Task VerifyIssuerAsync(AutomationSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var baseUrl = settings.IdsBaseUrl;
        var discovery = new Uri(baseUrl, ".well-known/openid-configuration");
        string? issuer = null;
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(Math.Max(1, settings.Automation.HttpTimeoutSeconds)) };
            using var response = await http.GetAsync(discovery, cancellationToken);
            if (response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadAsStringAsync(cancellationToken);
                using var document = JsonDocument.Parse(body);
                if (document.RootElement.ValueKind == JsonValueKind.Object
                    && document.RootElement.TryGetProperty("issuer", out var element)
                    && element.ValueKind == JsonValueKind.String)
                {
                    issuer = element.GetString();
                }
            }
            else
            {
                TestContext.Progress.WriteLine($"issuer check: discovery returned HTTP {(int)response.StatusCode}");
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            TestContext.Progress.WriteLine($"issuer check failed: {ex.GetType().Name}");
        }

        if (issuer is null
            || !string.Equals(issuer.TrimEnd('/'), baseUrl.AbsoluteUri.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
        {
            throw new PrerequisiteException(PrerequisiteCodes.Issuer, "IDS_BASE_URL");
        }
    }

    public static async Task VerifyChromiumAsync(bool headless)
    {
        try
        {
            using var playwright = await Microsoft.Playwright.Playwright.CreateAsync();
            await using var browser = await playwright.Chromium.LaunchAsync(
                new Microsoft.Playwright.BrowserTypeLaunchOptions { Headless = headless });
            await browser.CloseAsync();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            TestContext.Progress.WriteLine($"chromium check failed: {ex.GetType().Name}");
            throw new PrerequisiteException(PrerequisiteCodes.Browser, ChromiumSymbol, BrowserInstallGuidance);
        }
    }

    /// <summary>Class-scoped presence check for [OneTimeSetUp]. Fails with codes and never produces a skip outcome.</summary>
    public static void RequireClassInputs(AutomationSettings s, params string[] symbols)
    {
        ArgumentNullException.ThrowIfNull(s);
        var codes = new List<string>();
        foreach (var symbol in symbols)
        {
            if (!s.IsDeclared(symbol))
            {
                codes.Add(PrerequisiteCodes.Undeclared + ":" + symbol);
            }
            else if (s.Optional(symbol) is null)
            {
                codes.Add(PrerequisiteCodes.Missing + ":" + symbol);
            }
        }

        FailIfAny(codes);
    }

    /// <summary>Class-scoped positive integer check for [OneTimeSetUp]. Fails with codes and never produces a skip outcome.</summary>
    public static void RequireClassPositiveInts(AutomationSettings s, params string[] symbols)
    {
        ArgumentNullException.ThrowIfNull(s);
        var codes = new List<string>();
        foreach (var symbol in symbols)
        {
            if (!s.IsDeclared(symbol))
            {
                codes.Add(PrerequisiteCodes.Undeclared + ":" + symbol);
                continue;
            }

            var raw = s.Optional(symbol);
            if (raw is null)
            {
                codes.Add(PrerequisiteCodes.Missing + ":" + symbol);
            }
            else if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) || value <= 0)
            {
                codes.Add(PrerequisiteCodes.Invalid + ":" + symbol);
            }
        }

        FailIfAny(codes);
    }

    /// <summary>Class-scoped bounded integer for [OneTimeSetUp]. Returns the value or fails with codes.</summary>
    public static int RequireClassInt(AutomationSettings s, string symbol, int min, int max)
    {
        ArgumentNullException.ThrowIfNull(s);
        if (!s.IsDeclared(symbol))
        {
            throw ClassFailure(PrerequisiteCodes.Undeclared + ":" + symbol);
        }

        var raw = s.Optional(symbol);
        if (raw is null)
        {
            throw ClassFailure(PrerequisiteCodes.Missing + ":" + symbol);
        }

        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) || value < min || value > max)
        {
            throw ClassFailure($"{PrerequisiteCodes.Invalid}:{symbol} (allowed {min}..{max})");
        }

        return value;
    }

    public static int ConfigPropagationMaxSeconds(AutomationSettings s) =>
        RequireClassInt(s, "CONFIG_PROPAGATION_MAX_SECONDS", 1, 300);

    public static int SecretMaxValidityYears(AutomationSettings s) =>
        RequireClassInt(s, "ADMIN_SECRET_MAX_VALIDITY_YEARS", 1, 99);

    private static void Check(List<PrerequisiteException> failures, Action check)
    {
        try
        {
            check();
        }
        catch (PrerequisiteException ex)
        {
            failures.Add(ex);
        }
    }

    private static void FailIfAny(List<string> codes)
    {
        if (codes.Count > 0)
        {
            throw ClassFailure(string.Join("; ", codes));
        }
    }

    private static Exception ClassFailure(string message)
    {
        Assert.Fail(message);
        return new InvalidOperationException(message);
    }
}

/// <summary>
/// Base for per-namespace suite set-up fixtures. Derived classes add the set-up fixture attribute and name their suite.
/// Missing or invalid prerequisites fail the suite with codes; they never turn into skip outcomes.
/// </summary>
public abstract class SuiteSetUpFixtureBase
{
    private static readonly ConcurrentDictionary<string, AutomationSettings> SettingsBySuite = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, SuiteDefinition> SuitesByName = new(StringComparer.Ordinal);
    private static readonly JsonSerializerOptions IndentedJson = new() { WriteIndented = true };

    /// <summary>Must be one of the Categories suite constants.</summary>
    protected abstract string SuiteName { get; }

    public static AutomationSettings Settings(string suite)
    {
        if (SettingsBySuite.TryGetValue(suite, out var settings))
        {
            return settings;
        }

        Assert.Fail($"suite not initialised: {suite}");
        throw new InvalidOperationException($"suite not initialised: {suite}");
    }

    public static SuiteDefinition Suite(string suite)
    {
        if (SuitesByName.TryGetValue(suite, out var definition))
        {
            return definition;
        }

        Assert.Fail($"suite not initialised: {suite}");
        throw new InvalidOperationException($"suite not initialised: {suite}");
    }

    [OneTimeSetUp]
    public async Task VerifySuitePrerequisitesAsync()
    {
        var name = SuiteName;
        var manifest = SuiteManifest.Load();
        if (!Categories.IsSuiteName(name) || !manifest.TryGet(name, out var suite))
        {
            Assert.Fail($"{PrerequisiteCodes.Suite}:{name}");
            return;
        }

        var settings = AutomationSettings.Load(EnvironmentSnapshot.FromProcess(), manifest, suite);
        try
        {
            PrerequisiteGuard.Validate(suite, manifest, settings);
            await PrerequisiteGuard.VerifyIssuerAsync(settings);
            if (suite.RequiresBrowser)
            {
                await PrerequisiteGuard.VerifyChromiumAsync(settings.Automation.Browser.Headless);
            }
        }
        catch (PrerequisiteException ex)
        {
            ReportFailure(name, ex, settings);
            return;
        }

        SettingsBySuite[name] = settings;
        SuitesByName[name] = suite;
        await OnPrerequisitesVerifiedAsync(settings, suite);
    }

    [OneTimeTearDown]
    public virtual Task SuiteTearDownAsync() => Task.CompletedTask;

    protected virtual Task OnPrerequisitesVerifiedAsync(AutomationSettings settings, SuiteDefinition suite) => Task.CompletedTask;

    private static void ReportFailure(string suiteName, PrerequisiteException ex, AutomationSettings settings)
    {
        var payload = JsonSerializer.Serialize(new { suite = suiteName, codes = ex.Codes }, IndentedJson);
        DiagnosticsSink.WriteSuiteFile(suiteName, "missing-prerequisites.json", payload, settings.Automation.Diagnostics);
        var message = string.Join("; ", ex.Codes);
        if (ex.Guidance is not null)
        {
            TestContext.Progress.WriteLine(ex.Guidance);
            message += " | " + ex.Guidance;
        }

        Assert.Fail(message);
    }
}
