using System.Net.Http.Headers;
using Duende.IdentityModel.Client;
using IdentityServer.Automation.Shared;

namespace IdentityServer.Automation.Api.Infrastructure;

public static class TokenTypes
{
    public const string AccessToken = "urn:ietf:params:oauth:token-type:access_token";
    public const string Jwt = "urn:ietf:params:oauth:token-type:jwt";
}

/// <summary>Authorization header helpers. Client credentials travel in the header by default; every protocol call can override the style.</summary>
public static class AuthHeaders
{
    public const string BearerScheme = "Bearer";
    public const ClientCredentialStyle DefaultCredentialStyle = ClientCredentialStyle.AuthorizationHeader;

    public static AuthenticationHeaderValue Bearer(string accessToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(accessToken);
        SecretRegistry.Register(accessToken);
        return new AuthenticationHeaderValue(BearerScheme, accessToken);
    }

    public static AuthenticationHeaderValue Basic(string clientId, string? clientSecret)
    {
        ArgumentNullException.ThrowIfNull(clientId);
        SecretRegistry.Register(clientSecret);
        return new BasicAuthenticationHeaderValue(clientId, clientSecret ?? string.Empty);
    }
}

/// <summary>
/// Creates redacting HTTP clients (no automatic redirects, no cookies, default TLS validation) and wraps the
/// Duende.IdentityModel protocol calls. Responses are returned unmodified; callers assert IsError or ErrorType.
/// </summary>
public sealed class ProtocolClientFactory : IDisposable
{
    private readonly object _gate = new();
    private readonly List<HttpClient> _clients = new();
    private readonly SemaphoreSlim _discoveryGate = new(1, 1);
    private readonly Lazy<HttpClient> _http;
    private readonly Lazy<HttpClient> _adminHttp;
    private DiscoveryDocumentResponse? _discovery;
    private bool _disposed;

    public ProtocolClientFactory(AutomationSettings s)
    {
        ArgumentNullException.ThrowIfNull(s);
        Settings = s;
        _http = new Lazy<HttpClient>(() => CreateHttpClient(Settings.IdsBaseUrl), LazyThreadSafetyMode.ExecutionAndPublication);
        _adminHttp = new Lazy<HttpClient>(() => CreateHttpClient(Settings.AdminBaseUrl), LazyThreadSafetyMode.ExecutionAndPublication);
    }

    public AutomationSettings Settings { get; }

    /// <summary>Shared client rooted at IDS_BASE_URL.</summary>
    public HttpClient Http => _http.Value;

    /// <summary>Shared client rooted at ADMIN_BASE_URL.</summary>
    public HttpClient AdminHttp => _adminHttp.Value;

    public HttpClient CreateHttpClient(Uri baseAddress)
    {
        ArgumentNullException.ThrowIfNull(baseAddress);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var inner = new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false };
            var handler = new RedactingLoggingHandler(Settings) { InnerHandler = inner };
            var client = new HttpClient(handler, disposeHandler: true)
            {
                BaseAddress = baseAddress,
                Timeout = TimeSpan.FromSeconds(Math.Max(1, Settings.Automation.HttpTimeoutSeconds)),
            };
            _clients.Add(client);
            return client;
        }
    }

    /// <summary>Validated discovery (HTTPS, issuer name, endpoints). A successful document is cached; a failed one is returned to the caller.</summary>
    public async Task<DiscoveryDocumentResponse> GetDiscoveryAsync(CancellationToken ct = default)
    {
        var cached = Volatile.Read(ref _discovery);
        if (cached is not null)
        {
            return cached;
        }

        await _discoveryGate.WaitAsync(ct);
        try
        {
            if (_discovery is not null)
            {
                return _discovery;
            }

            var response = await Http.GetDiscoveryDocumentAsync(
                new DiscoveryDocumentRequest
                {
                    Address = Settings.IdsBaseUrl.AbsoluteUri,
                    Policy = new DiscoveryPolicy { RequireHttps = true, ValidateIssuerName = true, ValidateEndpoints = true },
                },
                ct);
            if (!response.IsError)
            {
                Volatile.Write(ref _discovery, response);
            }

            return response;
        }
        finally
        {
            _discoveryGate.Release();
        }
    }

    public async Task<string> TokenEndpointAsync(CancellationToken ct = default) =>
        RequireEndpoint(await GetDiscoveryAsync(ct), d => d.TokenEndpoint, "token_endpoint");

    public async Task<string> IntrospectionEndpointAsync(CancellationToken ct = default) =>
        RequireEndpoint(await GetDiscoveryAsync(ct), d => d.IntrospectionEndpoint, "introspection_endpoint");

    public async Task<TokenResponse> ClientCredentialsAsync(
        string clientId,
        string secret,
        string? scope = null,
        CancellationToken ct = default,
        ClientCredentialStyle style = AuthHeaders.DefaultCredentialStyle)
    {
        ArgumentNullException.ThrowIfNull(clientId);
        ArgumentNullException.ThrowIfNull(secret);
        SecretRegistry.Register(secret);
        var endpoint = await TokenEndpointAsync(ct);
        var response = await Http.RequestClientCredentialsTokenAsync(
            new ClientCredentialsTokenRequest
            {
                Address = endpoint,
                ClientId = clientId,
                ClientSecret = secret,
                Scope = scope,
                ClientCredentialStyle = style,
            },
            ct);
        SecretRegistry.Register(response.AccessToken);
        return response;
    }

    public async Task<TokenResponse> TokenExchangeAsync(
        string clientId,
        string secret,
        string subjectToken,
        string subjectTokenType = TokenTypes.AccessToken,
        string? scope = null,
        IDictionary<string, string>? extra = null,
        CancellationToken ct = default,
        ClientCredentialStyle style = AuthHeaders.DefaultCredentialStyle)
    {
        ArgumentNullException.ThrowIfNull(clientId);
        ArgumentNullException.ThrowIfNull(secret);
        ArgumentNullException.ThrowIfNull(subjectToken);
        SecretRegistry.Register(secret);
        SecretRegistry.Register(subjectToken);
        var endpoint = await TokenEndpointAsync(ct);
        var request = new TokenExchangeTokenRequest
        {
            Address = endpoint,
            ClientId = clientId,
            ClientSecret = secret,
            SubjectToken = subjectToken,
            SubjectTokenType = subjectTokenType,
            Scope = scope,
            ClientCredentialStyle = style,
        };
        if (extra is not null)
        {
            foreach (var pair in extra)
            {
                if (Redactor.IsSensitiveName(pair.Key))
                {
                    SecretRegistry.Register(pair.Value);
                }

                request.Parameters.Add(pair.Key, pair.Value);
            }
        }

        var response = await Http.RequestTokenExchangeTokenAsync(request, ct);
        SecretRegistry.Register(response.AccessToken);
        return response;
    }

    public async Task<TokenIntrospectionResponse> IntrospectAsync(
        string apiName,
        string apiSecret,
        string token,
        CancellationToken ct = default,
        ClientCredentialStyle style = AuthHeaders.DefaultCredentialStyle)
    {
        ArgumentNullException.ThrowIfNull(apiName);
        ArgumentNullException.ThrowIfNull(apiSecret);
        ArgumentNullException.ThrowIfNull(token);
        SecretRegistry.Register(apiSecret);
        SecretRegistry.Register(token);
        var endpoint = await IntrospectionEndpointAsync(ct);
        return await Http.IntrospectTokenAsync(
            new TokenIntrospectionRequest
            {
                Address = endpoint,
                ClientId = apiName,
                ClientSecret = apiSecret,
                Token = token,
                ClientCredentialStyle = style,
            },
            ct);
    }

    /// <summary>Raw form POST to the discovered token_endpoint for negative cases. Header credentials are added only when a client id is given.</summary>
    public async Task<HttpResponseMessage> PostTokenRawAsync(
        IEnumerable<KeyValuePair<string, string>> form,
        string? basicClientId,
        string? basicSecret,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(form);
        var pairs = form.ToList();
        foreach (var pair in pairs)
        {
            if (Redactor.IsSensitiveName(pair.Key))
            {
                SecretRegistry.Register(pair.Value);
            }
        }

        var endpoint = await TokenEndpointAsync(ct);
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new FormUrlEncodedContent(pairs.Select(p => new KeyValuePair<string?, string?>(p.Key, p.Value))),
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (basicClientId is not null)
        {
            request.Headers.Authorization = AuthHeaders.Basic(basicClientId, basicSecret);
        }

        return await Http.SendAsync(request, ct);
    }

    public Task<HttpResponseMessage> GetRawAsync(string pathOrUrl, string? bearer = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(pathOrUrl);
        return GetRawAsync(ApiHttp.ToUri(pathOrUrl), bearer, ct);
    }

    public async Task<HttpResponseMessage> GetRawAsync(Uri target, string? bearer = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        using var request = new HttpRequestMessage(HttpMethod.Get, target);
        if (!string.IsNullOrEmpty(bearer))
        {
            request.Headers.Authorization = AuthHeaders.Bearer(bearer);
        }

        return await Http.SendAsync(request, ct);
    }

    public void Dispose()
    {
        HttpClient[] clients;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            clients = _clients.ToArray();
            _clients.Clear();
        }

        foreach (var client in clients)
        {
            client.Dispose();
        }

        _discoveryGate.Dispose();
    }

    private static string RequireEndpoint(DiscoveryDocumentResponse discovery, Func<DiscoveryDocumentResponse, string?> select, string name)
    {
        if (discovery.IsError)
        {
            Assert.Fail($"discovery failed ({discovery.ErrorType}): {Redactor.Truncate(Redactor.RedactText(discovery.Error), 512)}");
        }

        var endpoint = select(discovery);
        if (string.IsNullOrWhiteSpace(endpoint))
        {
            Assert.Fail($"discovery document has no {name}");
        }

        return endpoint!;
    }
}

/// <summary>Obtains Entra app-only subject credentials for token-exchange suites through the factory's redacting HTTP pipeline.</summary>
public sealed class EntraTokenClient
{
    public const string TenantSymbol = "ENTRA_TENANT_ID";
    public const string ClientIdSymbol = "ENTRA_SUBJECT_CLIENT_ID";
    public const string ClientSecretSymbol = "ENTRA_SUBJECT_CLIENT_SECRET";
    public const string ScopeSymbol = "ENTRA_SUBJECT_SCOPE";
    public static readonly Uri LoginAuthority = new("https://login.microsoftonline.com/");
    private readonly AutomationSettings _settings;
    private readonly Lazy<HttpClient> _http;

    public EntraTokenClient(AutomationSettings s, ProtocolClientFactory f)
    {
        ArgumentNullException.ThrowIfNull(s);
        ArgumentNullException.ThrowIfNull(f);
        _settings = s;
        _http = new Lazy<HttpClient>(() => f.CreateHttpClient(LoginAuthority), LazyThreadSafetyMode.ExecutionAndPublication);
    }

    public static string TokenEndpointFor(Guid tenantId) =>
        new Uri(LoginAuthority, tenantId.ToString("D") + "/oauth2/v2.0/token").AbsoluteUri;

    public async Task<string> GetAppOnlySubjectTokenAsync(CancellationToken ct = default)
    {
        var tenant = _settings.RequireGuid(TenantSymbol);
        var clientId = _settings.Require(ClientIdSymbol);
        var clientSecret = _settings.Require(ClientSecretSymbol);
        var scope = _settings.Require(ScopeSymbol);
        SecretRegistry.Register(clientSecret);
        var response = await _http.Value.RequestClientCredentialsTokenAsync(
            new ClientCredentialsTokenRequest
            {
                Address = TokenEndpointFor(tenant),
                ClientId = clientId,
                ClientSecret = clientSecret,
                Scope = scope,
                ClientCredentialStyle = ClientCredentialStyle.PostBody,
            },
            ct);
        SecretRegistry.Register(response.AccessToken);
        if (response.IsError || string.IsNullOrEmpty(response.AccessToken))
        {
            throw new PrerequisiteException(
                PrerequisiteCodes.Invalid,
                ClientIdSymbol,
                $"The Entra app-only request failed ({response.ErrorType}, HTTP {(int)response.HttpStatusCode}).");
        }

        return response.AccessToken;
    }
}
