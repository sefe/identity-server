using System.Collections.Concurrent;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using NUnit.Framework;

namespace IdentityServer.Automation.Shared;

/// <summary>Process-wide registry of secret values that must never reach diagnostics, logs or assertion output.</summary>
public static class SecretRegistry
{
    private const int MinimumLength = 4;
    private static readonly object Gate = new();
    private static readonly HashSet<string> Values = new(StringComparer.Ordinal);
    private static string[] _snapshot = Array.Empty<string>();

    public static void Register(string? value)
    {
        if (value is null || value.Length < MinimumLength)
        {
            return;
        }

        lock (Gate)
        {
            var changed = Values.Add(value);
            var escaped = Uri.EscapeDataString(value);
            if (escaped.Length >= MinimumLength)
            {
                changed |= Values.Add(escaped);
            }

            if (changed)
            {
                Volatile.Write(ref _snapshot, Values.OrderByDescending(v => v.Length).ThenBy(v => v, StringComparer.Ordinal).ToArray());
            }
        }
    }

    public static IReadOnlyList<string> Snapshot() => Volatile.Read(ref _snapshot);

    public static void Clear()
    {
        lock (Gate)
        {
            Values.Clear();
            Volatile.Write(ref _snapshot, Array.Empty<string>());
        }
    }
}

public static class Redactor
{
    public const string Mask = "***";
    public const string TruncatedMarker = "[truncated]";

    public static readonly Regex JwtPattern = new(
        "eyJ[A-Za-z0-9_-]{4,}[.][A-Za-z0-9_-]{4,}[.][A-Za-z0-9_-]*(?:[.][A-Za-z0-9_-]*){0,2}",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static readonly IReadOnlySet<string> SensitiveNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "authorization",
        "proxy-authorization",
        "cookie",
        "set-cookie",
        "x-api-key",
        "api-key",
        "apikey",
        "client_secret",
        "secret",
        "password",
        "username",
        "access_token",
        "refresh_token",
        "id_token",
        "token",
        "subject_token",
        "actor_token",
        "code",
        "code_verifier",
        "assertion",
        "client_assertion",
    };

    private static readonly JsonSerializerOptions CompactJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static bool IsSensitiveName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        var trimmed = name.Trim();
        return SensitiveNames.Contains(trimmed)
            || trimmed.Contains("secret", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("password", StringComparison.OrdinalIgnoreCase)
            || trimmed.EndsWith("token", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("apikey", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("api_key", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("api-key", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Masks registered secret values and JWT-shaped strings. Every other Redact* method applies this last.</summary>
    public static string RedactText(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text ?? string.Empty;
        }

        var result = text;
        foreach (var secret in SecretRegistry.Snapshot())
        {
            result = result.Replace(secret, Mask, StringComparison.Ordinal);
        }

        return JwtPattern.Replace(result, Mask);
    }

    public static string RedactHeaders(IEnumerable<KeyValuePair<string, IEnumerable<string>>>? headers)
    {
        if (headers is null)
        {
            return string.Empty;
        }

        var builder = new StringBuilder();
        foreach (var header in headers)
        {
            var joined = string.Join(", ", header.Value);
            var value = IsSensitiveName(header.Key)
                ? Mask
                : IsLocationHeader(header.Key) ? RedactUrlCore(joined) : joined;
            builder.Append(header.Key).Append(": ").Append(value).Append('\n');
        }

        return RedactText(builder.ToString());
    }

    public static string RedactForm(string? form) =>
        string.IsNullOrEmpty(form) ? form ?? string.Empty : RedactText(RedactPairs(form));

    public static string RedactUrl(string? url) =>
        string.IsNullOrEmpty(url) ? url ?? string.Empty : RedactText(RedactUrlCore(url));

    public static string RedactUrl(Uri? uri) => RedactUrl(uri?.OriginalString);

    public static string RedactJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return json ?? string.Empty;
        }

        JsonNode? node;
        try
        {
            node = JsonNode.Parse(json);
        }
        catch (JsonException)
        {
            return RedactText(json);
        }

        if (node is null)
        {
            return RedactText(json);
        }

        if (node is JsonValue rootValue)
        {
            var replacement = ScrubValue(rootValue, mask: false);
            return RedactText((replacement ?? rootValue).ToJsonString(CompactJson));
        }

        ScrubContainer(node, secretContext: false);
        return RedactText(node.ToJsonString(CompactJson));
    }

    public static string Truncate(string? text, int maxBytes)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text ?? string.Empty;
        }

        if (maxBytes <= 0)
        {
            return TruncatedMarker;
        }

        var bytes = Encoding.UTF8.GetBytes(text);
        if (bytes.Length <= maxBytes)
        {
            return text;
        }

        var cut = maxBytes;
        while (cut > 0 && (bytes[cut] & 0xC0) == 0x80)
        {
            cut--;
        }

        return Encoding.UTF8.GetString(bytes, 0, cut) + "\n" + TruncatedMarker;
    }

    private static bool IsLocationHeader(string name) =>
        string.Equals(name, "Location", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "Content-Location", StringComparison.OrdinalIgnoreCase);

    private static string RedactUrlCore(string url)
    {
        var fragmentIndex = url.IndexOf('#');
        var fragment = fragmentIndex >= 0 ? url[(fragmentIndex + 1)..] : null;
        var beforeFragment = fragmentIndex >= 0 ? url[..fragmentIndex] : url;
        var queryIndex = beforeFragment.IndexOf('?');
        var query = queryIndex >= 0 ? beforeFragment[(queryIndex + 1)..] : null;
        var target = queryIndex >= 0 ? beforeFragment[..queryIndex] : beforeFragment;

        var schemeIndex = target.IndexOf("://", StringComparison.Ordinal);
        if (schemeIndex >= 0)
        {
            var authorityStart = schemeIndex + 3;
            var pathStart = target.IndexOf('/', authorityStart);
            var authorityEnd = pathStart >= 0 ? pathStart : target.Length;
            var authority = target[authorityStart..authorityEnd];
            var at = authority.LastIndexOf('@');
            if (at >= 0)
            {
                target = target[..authorityStart] + Mask + authority[at..] + target[authorityEnd..];
            }
        }

        var builder = new StringBuilder(target);
        if (query is not null)
        {
            builder.Append('?').Append(RedactPairs(query));
        }

        if (fragment is not null)
        {
            builder.Append('#').Append(fragment.Contains('=') ? RedactPairs(fragment) : fragment);
        }

        return builder.ToString();
    }

    private static string RedactPairs(string pairs)
    {
        var parts = pairs.Split('&');
        for (var i = 0; i < parts.Length; i++)
        {
            var separator = parts[i].IndexOf('=');
            if (separator <= 0)
            {
                continue;
            }

            var name = DecodeComponent(parts[i][..separator]);
            if (IsSensitiveName(name))
            {
                parts[i] = parts[i][..separator] + "=" + Mask;
            }
        }

        return string.Join('&', parts);
    }

    private static string DecodeComponent(string value)
    {
        try
        {
            return Uri.UnescapeDataString(value.Replace('+', ' '));
        }
        catch (UriFormatException)
        {
            return value;
        }
    }

    private static void ScrubContainer(JsonNode node, bool secretContext)
    {
        if (node is JsonObject obj)
        {
            var secretObject = secretContext || LooksLikeSecretObject(obj);
            foreach (var key in obj.Select(property => property.Key).ToList())
            {
                var child = obj[key];
                if (child is null)
                {
                    continue;
                }

                if (child is JsonValue value)
                {
                    var mask = IsSensitiveName(key) || (secretObject && string.Equals(key, "value", StringComparison.OrdinalIgnoreCase));
                    var replacement = ScrubValue(value, mask);
                    if (replacement is not null)
                    {
                        obj[key] = replacement;
                    }
                }
                else
                {
                    ScrubContainer(child, secretObject || IsSensitiveName(key));
                }
            }
        }
        else if (node is JsonArray array)
        {
            for (var i = 0; i < array.Count; i++)
            {
                var item = array[i];
                if (item is JsonValue value)
                {
                    var replacement = ScrubValue(value, secretContext);
                    if (replacement is not null)
                    {
                        array[i] = replacement;
                    }
                }
                else if (item is not null)
                {
                    ScrubContainer(item, secretContext);
                }
            }
        }
    }

    private static JsonValue? ScrubValue(JsonValue value, bool mask)
    {
        if (mask)
        {
            return JsonValue.Create(Mask);
        }

        if (value.TryGetValue<string>(out var text))
        {
            var redacted = RedactText(text);
            return string.Equals(redacted, text, StringComparison.Ordinal) ? null : JsonValue.Create(redacted);
        }

        return null;
    }

    private static bool LooksLikeSecretObject(JsonObject obj) =>
        obj.TryGetPropertyValue("type", out var type)
        && type is JsonValue typeValue
        && typeValue.TryGetValue<string>(out var typeText)
        && typeText.Contains("secret", StringComparison.OrdinalIgnoreCase);
}

/// <summary>Per-test diagnostics directory. Text output is always redacted; IO failures are reported to TestContext.Progress.</summary>
public sealed class DiagnosticsSink
{
    private const string DefaultRoot = "TestResults/diagnostics";
    private static readonly ConcurrentDictionary<string, DiagnosticsSink> Sinks = new(StringComparer.Ordinal);
    private static readonly Lazy<string> ProjectDirectory = new(DiscoverProjectDirectory);
    private static readonly UTF8Encoding Utf8NoBom = new(false);
    private readonly object _gate = new();
    private readonly Dictionary<string, long> _appendedBytes = new(StringComparer.Ordinal);
    private readonly HashSet<string> _truncatedFiles = new(StringComparer.Ordinal);
    private int _exchangeCount;
    private int _exchangeCapNoted;
    private bool _directoryCreated;

    private DiagnosticsSink(string directoryPath, AutomationDiagnosticsOptions options)
    {
        DirectoryPath = directoryPath;
        Options = options;
    }

    public string DirectoryPath { get; }

    public AutomationDiagnosticsOptions Options { get; }

    public int ExchangeCount => Volatile.Read(ref _exchangeCount);

    public static DiagnosticsSink ForCurrentTest(AutomationSettings? settings = null)
    {
        var test = TestContext.CurrentContext.Test;
        var testId = SafeTestId(test.FullName, test.ID);
        var options = settings?.Automation.Diagnostics ?? new AutomationDiagnosticsOptions();
        return Sinks.GetOrAdd(testId, id => new DiagnosticsSink(Path.Combine(ResolveRoot(options), id), options));
    }

    public static string ResolveRoot(AutomationDiagnosticsOptions? options = null)
    {
        var configured = options?.Root;
        var root = string.IsNullOrWhiteSpace(configured) ? DefaultRoot : configured;
        return Path.IsPathRooted(root)
            ? Path.GetFullPath(root)
            : Path.GetFullPath(Path.Combine(ProjectDirectory.Value, root));
    }

    public static string SafeTestId(string? fullName, string? id)
    {
        var name = Sanitize(Redactor.RedactText(fullName ?? "unknown-test"));
        if (name.Length > 100)
        {
            name = name[^100..];
        }

        return name + "-" + Sanitize(string.IsNullOrWhiteSpace(id) ? "0" : id);
    }

    public static string SafeName(string? name)
    {
        var safe = Sanitize(name ?? string.Empty);
        return safe.Length > 120 ? safe[..120] : safe;
    }

    public static string? WriteSuiteFile(string suite, string name, string content, AutomationDiagnosticsOptions? options = null)
    {
        try
        {
            var directory = Path.Combine(ResolveRoot(options), "_suite-" + SafeName(suite));
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, SafeName(name));
            File.WriteAllText(path, Redactor.RedactText(content), Utf8NoBom);
            return path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ReportFailure(ex);
            return null;
        }
    }

    public bool TryRecordExchange(string label, string content)
    {
        var number = Interlocked.Increment(ref _exchangeCount);
        if (number > Options.MaxExchangesPerTest)
        {
            if (Interlocked.Exchange(ref _exchangeCapNoted, 1) == 0)
            {
                WriteFile("exchanges-capped.txt", $"exchange cap of {Options.MaxExchangesPerTest} reached; later exchanges were not recorded");
            }

            return false;
        }

        var body = Redactor.Truncate(Redactor.RedactText(content), Options.MaxBodyBytes);
        return WriteFile($"exchange-{number:D3}-{label}.txt", body) is not null;
    }

    public string? WriteFile(string name, string content)
    {
        var path = Path.Combine(DirectoryPath, SafeName(name));
        var redacted = Redactor.RedactText(content);
        lock (_gate)
        {
            try
            {
                EnsureDirectory();
                File.WriteAllText(path, redacted, Utf8NoBom);
                return path;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ReportFailure(ex);
                return null;
            }
        }
    }

    public string? WriteBytes(string name, byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        var path = Path.Combine(DirectoryPath, SafeName(name));
        lock (_gate)
        {
            try
            {
                EnsureDirectory();
                File.WriteAllBytes(path, bytes);
                return path;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ReportFailure(ex);
                return null;
            }
        }
    }

    /// <summary>Appends one redacted line, for example to steps.txt. Stops at Diagnostics.MaxBodyBytes per file with one truncation marker.</summary>
    public void AppendLine(string name, string line)
    {
        var safeName = SafeName(name);
        var text = Redactor.RedactText(line) + "\n";
        var path = Path.Combine(DirectoryPath, safeName);
        lock (_gate)
        {
            if (_truncatedFiles.Contains(safeName))
            {
                return;
            }

            try
            {
                EnsureDirectory();
                var used = _appendedBytes.GetValueOrDefault(safeName);
                var size = Utf8NoBom.GetByteCount(text);
                if (used + size > Options.MaxBodyBytes)
                {
                    File.AppendAllText(path, Redactor.TruncatedMarker + "\n", Utf8NoBom);
                    _truncatedFiles.Add(safeName);
                    return;
                }

                File.AppendAllText(path, text, Utf8NoBom);
                _appendedBytes[safeName] = used + size;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ReportFailure(ex);
            }
        }
    }

    private void EnsureDirectory()
    {
        if (_directoryCreated)
        {
            return;
        }

        Directory.CreateDirectory(DirectoryPath);
        _directoryCreated = true;
    }

    private static string Sanitize(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            builder.Append(char.IsAsciiLetterOrDigit(ch) || ch is '.' or '-' or '_' ? ch : '_');
        }

        var safe = builder.ToString().Trim('.');
        return safe.Length == 0 ? "unnamed" : safe;
    }

    private static void ReportFailure(Exception ex) =>
        TestContext.Progress.WriteLine($"diagnostics write failed: {ex.GetType().Name}");

    private static string DiscoverProjectDirectory()
    {
        try
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            for (var depth = 0; directory is not null && depth < 8; depth++)
            {
                if (directory.EnumerateFiles("*.csproj").Any())
                {
                    return directory.FullName;
                }

                directory = directory.Parent;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            ReportFailure(ex);
        }

        return AppContext.BaseDirectory;
    }
}

/// <summary>
/// Leak-proof assertions about secret exposure.
/// Rule enforced by the README and SourceGuardTests: never pass a secret, an access or ID token, page content or a response body
/// as the actual or expected value of an NUnit constraint (Is.EqualTo, Does.Contain, Does.Not.Contain, Does.Match, Has.Member),
/// and never interpolate one into an assertion message. Assert boolean projections, lengths or counts instead, and put only
/// routes, statuses and Redactor output in messages, because TRX and console output are uploaded unredacted.
/// </summary>
public static class SecretAssert
{
    private const int MaxWhereLength = 200;

    public static void NotExposed(string? text, string secret, string where)
    {
        ArgumentNullException.ThrowIfNull(secret);
        bool exposed = text != null && secret.Length > 0 && text.Contains(secret, StringComparison.Ordinal);
        Assert.That(exposed, Is.False, $"{SafeWhere(where)}: registered secret re-exposed");
    }

    public static void NotExposedAny(string? text, string where)
    {
        var matches = 0;
        if (text != null)
        {
            foreach (var secret in SecretRegistry.Snapshot())
            {
                if (text.Contains(secret, StringComparison.Ordinal))
                {
                    matches++;
                }
            }
        }

        Assert.That(matches, Is.Zero, $"{SafeWhere(where)}: {matches} registered secret value(s) re-exposed");
    }

    public static void NotContainsJwt(string? text, string where)
    {
        bool containsJwt = text != null && Redactor.JwtPattern.IsMatch(text);
        Assert.That(containsJwt, Is.False, $"{SafeWhere(where)}: JWT-shaped value present");
    }

    private static string SafeWhere(string? where)
    {
        var safe = Redactor.RedactText(where ?? string.Empty);
        return safe.Length > MaxWhereLength ? safe[..MaxWhereLength] : safe;
    }
}
