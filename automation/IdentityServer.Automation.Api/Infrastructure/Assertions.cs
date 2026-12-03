using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using IdentityServer.Automation.Shared;
using JsonWebTokenHandler = Microsoft.IdentityModel.JsonWebTokens.JsonWebTokenHandler;

namespace IdentityServer.Automation.Api.Infrastructure;

public sealed record ProblemOptions(bool RequireProblemJson = false, bool RequireInstance = false);

/// <summary>
/// Size-bounded text for assertion messages. Every excerpt passes through Redactor.RedactText before it is truncated.
/// </summary>
public static class DiagnosticText
{
    public const int MaxExcerptBytes = 512;
    private const string TruncatedMarker = "...[truncated]";

    public static string Excerpt(string? text, int maxBytes = MaxExcerptBytes)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var redacted = Redactor.RedactText(text) ?? string.Empty;
        var bytes = Encoding.UTF8.GetBytes(redacted);
        if (bytes.Length <= maxBytes)
        {
            return redacted;
        }

        var cut = Math.Max(0, maxBytes);
        while (cut > 0 && (bytes[cut] & 0xC0) == 0x80)
        {
            cut--;
        }

        return Encoding.UTF8.GetString(bytes, 0, cut) + TruncatedMarker;
    }
}

/// <summary>
/// Read-only view of a compact JWS. Parse is the only entry point. Failure messages never contain token text.
/// </summary>
public sealed class JwtInspector
{
    public const string TxIssuerPrefix = "https://identityserver";
    private const string NotAJwt = "token is not a JWT";
    private readonly string _token;

    private JwtInspector(string token, JsonElement header, JsonElement payload)
    {
        _token = token;
        Header = header;
        Payload = payload;
    }

    public JsonElement Header { get; }

    public JsonElement Payload { get; }

    public string? Issuer => Claim("iss");

    public IReadOnlyList<string> Audiences => Claims("aud");

    public string? FirstAudience
    {
        get
        {
            var audiences = Audiences;
            return audiences.Count > 0 ? audiences[0] : null;
        }
    }

    public string? Subject => Claim("sub");

    public string? Oid => Claim("oid");

    public string? ClientId => Claim("client_id");

    public IReadOnlyList<string> Scopes
    {
        get
        {
            if (!Payload.TryGetProperty("scope", out var scope))
            {
                return Array.Empty<string>();
            }

            if (scope.ValueKind == JsonValueKind.String)
            {
                return (scope.GetString() ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries);
            }

            return Claims("scope");
        }
    }

    public IReadOnlyList<string> Roles => Claims("role");

    public IReadOnlyCollection<string> ClaimNames => Payload.EnumerateObject().Select(p => p.Name).ToArray();

    public JsonElement? Act =>
        Payload.TryGetProperty("act", out var act) && act.ValueKind != JsonValueKind.Null ? (JsonElement?)act.Clone() : null;

    public DateTimeOffset? ExpiresAt => Epoch("exp");

    public DateTimeOffset? IssuedAt => Epoch("iat");

    public string? Alg => HeaderText("alg");

    public string? Kid => HeaderText("kid");

    public string? Typ => HeaderText("typ");

    public static JwtInspector Parse(string token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            throw new AssertionException("token is empty");
        }

        var trimmed = token.Trim();
        var parts = trimmed.Split('.');
        if (parts.Length != 3 || parts[0].Length == 0 || parts[1].Length == 0)
        {
            throw new AssertionException(NotAJwt);
        }

        var header = DecodeObject(parts[0]);
        var payload = DecodeObject(parts[1]);
        if (header is null || payload is null)
        {
            throw new AssertionException(NotAJwt);
        }

        return new JwtInspector(trimmed, header.Value, payload.Value);
    }

    public string? Claim(string name)
    {
        var values = Claims(name);
        return values.Count > 0 ? values[0] : null;
    }

    public IReadOnlyList<string> Claims(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (!Payload.TryGetProperty(name, out var value))
        {
            return Array.Empty<string>();
        }

        return value.ValueKind switch
        {
            JsonValueKind.Null or JsonValueKind.Undefined => Array.Empty<string>(),
            JsonValueKind.Array => value.EnumerateArray().Select(ElementText).ToArray(),
            _ => new[] { ElementText(value) },
        };
    }

    /// <summary>
    /// Validates the signature against the keys published at <paramref name="jwksUri"/> and the issuer.
    /// Audience and lifetime are deliberately not validated, so the result isolates signature and issuer.
    /// </summary>
    public async Task<bool> ValidateSignatureAsync(Uri jwksUri, string expectedIssuer, HttpClient http, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(jwksUri);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedIssuer);
        ArgumentNullException.ThrowIfNull(http);

        using var response = await http.GetAsync(jwksUri, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new AssertionException($"JWKS request returned status {(int)response.StatusCode}");
        }

        var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        Microsoft.IdentityModel.Tokens.JsonWebKeySet keySet;
        try
        {
            keySet = new Microsoft.IdentityModel.Tokens.JsonWebKeySet(json);
        }
        catch (Exception ex) when (ex is ArgumentException or JsonException or FormatException)
        {
            throw new AssertionException("JWKS response is not a valid key set");
        }

        var parameters = new Microsoft.IdentityModel.Tokens.TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = expectedIssuer,
            ValidateAudience = false,
            ValidateLifetime = false,
            ValidateIssuerSigningKey = true,
            RequireSignedTokens = true,
            TryAllIssuerSigningKeys = true,
            IssuerSigningKeys = keySet.GetSigningKeys(),
        };

        var result = await new JsonWebTokenHandler().ValidateTokenAsync(_token, parameters).ConfigureAwait(false);
        return result.IsValid;
    }

    public static void AssertTxIssuerPrecondition(JwtInspector t)
    {
        ArgumentNullException.ThrowIfNull(t);
        var issuer = t.Issuer;
        if (issuer is null || !issuer.StartsWith(TxIssuerPrefix, StringComparison.Ordinal))
        {
            throw new AssertionException("TX-ISSUER-PREFIX");
        }
    }

    public static void AssertFirstAudienceExactly(JwtInspector t, string expected)
    {
        ArgumentNullException.ThrowIfNull(t);
        ArgumentNullException.ThrowIfNull(expected);
        var first = t.FirstAudience;
        if (!string.Equals(first, expected, StringComparison.Ordinal))
        {
            throw new AssertionException(
                $"first audience mismatch: expected '{DiagnosticText.Excerpt(expected)}', observed '{DiagnosticText.Excerpt(first)}' ({t.Audiences.Count} audience values)");
        }
    }

    public static string BuildUnsigned(IDictionary<string, object> claims)
    {
        ArgumentNullException.ThrowIfNull(claims);
        var header = JsonSerializer.SerializeToUtf8Bytes(new { alg = "none", typ = "JWT" });
        var payload = JsonSerializer.SerializeToUtf8Bytes(claims);
        return Base64UrlEncode(header) + "." + Base64UrlEncode(payload) + ".";
    }

    public static string TamperSignature(string jwt)
    {
        var parts = jwt is null ? Array.Empty<string>() : jwt.Trim().Split('.');
        if (parts.Length != 3)
        {
            throw new AssertionException(NotAJwt);
        }

        var signature = parts[2];
        if (signature.Length == 0)
        {
            throw new AssertionException("token has no signature");
        }

        var replacement = signature[0] == 'A' ? 'B' : 'A';
        return parts[0] + "." + parts[1] + "." + replacement + signature[1..];
    }

    public override string ToString() => $"JwtInspector(alg={Alg ?? "unknown"}, claims={ClaimNames.Count})";

    internal static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    internal static byte[] Base64UrlDecode(string segment)
    {
        var text = segment.Replace('-', '+').Replace('_', '/');
        switch (text.Length % 4)
        {
            case 2:
                text += "==";
                break;
            case 3:
                text += "=";
                break;
            case 1:
                throw new FormatException("invalid base64url length");
        }

        return Convert.FromBase64String(text);
    }

    private static JsonElement? DecodeObject(string segment)
    {
        try
        {
            using var document = JsonDocument.Parse(Encoding.UTF8.GetString(Base64UrlDecode(segment)));
            return document.RootElement.ValueKind == JsonValueKind.Object ? (JsonElement?)document.RootElement.Clone() : null;
        }
        catch (Exception ex) when (ex is FormatException or JsonException or ArgumentException or DecoderFallbackException)
        {
            return null;
        }
    }

    private static string ElementText(JsonElement element) =>
        element.ValueKind == JsonValueKind.String ? element.GetString() ?? string.Empty : element.GetRawText();

    private string? HeaderText(string name) =>
        Header.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private DateTimeOffset? Epoch(string name)
    {
        if (!Payload.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Number)
        {
            return null;
        }

        if (value.TryGetInt64(out var seconds))
        {
            return DateTimeOffset.FromUnixTimeSeconds(seconds);
        }

        return DateTimeOffset.FromUnixTimeSeconds((long)Math.Floor(value.GetDouble()));
    }
}

/// <summary>
/// Exact ProblemDetails and OAuth error assertions. Messages carry only the status, the error code or title,
/// and a redacted excerpt of at most 512 bytes.
/// </summary>
public static class ProblemDetailsAssert
{
    public const string ProblemJson = "application/problem+json";
    public const string Json = "application/json";

    private static readonly (string Label, Regex Pattern)[] InternalPatterns =
    {
        ("stack frame", Pattern(@"\bat [A-Za-z_][\w.`<>]*\.[\w`<>]+\(")),
        ("exception type", Pattern(@"\b(?:System|Microsoft|IdentityServer|Duende)\.[\w.]*Exception\b")),
        ("data access error", Pattern(@"\b(?:SqlException|DbUpdateException|SqlClient)\b")),
        ("connection string", Pattern(@"(?i)\b(?:Server|Data Source|Initial Catalog|Integrated Security|TrustServerCertificate)\s*=\s*[^;\s]")),
        ("stack trace member", Pattern("(?i)\"(?:stackTrace|innerException)\"\\s*:")),
        ("source path", Pattern(@"(?:[A-Za-z]:\\|/src/)[\w\\/.-]+\.cs\b")),
    };

    public static class Titles
    {
        public const string AlreadyExists = "Entity already exists";
        public const string Invalid = "Entity is invalid";
        public const string Unauthorized = "The user is not authorized to access the requested entity.";
        public const string ImportInvalid = "The import data is invalid.";
        public const string InternalError = "Internal Server Error";
        public const string ValidationFailed = "One or more validation errors occurred.";
    }

    public static async Task<JsonElement> AssertProblemAsync(HttpResponseMessage r, HttpStatusCode status, string title, ProblemOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(r);
        ArgumentNullException.ThrowIfNull(title);
        var opts = options ?? new ProblemOptions();
        var code = (int)r.StatusCode;
        var body = await ReadBodyAsync(r).ConfigureAwait(false);
        if (r.StatusCode != status)
        {
            throw Fail($"expected status {(int)status}, got {code}; body: {DiagnosticText.Excerpt(body)}");
        }

        var media = r.Content.Headers.ContentType?.MediaType;
        if (opts.RequireProblemJson)
        {
            if (!IsMedia(media, ProblemJson))
            {
                throw Fail($"status {code}: expected media type {ProblemJson}, got {media ?? "none"}");
            }
        }
        else
        {
            if (!IsMedia(media, ProblemJson) && !IsMedia(media, Json))
            {
                throw Fail($"status {code}: expected media type {ProblemJson} or {Json}, got {media ?? "none"}");
            }

            RecordProblemMediaType(code, media);
        }

        var root = ParseJson(body, code);
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw Fail($"status {code}: problem body is not a JSON object; body: {DiagnosticText.Excerpt(body)}");
        }

        var observedTitle = root.TryGetProperty("title", out var titleElement) && titleElement.ValueKind == JsonValueKind.String
            ? titleElement.GetString()
            : null;
        if (!string.Equals(observedTitle, title, StringComparison.Ordinal))
        {
            throw Fail($"status {code}: expected problem title '{title}'; body: {DiagnosticText.Excerpt(body)}");
        }

        var statusMatches = root.TryGetProperty("status", out var statusElement)
            && statusElement.ValueKind == JsonValueKind.Number
            && statusElement.TryGetInt32(out var statusValue)
            && statusValue == (int)status;
        if (!statusMatches)
        {
            throw Fail($"status {code}: problem 'status' member does not equal {(int)status}; body: {DiagnosticText.Excerpt(body)}");
        }

        if (opts.RequireInstance)
        {
            var hasInstance = root.TryGetProperty("instance", out var instance)
                && instance.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(instance.GetString());
            if (!hasInstance)
            {
                throw Fail($"status {code}: problem 'instance' is missing or empty");
            }
        }

        AssertNoInternals(body);
        return root;
    }

    public static async Task<JsonElement> AssertOAuthErrorAsync(HttpResponseMessage r, HttpStatusCode status, string error)
    {
        ArgumentNullException.ThrowIfNull(r);
        ArgumentException.ThrowIfNullOrEmpty(error);
        var code = (int)r.StatusCode;
        var body = await ReadBodyAsync(r).ConfigureAwait(false);
        if (r.StatusCode != status)
        {
            throw Fail($"expected status {(int)status} with OAuth error '{error}', got {code}; body: {DiagnosticText.Excerpt(body)}");
        }

        var root = ParseJson(body, code);
        var observed = root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("error", out var errorElement)
            && errorElement.ValueKind == JsonValueKind.String
                ? errorElement.GetString()
                : null;
        if (!string.Equals(observed, error, StringComparison.Ordinal))
        {
            throw Fail($"status {code}: expected OAuth error '{error}', got '{DiagnosticText.Excerpt(observed)}'");
        }

        return root;
    }

    public static void AssertOAuthError(Duende.IdentityModel.Client.ProtocolResponse t, string error)
    {
        ArgumentNullException.ThrowIfNull(t);
        ArgumentException.ThrowIfNullOrEmpty(error);
        if (!t.IsError)
        {
            throw Fail($"expected OAuth error '{error}', but the response succeeded with status {(int)t.HttpStatusCode}");
        }

        if (!string.Equals(t.Error, error, StringComparison.Ordinal))
        {
            throw Fail($"expected OAuth error '{error}', got '{DiagnosticText.Excerpt(t.Error)}' (status {(int)t.HttpStatusCode}, type {t.ErrorType})");
        }
    }

    public static void AssertNoInternals(string? body)
    {
        if (string.IsNullOrEmpty(body))
        {
            return;
        }

        foreach (var (label, pattern) in InternalPatterns)
        {
            if (pattern.IsMatch(body))
            {
                throw Fail($"response exposes internals ({label})");
            }
        }
    }

    public static void AssertNoInternals(JsonElement element) => AssertNoInternals(element.GetRawText());

    public static async Task AssertNotHtmlAsync(HttpResponseMessage r)
    {
        ArgumentNullException.ThrowIfNull(r);
        var media = r.Content.Headers.ContentType?.MediaType;
        var body = await ReadBodyAsync(r).ConfigureAwait(false);
        var start = body.TrimStart();
        var isHtml = IsMedia(media, "text/html")
            || start.StartsWith("<!doctype html", StringComparison.OrdinalIgnoreCase)
            || start.StartsWith("<html", StringComparison.OrdinalIgnoreCase);
        if (isHtml)
        {
            throw Fail($"status {(int)r.StatusCode}: expected a non-HTML response, got {media ?? "no media type"}");
        }
    }

    public static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage r)
    {
        ArgumentNullException.ThrowIfNull(r);
        var body = await ReadBodyAsync(r).ConfigureAwait(false);
        return ParseJson(body, (int)r.StatusCode);
    }

    private static async Task<string> ReadBodyAsync(HttpResponseMessage r) =>
        await r.Content.ReadAsStringAsync().ConfigureAwait(false) ?? string.Empty;

    private static JsonElement ParseJson(string body, int code)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            throw Fail($"status {code}: body is not JSON; body: {DiagnosticText.Excerpt(body)}");
        }
    }

    private static bool IsMedia(string? actual, string expected) =>
        string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase);

    private static void RecordProblemMediaType(int status, string? media)
    {
        try
        {
            TestContext.Out.WriteLine($"REC-04 observed problem media type: status {status}, {media ?? "none"}");
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or ObjectDisposedException)
        {
            return;
        }
    }

    private static Regex Pattern(string pattern) =>
        new(pattern, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private static AssertionException Fail(string message) => new(message);
}

/// <summary>
/// Bounded polling without fixed sleeps. The first probe runs immediately and later probes wait on a PeriodicTimer tick.
/// Each probe is bounded by Automation.HttpTimeoutSeconds, and superseded HttpResponseMessage results are disposed.
/// </summary>
public static class Poll
{
    public static readonly TimeSpan MaxWindow = TimeSpan.FromSeconds(300);
    public static readonly TimeSpan DefaultInterval = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan MinimumInterval = TimeSpan.FromMilliseconds(250);
    private static readonly Lazy<TimeSpan> ProbeTimeoutValue = new(LoadProbeTimeout, LazyThreadSafetyMode.ExecutionAndPublication);

    public static TimeSpan ProbeTimeout => ProbeTimeoutValue.Value;

    public static async Task<T> AssertEventuallyAsync<T>(
        string what,
        Func<CancellationToken, Task<T>> probe,
        Func<T, bool> satisfied,
        TimeSpan max,
        TimeSpan? interval = null,
        Func<T, string>? describe = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(what);
        ArgumentNullException.ThrowIfNull(probe);
        ArgumentNullException.ThrowIfNull(satisfied);
        EnsureWindow(max, nameof(max));

        var outcome = await RunAsync(what, probe, satisfied, max, interval, ct).ConfigureAwait(false);
        if (outcome.Stopped)
        {
            return outcome.Last;
        }

        var message = FailureMessage(what, outcome, describe);
        DisposeResult(outcome.Last);
        throw new AssertionException(message);
    }

    public static async Task AssertStaysAsync<T>(
        string what,
        Func<CancellationToken, Task<T>> probe,
        Func<T, bool> holds,
        TimeSpan duration,
        TimeSpan? interval = null,
        Func<T, string>? describe = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(what);
        ArgumentNullException.ThrowIfNull(probe);
        ArgumentNullException.ThrowIfNull(holds);
        EnsureWindow(duration, nameof(duration));

        var outcome = await RunAsync(what, probe, value => !holds(value), duration, interval, ct).ConfigureAwait(false);
        if (!outcome.Stopped)
        {
            DisposeResult(outcome.Last);
            return;
        }

        var message = FailureMessage(what, outcome, describe);
        DisposeResult(outcome.Last);
        throw new AssertionException(message);
    }

    public static async Task<T?> UntilAsync<T>(
        Func<CancellationToken, Task<T>> probe,
        Func<T, bool> satisfied,
        TimeSpan max,
        TimeSpan? interval = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(probe);
        ArgumentNullException.ThrowIfNull(satisfied);
        EnsureWindow(max, nameof(max));

        var outcome = await RunAsync("UntilAsync", probe, satisfied, max, interval, ct).ConfigureAwait(false);
        if (outcome.Stopped)
        {
            return outcome.Last;
        }

        DisposeResult(outcome.Last);
        return default;
    }

    private static async Task<Outcome<T>> RunAsync<T>(
        string what,
        Func<CancellationToken, Task<T>> probe,
        Func<T, bool> stop,
        TimeSpan window,
        TimeSpan? interval,
        CancellationToken ct)
    {
        var step = NormaliseInterval(interval);
        var timeout = ProbeTimeout;
        var clock = Stopwatch.StartNew();
        using var timer = new PeriodicTimer(step);
        var probes = 0;
        var hasLast = false;
        T last = default!;
        try
        {
            while (true)
            {
                var value = await ProbeOnceAsync(what, probe, timeout, probes + 1, ct).ConfigureAwait(false);
                if (hasLast)
                {
                    DisposeResult(last);
                }

                last = value;
                hasLast = true;
                probes++;
                if (stop(value))
                {
                    return new Outcome<T>(true, value, probes, clock.Elapsed);
                }

                if (clock.Elapsed >= window)
                {
                    return new Outcome<T>(false, value, probes, clock.Elapsed);
                }

                await timer.WaitForNextTickAsync(ct).ConfigureAwait(false);
            }
        }
        catch
        {
            if (hasLast)
            {
                DisposeResult(last);
            }

            throw;
        }
    }

    private static async Task<T> ProbeOnceAsync<T>(string what, Func<CancellationToken, Task<T>> probe, TimeSpan timeout, int number, CancellationToken ct)
    {
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct);
        bounded.CancelAfter(timeout);
        try
        {
            return await probe(bounded.Token).WaitAsync(bounded.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && bounded.IsCancellationRequested)
        {
            throw new AssertionException(
                $"{what}: probe {number} exceeded {timeout.TotalSeconds.ToString("0", CultureInfo.InvariantCulture)}s");
        }
    }

    private static string FailureMessage<T>(string what, Outcome<T> outcome, Func<T, string>? describe) =>
        $"{what} not satisfied after {outcome.Elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)}s ({outcome.Probes} probes); last: {Describe(outcome.Last, describe)}";

    private static string Describe<T>(T value, Func<T, string>? describe)
    {
        string raw;
        try
        {
            raw = describe is not null ? describe(value) : DefaultDescribe(value);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            raw = "describe failed: " + ex.GetType().Name;
        }

        return DiagnosticText.Excerpt(raw, DiagnosticText.MaxExcerptBytes);
    }

    private static string DefaultDescribe(object? value) => value switch
    {
        null => "null",
        HttpResponseMessage response => ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture) + " " + response.StatusCode,
        bool or byte or short or int or long or Enum => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty,
        _ => "(" + value.GetType().Name + ")",
    };

    private static void DisposeResult<T>(T value)
    {
        if (value is HttpResponseMessage response)
        {
            response.Dispose();
        }
    }

    private static void EnsureWindow(TimeSpan value, string name)
    {
        if (value <= TimeSpan.Zero || value > MaxWindow)
        {
            throw new ArgumentOutOfRangeException(name, value, "must be greater than zero and at most 300 seconds");
        }
    }

    private static TimeSpan NormaliseInterval(TimeSpan? interval)
    {
        var step = interval ?? DefaultInterval;
        return step < MinimumInterval ? MinimumInterval : step;
    }

    private static TimeSpan LoadProbeTimeout()
    {
        var seconds = new AutomationOptions().HttpTimeoutSeconds;
        try
        {
            var configured = AutomationSettings.LoadOptions().HttpTimeoutSeconds;
            if (configured > 0)
            {
                seconds = configured;
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or FormatException or InvalidOperationException or UnauthorizedAccessException)
        {
            seconds = new AutomationOptions().HttpTimeoutSeconds;
        }

        return TimeSpan.FromSeconds(seconds);
    }

    private readonly record struct Outcome<T>(bool Stopped, T Last, int Probes, TimeSpan Elapsed);
}
