using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using IdentityServer.Automation.Shared;

namespace IdentityServer.Automation.Api.Infrastructure;

/// <summary>
/// Records each HTTP exchange for the current test, redacted and truncated. Responses to secret-create routes are masked and
/// their plaintext values registered with SecretRegistry before the response reaches test code. Recording never alters the exchange.
/// </summary>
public sealed class RedactingLoggingHandler : DelegatingHandler
{
    public const string SuppressedSecretBody = "[secret-route body suppressed]";
    private const string BodyUnavailable = "[body unavailable]";
    private static readonly string AuthorizationHeaderName = nameof(HttpRequestHeaders.Authorization);
    private static readonly string[] SecretRoutes = { AdminRoutes.ClientSecret, AdminRoutes.ApiResourceSecret };
    private static readonly string[] SecretPropertyNames = { "value", "secret", "clientSecret" };
    private readonly AutomationSettings _settings;

    public RedactingLoggingHandler(AutomationSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _settings = settings;
    }

    private int MaxBodyBytes => Math.Max(0, _settings.Automation.Diagnostics.MaxBodyBytes);

    /// <summary>POST or PUT on exactly a secret-create root (one trailing slash ignored, case-insensitive). Deletes by id are not matched.</summary>
    public static bool IsSecretRoute(HttpMethod method, string? path)
    {
        ArgumentNullException.ThrowIfNull(method);
        if (string.IsNullOrEmpty(path) || (method != HttpMethod.Post && method != HttpMethod.Put))
        {
            return false;
        }

        var normalized = path.Length > 1 && path.EndsWith('/') ? path[..^1] : path;
        foreach (var route in SecretRoutes)
        {
            if (string.Equals(route, normalized, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Redacts a response body for diagnostics. Secret-route bodies have their top-level value, secret and clientSecret strings
    /// registered and masked; a secret-route body that is empty, not JSON, or neither an object nor an array is suppressed.
    /// </summary>
    public static string RedactResponseBody(HttpMethod method, string path, string? mediaType, string body)
    {
        if (IsSecretRoute(method, path))
        {
            return RedactSecretRouteBody(body);
        }

        if (string.IsNullOrEmpty(body))
        {
            return string.Empty;
        }

        return IsJson(mediaType) ? Redactor.RedactJson(body) : Redactor.RedactText(body);
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        var requestBody = await CaptureRequestBodyAsync(request, cancellationToken);
        var response = await base.SendAsync(request, cancellationToken);
        var elapsed = Stopwatch.GetElapsedTime(started);
        var responseBody = await CaptureResponseBodyAsync(request, response, cancellationToken);
        Record(request, response, requestBody, responseBody, elapsed);
        return response;
    }

    private async Task<string> CaptureRequestBodyAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Content is null)
        {
            return string.Empty;
        }

        try
        {
            await request.Content.LoadIntoBufferAsync(cancellationToken);
            var raw = await request.Content.ReadAsStringAsync(cancellationToken);
            var mediaType = request.Content.Headers.ContentType?.MediaType;
            var redacted = IsForm(mediaType)
                ? Redactor.RedactForm(raw)
                : IsJson(mediaType) ? Redactor.RedactJson(raw) : Redactor.RedactText(raw);
            return Redactor.Truncate(redacted, MaxBodyBytes);
        }
        catch (Exception)
        {
            return BodyUnavailable;
        }
    }

    private async Task<string> CaptureResponseBodyAsync(HttpRequestMessage request, HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            var content = response.Content;
            await content.LoadIntoBufferAsync(cancellationToken);
            var raw = await content.ReadAsStringAsync(cancellationToken);
            var redacted = RedactResponseBody(request.Method, PathOf(request.RequestUri), content.Headers.ContentType?.MediaType, raw);
            return Redactor.Truncate(redacted, MaxBodyBytes);
        }
        catch (Exception)
        {
            return BodyUnavailable;
        }
    }

    private void Record(HttpRequestMessage request, HttpResponseMessage response, string requestBody, string responseBody, TimeSpan elapsed)
    {
        try
        {
            if (string.IsNullOrEmpty(TestContext.CurrentContext.Test.ID))
            {
                return;
            }

            var status = ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture);
            var text = new StringBuilder()
                .Append(request.Method.Method).Append(' ').AppendLine(Redactor.RedactUrl(request.RequestUri))
                .Append(FormatRequestHeaders(request))
                .AppendLine(requestBody)
                .Append("-> ").Append(status).Append(' ').AppendLine(response.StatusCode.ToString())
                .Append(Redactor.RedactHeaders(response.Headers.Concat(response.Content.Headers)))
                .AppendLine(responseBody)
                .Append(elapsed.TotalMilliseconds.ToString("F0", CultureInfo.InvariantCulture)).AppendLine(" ms")
                .ToString();
            DiagnosticsSink.ForCurrentTest(_settings).TryRecordExchange(request.Method.Method + "-" + status, text);
        }
        catch (Exception)
        {
            // Diagnostics must never change the outcome of an exchange.
        }
    }

    private static string FormatRequestHeaders(HttpRequestMessage request)
    {
        var headers = new List<KeyValuePair<string, IEnumerable<string>>>();
        foreach (var header in request.Headers)
        {
            if (!string.Equals(header.Key, AuthorizationHeaderName, StringComparison.OrdinalIgnoreCase))
            {
                headers.Add(header);
            }
        }

        if (request.Content is not null)
        {
            headers.AddRange(request.Content.Headers);
        }

        var builder = new StringBuilder();
        var scheme = request.Headers.Authorization?.Scheme;
        if (scheme is not null)
        {
            builder.Append(AuthorizationHeaderName).Append(": ").Append(Redactor.RedactText(scheme)).Append(' ').AppendLine(Redactor.Mask);
        }

        return builder.Append(Redactor.RedactHeaders(headers)).ToString();
    }

    private static string RedactSecretRouteBody(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return SuppressedSecretBody;
        }

        try
        {
            var root = JsonNode.Parse(body);
            if (root is JsonObject obj)
            {
                MaskSecretProperties(obj);
            }
            else if (root is JsonArray array)
            {
                foreach (var item in array)
                {
                    if (item is JsonObject element)
                    {
                        MaskSecretProperties(element);
                    }
                }
            }
            else
            {
                return SuppressedSecretBody;
            }

            return Redactor.RedactText(Redactor.RedactJson(root.ToJsonString()));
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException or FormatException)
        {
            return SuppressedSecretBody;
        }
    }

    private static void MaskSecretProperties(JsonObject obj)
    {
        foreach (var name in obj.Select(property => property.Key).ToList())
        {
            if (!SecretPropertyNames.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            if (obj[name] is JsonValue value && value.TryGetValue<string>(out var text))
            {
                SecretRegistry.Register(text);
                obj[name] = JsonValue.Create(Redactor.Mask);
            }
        }
    }

    private static string PathOf(Uri? uri)
    {
        if (uri is null)
        {
            return string.Empty;
        }

        return uri.IsAbsoluteUri ? uri.AbsolutePath : uri.OriginalString.Split('?', '#')[0];
    }

    private static bool IsForm(string? mediaType) =>
        string.Equals(mediaType, "application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase);

    private static bool IsJson(string? mediaType) =>
        mediaType is not null
        && (string.Equals(mediaType, "application/json", StringComparison.OrdinalIgnoreCase)
            || string.Equals(mediaType, "application/problem+json", StringComparison.OrdinalIgnoreCase)
            || mediaType.EndsWith("+json", StringComparison.OrdinalIgnoreCase));
}
