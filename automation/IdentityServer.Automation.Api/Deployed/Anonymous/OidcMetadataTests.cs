using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using IdentityServer.Automation.Api.Infrastructure;
using IdentityServer.Automation.Shared;

namespace IdentityServer.Automation.Api.Deployed.Anonymous;

[TestFixture]
[Category(Categories.Deployed)]
[Category(Categories.Anonymous)]
public sealed class OidcMetadataTests
{
    private const string DiscoveryPath = ".well-known/openid-configuration";
    private const string JsonMediaType = "application/json";
    private const string SpoofedHost = "attacker.invalid";
    private const string HostHeader = "Host";
    private const string ForwardedHostHeader = "X-Forwarded-Host";
    private const string ForwardedProtoHeader = "X-Forwarded-Proto";
    private const string StepsFile = "steps.txt";
    private const int MaxRawResponseBytes = 1024 * 1024;

    private static readonly string[] RequiredGrantTypes =
    {
        "urn:ietf:params:oauth:grant-type:token-exchange",
        "client_credentials",
        "authorization_code",
    };

    private static readonly string[] AbsentMembers = { "scopes_supported", "claims_supported", "response_modes_supported" };

    private static readonly string[] HostBoundEndpoints = { "authorization_endpoint", "token_endpoint", "introspection_endpoint", "jwks_uri" };

    private ApiSuiteContext _ctx = null!;

    private string Expected => _ctx.Settings.IdsBaseUrl.ToString().TrimEnd('/');

    [OneTimeSetUp]
    public void ResolveContext() => _ctx = ApiSuiteContext.For(Categories.Anonymous);

    [Test]
    public async Task Discovery_advertises_issuer_endpoints_and_grants()
    {
        const string where = "ANON-001 GET /" + DiscoveryPath;
        using var r = await _ctx.Factory.GetRawAsync(DiscoveryPath);
        Assert.That(r.StatusCode, Is.EqualTo(HttpStatusCode.OK), where);
        Assert.That(r.Content.Headers.ContentType?.MediaType, Is.EqualTo(JsonMediaType), where + ": media type");
        var root = await ProblemDetailsAssert.ReadJsonAsync(r);
        Assert.That(root.ValueKind, Is.EqualTo(JsonValueKind.Object), where + ": document must be a JSON object");

        var expected = Expected;
        var idsHost = _ctx.Settings.IdsBaseUrl.Host;
        var issuer = StringMember(root, "issuer")?.TrimEnd('/');
        var grants = StringArray(root, "grant_types_supported");
        Assert.Multiple(() =>
        {
            Assert.That(issuer, Is.EqualTo(expected), where + ": issuer");
            foreach (var name in HostBoundEndpoints)
            {
                var value = StringMember(root, name);
                var httpsOnIdsHost = Uri.TryCreate(value, UriKind.Absolute, out var uri)
                    && uri.Scheme == Uri.UriSchemeHttps
                    && string.Equals(uri.Host, idsHost, StringComparison.OrdinalIgnoreCase);
                Assert.That(httpsOnIdsHost, Is.True, $"{where}: {name} must be an absolute https URI on the IDS_BASE_URL host");
            }

            foreach (var grant in RequiredGrantTypes)
            {
                Assert.That(grants, Does.Contain(grant), $"{where}: grant_types_supported");
            }

            foreach (var member in AbsentMembers)
            {
                Assert.That(root.TryGetProperty(member, out _), Is.False, $"{where}: {member} must not be advertised");
            }
        });
    }

    [Test]
    public async Task Jwks_publishes_unique_signing_keys()
    {
        JsonElement discovery;
        using (var d = await _ctx.Factory.GetRawAsync(DiscoveryPath))
        {
            Assert.That(d.StatusCode, Is.EqualTo(HttpStatusCode.OK), "ANON-002 GET /" + DiscoveryPath);
            discovery = await ProblemDetailsAssert.ReadJsonAsync(d);
        }

        var jwksText = StringMember(discovery, "jwks_uri");
        var hasJwksUri = Uri.TryCreate(jwksText, UriKind.Absolute, out var jwksUri) && jwksUri.Scheme == Uri.UriSchemeHttps;
        Assert.That(hasJwksUri, Is.True, "ANON-002: discovery jwks_uri must be an absolute https URI");
        var target = jwksUri!;
        var where = "ANON-002 GET " + target.AbsolutePath;

        using var r = await _ctx.Factory.GetRawAsync(target);
        Assert.That(r.StatusCode, Is.EqualTo(HttpStatusCode.OK), where);
        var jwks = await ProblemDetailsAssert.ReadJsonAsync(r);
        JsonElement keys = default;
        var hasKeyArray = jwks.ValueKind == JsonValueKind.Object
            && jwks.TryGetProperty("keys", out keys)
            && keys.ValueKind == JsonValueKind.Array;
        Assert.That(hasKeyArray, Is.True, where + ": keys must be an array");
        var keyList = keys.EnumerateArray().ToList();
        Assert.That(keyList.Count, Is.GreaterThan(0), where + ": keys must not be empty");

        var kids = new List<string>();
        Assert.Multiple(() =>
        {
            for (var i = 0; i < keyList.Count; i++)
            {
                var key = keyList[i];
                var kid = StringMember(key, "kid");
                var kty = StringMember(key, "kty");
                Assert.That(string.IsNullOrEmpty(kid), Is.False, $"{where}: key {i} must have a kid");
                Assert.That(string.IsNullOrEmpty(kty), Is.False, $"{where}: key {i} must have a kty");
                if (key.ValueKind == JsonValueKind.Object && key.TryGetProperty("use", out _))
                {
                    Assert.That(StringMember(key, "use"), Is.EqualTo("sig"), $"{where}: key {i} use");
                }

                if (!string.IsNullOrEmpty(kid))
                {
                    kids.Add(kid);
                }
            }
        });

        Assert.That(kids.Distinct(StringComparer.Ordinal).Count(), Is.EqualTo(kids.Count), where + ": kid values must be unique");
    }

    [TestCase("host")]
    [TestCase("xfh")]
    [TestCase("xfp")]
    [TestCase("all")]
    public async Task Discovery_ignores_spoofed_forwarding_headers(string variant)
    {
        var headers = SpoofHeaders(variant);
        var where = $"RISK-SEC-03 {variant} GET /{DiscoveryPath}";
        var overridesHost = headers.Any(h => string.Equals(h.Name, HostHeader, StringComparison.OrdinalIgnoreCase));
        var probe = overridesHost
            ? await SendOverTlsAsync(headers, where)
            : await SendThroughFactoryAsync(headers, where);

        var sink = DiagnosticsSink.ForCurrentTest(_ctx.Settings);
        var statusText = probe.Status.ToString(CultureInfo.InvariantCulture);
        if (probe.Status is >= 400 and <= 499)
        {
            sink.AppendLine(StepsFile, $"{where}: rejected with HTTP {statusText}");
            return;
        }

        sink.AppendLine(StepsFile, $"{where}: answered with HTTP {statusText}");
        Assert.That(probe.Status, Is.EqualTo(200), where + ": a spoofed request must be rejected with 4xx or answered with 200; 3xx and 5xx fail");

        var root = ParseJson(probe.Body, where);
        Assert.That(root.ValueKind, Is.EqualTo(JsonValueKind.Object), where + ": document must be a JSON object");
        var expected = Expected;
        var prefix = expected + "/";
        var issuer = StringMember(root, "issuer")?.TrimEnd('/');
        var endpoints = root.EnumerateObject()
            .Where(p => p.Name.EndsWith("_endpoint", StringComparison.Ordinal) || string.Equals(p.Name, "jwks_uri", StringComparison.Ordinal))
            .Select(p => (p.Name, Value: p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() : null))
            .ToList();
        var reflected = probe.Body.Contains(SpoofedHost, StringComparison.OrdinalIgnoreCase);

        Assert.Multiple(() =>
        {
            Assert.That(issuer, Is.EqualTo(expected), where + ": issuer");
            Assert.That(endpoints.Count, Is.GreaterThan(0), where + ": no endpoints advertised");
            foreach (var (name, value) in endpoints)
            {
                var underBase = value is not null && value.StartsWith(prefix, StringComparison.Ordinal);
                var plainHttp = value is not null && value.StartsWith("http://", StringComparison.OrdinalIgnoreCase);
                Assert.That(underBase, Is.True, $"{where}: {name} must start with the IDS_BASE_URL origin");
                Assert.That(plainHttp, Is.False, $"{where}: {name} must not use http://");
            }

            Assert.That(reflected, Is.False, where + ": spoofed host reflected in the discovery document");
        });
    }

    private static IReadOnlyList<(string Name, string Value)> SpoofHeaders(string variant) => variant switch
    {
        "host" => new[] { (HostHeader, SpoofedHost) },
        "xfh" => new[] { (ForwardedHostHeader, SpoofedHost) },
        "xfp" => new[] { (ForwardedProtoHeader, "http") },
        "all" => new[] { (HostHeader, SpoofedHost), (ForwardedHostHeader, SpoofedHost), (ForwardedProtoHeader, "http") },
        _ => throw new ArgumentOutOfRangeException(nameof(variant), variant, "unknown spoofing variant"),
    };

    private async Task<DiscoveryProbe> SendThroughFactoryAsync(IReadOnlyList<(string Name, string Value)> headers, string where)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(DiscoveryPath, UriKind.Relative));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(JsonMediaType));
        foreach (var (name, value) in headers)
        {
            Assert.That(request.Headers.TryAddWithoutValidation(name, value), Is.True, $"{where}: could not set {name}");
        }

        using var response = await _ctx.Factory.Http.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        return new DiscoveryProbe((int)response.StatusCode, response.Content.Headers.ContentType?.MediaType, body);
    }

    // HttpClient takes TLS SNI and certificate name validation from an overridden Host header, so a spoofed Host
    // cannot reach the product through it. This path keeps default certificate validation against the real IDS host.
    private async Task<DiscoveryProbe> SendOverTlsAsync(IReadOnlyList<(string Name, string Value)> headers, string where)
    {
        var target = _ctx.Settings.IdsBaseUrl;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Max(1, _ctx.Settings.Automation.HttpTimeoutSeconds)));
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(target.IdnHost, target.Port, timeout.Token);
        await using var tls = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false);
        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = target.IdnHost }, timeout.Token);

        var text = new StringBuilder()
            .Append("GET ").Append(target.AbsolutePath).Append(DiscoveryPath).Append(" HTTP/1.1\r\n");
        foreach (var (name, value) in headers)
        {
            text.Append(name).Append(": ").Append(value).Append("\r\n");
        }

        text.Append("Accept: ").Append(JsonMediaType).Append("\r\nConnection: close\r\n\r\n");
        await tls.WriteAsync(Encoding.ASCII.GetBytes(text.ToString()).AsMemory(), timeout.Token);
        await tls.FlushAsync(timeout.Token);

        using var received = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await tls.ReadAsync(chunk.AsMemory(), timeout.Token)) > 0)
        {
            if (received.Length + read > MaxRawResponseBytes)
            {
                throw new AssertionException(where + ": response exceeded the size cap");
            }

            received.Write(chunk, 0, read);
        }

        return ParseRawResponse(received.ToArray(), where);
    }

    private static DiscoveryProbe ParseRawResponse(byte[] raw, string where)
    {
        var headerEnd = raw.AsSpan().IndexOf("\r\n\r\n"u8);
        if (headerEnd < 0)
        {
            throw new AssertionException(where + ": incomplete HTTP response");
        }

        var lines = Encoding.ASCII.GetString(raw, 0, headerEnd).Split("\r\n");
        var statusParts = lines[0].Split(' ', 3);
        if (statusParts.Length < 2
            || !statusParts[0].StartsWith("HTTP/1.", StringComparison.Ordinal)
            || !int.TryParse(statusParts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var status))
        {
            throw new AssertionException(where + ": malformed HTTP status line");
        }

        string? mediaType = null;
        var chunked = false;
        int? contentLength = null;
        foreach (var line in lines.Skip(1))
        {
            var colon = line.IndexOf(':');
            if (colon <= 0)
            {
                continue;
            }

            var name = line[..colon].Trim();
            var value = line[(colon + 1)..].Trim();
            if (string.Equals(name, "Content-Type", StringComparison.OrdinalIgnoreCase))
            {
                mediaType = value.Split(';')[0].Trim();
            }
            else if (string.Equals(name, "Transfer-Encoding", StringComparison.OrdinalIgnoreCase))
            {
                chunked = value.Contains("chunked", StringComparison.OrdinalIgnoreCase);
            }
            else if (string.Equals(name, "Content-Length", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var length))
            {
                contentLength = length;
            }
        }

        var body = raw.AsSpan(headerEnd + 4);
        byte[] content;
        if (chunked)
        {
            content = DecodeChunked(body, where);
        }
        else if (contentLength is { } declared)
        {
            if (declared > body.Length)
            {
                throw new AssertionException(where + ": response body shorter than Content-Length");
            }

            content = body[..declared].ToArray();
        }
        else
        {
            content = body.ToArray();
        }

        return new DiscoveryProbe(status, mediaType, Encoding.UTF8.GetString(content));
    }

    private static byte[] DecodeChunked(ReadOnlySpan<byte> body, string where)
    {
        using var output = new MemoryStream();
        var position = 0;
        while (true)
        {
            if (position > body.Length)
            {
                throw new AssertionException(where + ": malformed chunked body");
            }

            var lineLength = body[position..].IndexOf("\r\n"u8);
            if (lineLength < 0)
            {
                throw new AssertionException(where + ": malformed chunked body");
            }

            var sizeText = Encoding.ASCII.GetString(body.Slice(position, lineLength)).Split(';')[0].Trim();
            if (!int.TryParse(sizeText, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var size)
                || size < 0
                || position + lineLength + 2 + size > body.Length)
            {
                throw new AssertionException(where + ": malformed chunk size");
            }

            position += lineLength + 2;
            if (size == 0)
            {
                return output.ToArray();
            }

            output.Write(body.Slice(position, size));
            position += size + 2;
        }
    }

    private static JsonElement ParseJson(string body, string where)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            throw new AssertionException(where + ": body is not JSON");
        }
    }

    private static string? StringMember(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static IReadOnlyList<string> StringArray(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object
            || !element.TryGetProperty(name, out var value)
            || value.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<string>();
        }

        return value.EnumerateArray()
            .Where(item => item.ValueKind == JsonValueKind.String)
            .Select(item => item.GetString() ?? string.Empty)
            .ToArray();
    }

    private sealed record DiscoveryProbe(int Status, string? MediaType, string Body)
    {
        public override string ToString() => "DiscoveryProbe(HTTP " + Status.ToString(CultureInfo.InvariantCulture) + ")";
    }
}
