using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;

namespace IdentityServer.Automation.Shared;

/// <summary>
/// Immutable copy of environment variables. <see cref="FromProcess"/> is the only process-environment reader in the solution.
/// </summary>
public sealed class EnvironmentSnapshot
{
    private readonly Dictionary<string, string?> _values;

    private EnvironmentSnapshot(Dictionary<string, string?> values) => _values = values;

    public static EnvironmentSnapshot FromProcess()
    {
        var values = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is string key)
            {
                values[key] = entry.Value as string;
            }
        }

        return new EnvironmentSnapshot(values);
    }

    public static EnvironmentSnapshot From(IReadOnlyDictionary<string, string?> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        var copy = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var pair in values)
        {
            copy[pair.Key] = pair.Value;
        }

        return new EnvironmentSnapshot(copy);
    }

    public string? Get(string name)
    {
        if (string.IsNullOrEmpty(name) || !_values.TryGetValue(name, out var raw) || raw is null)
        {
            return null;
        }

        var trimmed = raw.Trim();
        return trimmed.Length == 0 ? null : trimmed;
    }

    public bool IsSet(string name) => Get(name) is not null;

    public bool IsTrue(string name) => string.Equals(Get(name), "true", StringComparison.OrdinalIgnoreCase);

    public override string ToString() => $"EnvironmentSnapshot({_values.Count} entries)";
}

public static class Categories
{
    public const string EnvironmentFree = "EnvironmentFree";
    public const string Deployed = "Deployed";
    public const string Mutating = "Mutating";
    public const string Browser = "Browser";
    public const string Anonymous = "Anonymous";
    public const string M2M = "M2M";
    public const string TokenExchange = "TokenExchange";
    public const string Introspection = "Introspection";
    public const string UserToken = "UserToken";
    public const string AdminRead = "AdminRead";
    public const string AdminWrite = "AdminWrite";
    public const string Journey = "Journey";

    public static IReadOnlyList<string> SuiteNames { get; } =
        new[] { Anonymous, M2M, TokenExchange, Introspection, UserToken, AdminRead, AdminWrite, Journey };

    public static bool IsSuiteName([NotNullWhen(true)] string? name) =>
        name is not null && SuiteNames.Contains(name, StringComparer.Ordinal);
}

public sealed record SuiteDefinition(
    string Name,
    string Namespace,
    bool RequiresBrowser,
    bool Mutating,
    bool MergeEligible,
    IReadOnlyList<string> Required,
    IReadOnlyList<string> Secrets,
    IReadOnlyList<string> Optional,
    IReadOnlyList<string> ClassScoped);

public sealed class SuiteManifest
{
    public const string FileName = "suites.json";
    private static readonly Regex SymbolPattern = new("^[A-Z][A-Z0-9_]*$", RegexOptions.CultureInvariant);
    private readonly Dictionary<string, SuiteDefinition> _byName;

    private SuiteManifest(
        string project,
        string namespaceRoot,
        IReadOnlyList<string> commonRequired,
        IReadOnlyList<string> commonOptional,
        IReadOnlyList<string> browserOptional,
        IReadOnlyList<SuiteDefinition> suites)
    {
        Project = project;
        NamespaceRoot = namespaceRoot;
        CommonRequired = commonRequired;
        CommonOptional = commonOptional;
        BrowserOptional = browserOptional;
        Suites = suites;
        _byName = suites.ToDictionary(s => s.Name, StringComparer.Ordinal);

        var all = new HashSet<string>(StringComparer.Ordinal);
        all.UnionWith(commonRequired);
        all.UnionWith(commonOptional);
        all.UnionWith(browserOptional);
        var secrets = new HashSet<string>(StringComparer.Ordinal);
        foreach (var suite in suites)
        {
            all.UnionWith(suite.Required);
            all.UnionWith(suite.Secrets);
            all.UnionWith(suite.Optional);
            all.UnionWith(suite.ClassScoped);
            secrets.UnionWith(suite.Secrets);
        }

        AllSymbols = all;
        AllSecrets = secrets;
    }

    public string Project { get; }

    public string NamespaceRoot { get; }

    public IReadOnlyList<string> CommonRequired { get; }

    public IReadOnlyList<string> CommonOptional { get; }

    public IReadOnlyList<string> BrowserOptional { get; }

    public IReadOnlyList<SuiteDefinition> Suites { get; }

    public IReadOnlySet<string> AllSymbols { get; }

    public IReadOnlySet<string> AllSecrets { get; }

    public static SuiteManifest Load(string? path = null)
    {
        var file = Path.GetFullPath(path ?? Path.Combine(AppContext.BaseDirectory, FileName));
        if (!File.Exists(file))
        {
            throw new FileNotFoundException("suite manifest not found", file);
        }

        return Parse(File.ReadAllText(file));
    }

    public static SuiteManifest Parse(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException("suite manifest root must be a JSON object");
        }

        var suitesElement = Property(root, "suites");
        if (suitesElement.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException("suite manifest requires a suites array");
        }

        var suites = new List<SuiteDefinition>();
        foreach (var item in suitesElement.EnumerateArray())
        {
            var name = Text(item, "name");
            if (!Categories.IsSuiteName(name))
            {
                throw new InvalidDataException($"invalid suite name: {name}");
            }

            if (suites.Any(s => string.Equals(s.Name, name, StringComparison.Ordinal)))
            {
                throw new InvalidDataException($"duplicate suite name: {name}");
            }

            suites.Add(new SuiteDefinition(
                name,
                Text(item, "namespace") ?? string.Empty,
                Bool(item, "requiresBrowser"),
                Bool(item, "mutating"),
                Bool(item, "mergeEligible"),
                Symbols(item, "required"),
                Symbols(item, "secrets"),
                Symbols(item, "optional"),
                Symbols(item, "classScoped")));
        }

        var common = Property(root, "common");
        return new SuiteManifest(
            Text(root, "project") ?? string.Empty,
            Text(root, "namespaceRoot") ?? string.Empty,
            Symbols(common, "required"),
            Symbols(common, "optional"),
            Symbols(root, "browserOptional"),
            suites);
    }

    public SuiteDefinition Get(string name) =>
        TryGet(name, out var suite) ? suite : throw new ArgumentException($"unknown suite: {name}");

    public bool TryGet(string? name, [NotNullWhen(true)] out SuiteDefinition? suite)
    {
        if (name is null)
        {
            suite = null;
            return false;
        }

        return _byName.TryGetValue(name, out suite);
    }

    public override string ToString() => $"SuiteManifest({Project}, {Suites.Count} suites)";

    private static JsonElement Property(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : default;

    private static string? Text(JsonElement element, string name)
    {
        var value = Property(element, name);
        return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    private static bool Bool(JsonElement element, string name) => Property(element, name).ValueKind == JsonValueKind.True;

    private static IReadOnlyList<string> Symbols(JsonElement element, string name)
    {
        var value = Property(element, name);
        if (value.ValueKind == JsonValueKind.Undefined || value.ValueKind == JsonValueKind.Null)
        {
            return Array.Empty<string>();
        }

        if (value.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException($"suite manifest property {name} must be an array");
        }

        var symbols = new List<string>();
        foreach (var item in value.EnumerateArray())
        {
            var symbol = item.ValueKind == JsonValueKind.String ? item.GetString() : null;
            if (symbol is null || !SymbolPattern.IsMatch(symbol))
            {
                throw new InvalidDataException($"suite manifest property {name} contains an invalid symbol name");
            }

            if (!symbols.Contains(symbol, StringComparer.Ordinal))
            {
                symbols.Add(symbol);
            }
        }

        return symbols;
    }
}

public sealed class AutomationOptions
{
    public int HttpTimeoutSeconds { get; set; } = 30;

    public int BrowserNavigationTimeoutMs { get; set; } = 45000;

    public int BrowserExpectTimeoutMs { get; set; } = 10000;

    public int LoginTimeoutSeconds { get; set; } = 90;

    public int TokenCacheRefreshSkewSeconds { get; set; } = 300;

    public AutomationDiagnosticsOptions Diagnostics { get; set; } = new();

    public List<string> AlwaysForbiddenTiers { get; set; } = new();

    public AutomationBrowserOptions Browser { get; set; } = new();
}

public sealed class AutomationDiagnosticsOptions
{
    public int MaxBodyBytes { get; set; } = 8192;

    public int MaxExchangesPerTest { get; set; } = 50;

    public string Root { get; set; } = "TestResults/diagnostics";
}

public sealed class AutomationBrowserOptions
{
    public int ViewportWidth { get; set; } = 1280;

    public int ViewportHeight { get; set; } = 800;

    public string Locale { get; set; } = "en-US";

    public bool Headless { get; set; } = true;
}

/// <summary>
/// Run settings for one suite. Inputs are read only through Require, Optional, Flag and the typed Require* accessors,
/// and each accessor rejects a symbol the active suite does not declare in suites.json.
/// There are deliberately no typed per-symbol properties. Values never appear in exception messages, ToString or logs.
/// </summary>
public sealed class AutomationSettings
{
    public const string AppSettingsFileName = "appsettings.automation.json";
    private const string IdsBaseUrlSymbol = "IDS_BASE_URL";
    private const string AdminBaseUrlSymbol = "ADMIN_BASE_URL";
    private const string TargetTierSymbol = "AUTOMATION_TARGET_TIER";
    private const string ForbiddenTiersSymbol = "AUTOMATION_FORBIDDEN_TIERS";
    private const string DataPrefixSymbol = "AUTOMATION_DATA_PREFIX";
    private static readonly Regex DataPrefixPattern = new("^(?=[a-z0-9]{6,12}$)[a-z0-9]*auto[a-z0-9]*$", RegexOptions.CultureInvariant);
    private static readonly string ProcessRunGuid = Guid.NewGuid().ToString("N");
    private static readonly string[] LoopbackHosts = { "localhost", "127.0.0.1", "[::1]" };
    private readonly HashSet<string> _declared;
    private readonly HashSet<string> _secretSymbols;
    private Uri? _idsBaseUrl;
    private Uri? _adminBaseUrl;

    private AutomationSettings(EnvironmentSnapshot env, SuiteManifest manifest, SuiteDefinition? suite, AutomationOptions automation)
    {
        Env = env;
        Manifest = manifest;
        Suite = suite;
        Automation = automation;
        _declared = new HashSet<string>(StringComparer.Ordinal);
        if (suite is null)
        {
            _declared.UnionWith(manifest.AllSymbols);
            _secretSymbols = new HashSet<string>(manifest.AllSecrets, StringComparer.Ordinal);
        }
        else
        {
            _declared.UnionWith(manifest.CommonRequired);
            _declared.UnionWith(manifest.CommonOptional);
            if (suite.RequiresBrowser)
            {
                _declared.UnionWith(manifest.BrowserOptional);
            }

            _declared.UnionWith(suite.Required);
            _declared.UnionWith(suite.Secrets);
            _declared.UnionWith(suite.Optional);
            _declared.UnionWith(suite.ClassScoped);
            _secretSymbols = new HashSet<string>(suite.Secrets, StringComparer.Ordinal);
        }

        foreach (var symbol in _secretSymbols)
        {
            SecretRegistry.Register(env.Get(symbol));
        }

        var runId = env.Get("GITHUB_RUN_ID");
        RunId = runId is null ? ProcessRunGuid : runId + "-" + (env.Get("GITHUB_RUN_ATTEMPT") ?? "1");
    }

    /// <summary>
    /// Raw environment snapshot. Read only GITHUB_RUN_ID, GITHUB_RUN_ATTEMPT, GITHUB_ACTIONS and GITHUB_REF through it.
    /// Test code must not read inputs through Env, because that bypasses the declared-symbol rule.
    /// </summary>
    public EnvironmentSnapshot Env { get; }

    public SuiteManifest Manifest { get; }

    public SuiteDefinition? Suite { get; }

    public IReadOnlySet<string> DeclaredSymbols => _declared;

    public IReadOnlySet<string> SecretSymbols => _secretSymbols;

    public AutomationOptions Automation { get; }

    public string RunId { get; }

    public Uri IdsBaseUrl => _idsBaseUrl ??= RequireBaseUrl(IdsBaseUrlSymbol);

    public Uri AdminBaseUrl => _adminBaseUrl ??= RequireBaseUrl(AdminBaseUrlSymbol);

    public IReadOnlySet<string> ForbiddenTiers
    {
        get
        {
            var tiers = new HashSet<string>(StringComparer.Ordinal);
            foreach (var tier in Automation.AlwaysForbiddenTiers)
            {
                if (!string.IsNullOrWhiteSpace(tier))
                {
                    tiers.Add(tier.Trim().ToUpperInvariant());
                }
            }

            var extra = IsDeclared(ForbiddenTiersSymbol) ? Optional(ForbiddenTiersSymbol) : null;
            if (extra is not null)
            {
                foreach (var tier in extra.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    tiers.Add(tier.ToUpperInvariant());
                }
            }

            return tiers;
        }
    }

    public string TargetTier => Require(TargetTierSymbol).ToUpperInvariant();

    public static AutomationSettings Load(EnvironmentSnapshot env, string? appSettingsPath = null) =>
        Load(env, SuiteManifest.Load(), null, appSettingsPath);

    public static AutomationSettings Load(EnvironmentSnapshot env, SuiteManifest manifest, SuiteDefinition? suite, string? appSettingsPath = null)
    {
        ArgumentNullException.ThrowIfNull(env);
        ArgumentNullException.ThrowIfNull(manifest);
        return new AutomationSettings(env, manifest, suite, LoadOptions(appSettingsPath));
    }

    public static AutomationOptions LoadOptions(string? appSettingsPath = null)
    {
        var path = Path.GetFullPath(appSettingsPath ?? Path.Combine(AppContext.BaseDirectory, AppSettingsFileName));
        if (!File.Exists(path))
        {
            throw new FileNotFoundException("automation settings file not found", path);
        }

        var configuration = new ConfigurationBuilder()
            .AddJsonFile(path, optional: false, reloadOnChange: false)
            .Build();
        var options = new AutomationOptions();
        configuration.GetSection("Automation").Bind(options);
        options.Diagnostics ??= new AutomationDiagnosticsOptions();
        options.Browser ??= new AutomationBrowserOptions();
        options.AlwaysForbiddenTiers ??= new List<string>();
        if (options.AlwaysForbiddenTiers.Count == 0)
        {
            options.AlwaysForbiddenTiers.AddRange(new[] { "PR", "PROD" });
        }

        return options;
    }

    public bool IsDeclared(string? symbol) => symbol is not null && _declared.Contains(symbol);

    public string Require(string symbol)
    {
        EnsureDeclared(symbol);
        return Env.Get(symbol) ?? throw new PrerequisiteException(PrerequisiteCodes.Missing, symbol);
    }

    public string? Optional(string symbol)
    {
        EnsureDeclared(symbol);
        return Env.Get(symbol);
    }

    public bool Flag(string symbol)
    {
        EnsureDeclared(symbol);
        return Env.IsTrue(symbol);
    }

    public Uri RequireBaseUrl(string symbol)
    {
        var raw = Require(symbol);
        if (raw.IndexOfAny(new[] { '?', '#', '@' }) >= 0
            || !Uri.TryCreate(raw, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps
            || uri.UserInfo.Length > 0
            || uri.Query.Length > 0
            || uri.Fragment.Length > 0
            || (uri.AbsolutePath.Length > 0 && uri.AbsolutePath != "/"))
        {
            throw Invalid(symbol);
        }

        return new Uri(uri.GetLeftPart(UriPartial.Authority) + "/", UriKind.Absolute);
    }

    public Uri RequireUriUnder(string symbol, params Uri[] bases)
    {
        ArgumentNullException.ThrowIfNull(bases);
        if (bases.Length == 0)
        {
            throw new ArgumentException("at least one base URI is required", nameof(bases));
        }

        var raw = Require(symbol);
        if (raw.Contains('#') || !Uri.TryCreate(raw, UriKind.Absolute, out var uri) || uri.UserInfo.Length > 0)
        {
            throw Invalid(symbol);
        }

        foreach (var root in bases)
        {
            if (root is not null && IsUnder(uri, root))
            {
                return uri;
            }
        }

        throw Invalid(symbol);
    }

    public Uri RequireRedirectHost(string symbol)
    {
        var raw = Require(symbol);
        if (raw.Contains('#')
            || !Uri.TryCreate(raw, UriKind.Absolute, out var uri)
            || uri.UserInfo.Length > 0
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            throw Invalid(symbol);
        }

        if (LoopbackHosts.Contains(uri.Host, StringComparer.OrdinalIgnoreCase))
        {
            return uri;
        }

        if (uri.Scheme == Uri.UriSchemeHttps && (SameHost(uri, IdsBaseUrl) || SameHost(uri, AdminBaseUrl)))
        {
            return uri;
        }

        throw Invalid(symbol);
    }

    public int RequirePositiveInt(string symbol)
    {
        var value = ParseInt(symbol);
        return value > 0 ? value : throw Invalid(symbol);
    }

    public int RequireIntInRange(string symbol, int min, int max)
    {
        var value = ParseInt(symbol);
        return value >= min && value <= max ? value : throw Invalid(symbol);
    }

    public string RequireDataPrefix()
    {
        var value = Require(DataPrefixSymbol);
        return DataPrefixPattern.IsMatch(value) ? value : throw Invalid(DataPrefixSymbol);
    }

    public Guid RequireGuid(string symbol) =>
        Guid.TryParse(Require(symbol), out var value) ? value : throw Invalid(symbol);

    public override string ToString() =>
        $"AutomationSettings(suite={Suite?.Name ?? "<support>"}, declared={_declared.Count})";

    private void EnsureDeclared(string symbol)
    {
        if (string.IsNullOrWhiteSpace(symbol) || !_declared.Contains(symbol))
        {
            throw new PrerequisiteException(PrerequisiteCodes.Undeclared, symbol ?? string.Empty);
        }
    }

    private int ParseInt(string symbol)
    {
        var raw = Require(symbol);
        return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : throw Invalid(symbol);
    }

    private static PrerequisiteException Invalid(string symbol) => new(PrerequisiteCodes.Invalid, symbol);

    private static bool SameHost(Uri candidate, Uri root) =>
        string.Equals(candidate.IdnHost, root.IdnHost, StringComparison.OrdinalIgnoreCase);

    private static bool IsUnder(Uri candidate, Uri root)
    {
        if (!string.Equals(candidate.Scheme, root.Scheme, StringComparison.OrdinalIgnoreCase)
            || !SameHost(candidate, root)
            || candidate.Port != root.Port)
        {
            return false;
        }

        var basePath = root.AbsolutePath.EndsWith('/') ? root.AbsolutePath : root.AbsolutePath + "/";
        var path = candidate.AbsolutePath;
        return path.StartsWith(basePath, StringComparison.Ordinal) || string.Equals(path + "/", basePath, StringComparison.Ordinal);
    }
}
