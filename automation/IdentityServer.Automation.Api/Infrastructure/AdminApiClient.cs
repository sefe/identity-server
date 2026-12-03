using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using IdentityServer.Automation.Api.Infrastructure.Contracts;

namespace IdentityServer.Automation.Api.Infrastructure;

public enum HistoryEntity
{
    Application,
    ApiResource,
    SystemPermission,
}

/// <summary>Admin portal API routes, checked against the product controllers. Tests use these names and never write literal routes.</summary>
public static class AdminRoutes
{
    public const string ClientRoot = "/api/client";
    public const string ClientDatasource = "/api/client/datasource";
    public const string ClientClone = "/api/client/clone";

    public const string ClientSecret = "/api/client/secret";
    public const string ClientRedirect = "/api/client/redirect";
    public const string ClientCors = "/api/client/cors";
    public const string ClientScope = "/api/client/scope";
    public const string ClientRole = "/api/client/role";
    public const string ClientRoleMapping = "/api/client/rolemapping";

    public const string ApiResourceRoot = "/api/apiresource";
    public const string ApiResourceDatasource = "/api/apiresource/datasource";
    public const string ApiResourceSecret = "/api/apiresource/secret";
    public const string ApiResourceScope = "/api/apiresource/scope";
    public const string ApiResourceRole = "/api/apiresource/role";

    public const string SystemPermissionRoot = "/api/systempermission";
    public const string SystemPermissionDatasource = "/api/systempermission/datasource";
    public const string SystemPermissionEnvironmentRoot = "/api/systempermissionenvironment";
    public const string SystemPermissionEnvironmentDatasource = "/api/systempermissionenvironment/datasource";

    public const string Health = "/health";
    public const string Swagger = "/swagger/v1/swagger.json";

    public static string Client(int id) => PropertyById(ClientRoot, id);

    public static string ClientDatasourceScope(string scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return ClientDatasource + "/scope/" + Uri.EscapeDataString(scope);
    }

    /// <summary>DELETE target for every property root.</summary>
    public static string PropertyById(string root, int id)
    {
        ArgumentException.ThrowIfNullOrEmpty(root);
        return root.TrimEnd('/') + "/" + Id(id);
    }

    public static string ClientSecretById(int id) => PropertyById(ClientSecret, id);

    /// <summary>PUT. The product has no role-export route; export is derived from the client read model or done through the UI (UI-J08).</summary>
    public static string RoleImport(int clientId) => "/api/clientimport/" + Id(clientId) + "/roles";

    /// <summary>POST.</summary>
    public static string RoleImportValidation(int clientId) => RoleImport(clientId) + "/validation";

    /// <summary>PUT.</summary>
    public static string ApiResourceRoleImport(int apiResourceId) => "/api/apiresourceimport/" + Id(apiResourceId) + "/roles";

    public static string ApiResource(int id) => PropertyById(ApiResourceRoot, id);

    public static string SystemPermission(int id) => PropertyById(SystemPermissionRoot, id);

    public static string SystemPermissionEnvironment(int id) => PropertyById(SystemPermissionEnvironmentRoot, id);

    public static string ApplicationHistory(int id) => "/api/applications/" + Id(id) + "/history";

    public static string ApiResourceHistory(int id) => "/api/apiresources/" + Id(id) + "/history";

    public static string SystemPermissionHistory(int id) => "/api/systempermissions/" + Id(id) + "/history";

    public static string History(HistoryEntity kind, int id) => kind switch
    {
        HistoryEntity.Application => ApplicationHistory(id),
        HistoryEntity.ApiResource => ApiResourceHistory(id),
        HistoryEntity.SystemPermission => SystemPermissionHistory(id),
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "unknown history entity"),
    };

    private static string Id(int id) => id.ToString(CultureInfo.InvariantCulture);
}

/// <summary>IdentityServer management API routes (M2M clients and reports).</summary>
public static class IdsRoutes
{
    public const string ClientsSearch = "/api/clients/search";
    public const string ApiRolesReport = "/api/reports/apiroles";
    public const string Health = "/api/health";
    public const string Swagger = "/swagger/v1/swagger.json";

    public static string Client(string clientId)
    {
        ArgumentNullException.ThrowIfNull(clientId);
        return "/api/clients/" + Uri.EscapeDataString(clientId);
    }
}

internal static class ApiHttp
{
    private const string JsonMediaType = "application/json";

    /// <summary>Root-relative routes stay relative so the client base address applies on every platform.</summary>
    public static Uri ToUri(string route)
    {
        ArgumentException.ThrowIfNullOrEmpty(route);
        if (route.StartsWith('/'))
        {
            return new Uri(route, UriKind.Relative);
        }

        return Uri.TryCreate(route, UriKind.Absolute, out var absolute)
            && (absolute.Scheme == Uri.UriSchemeHttps || absolute.Scheme == Uri.UriSchemeHttp)
                ? absolute
                : new Uri(route, UriKind.Relative);
    }

    public static async Task<HttpResponseMessage> SendAsync(
        HttpClient http,
        Func<CancellationToken, Task<string?>> bearer,
        HttpMethod method,
        string route,
        object? body,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(method);
        using var request = new HttpRequestMessage(method, ToUri(route));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(JsonMediaType));
        var accessToken = await bearer(ct);
        if (!string.IsNullOrEmpty(accessToken))
        {
            request.Headers.Authorization = AuthHeaders.Bearer(accessToken);
        }

        if (body is not null)
        {
            request.Content = CreateContent(body);
        }

        return await http.SendAsync(request, ct);
    }

    public static HttpContent CreateContent(object body) => body switch
    {
        HttpContent content => content,
        JsonNode node => new StringContent(node.ToJsonString(ProductJson.Options), Encoding.UTF8, JsonMediaType),
        JsonElement element => new StringContent(element.GetRawText(), Encoding.UTF8, JsonMediaType),
        string raw => new StringContent(raw, Encoding.UTF8, JsonMediaType),
        _ => JsonContent.Create(body, body.GetType(), mediaType: null, options: ProductJson.Options),
    };

    public static async Task<T> ReadAsync<T>(HttpResponseMessage response, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(response);
        var status = ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture);
        Assert.That(response.IsSuccessStatusCode, Is.True, $"expected a success status, received HTTP {status}");
        T? value = default;
        var readable = true;
        try
        {
            value = await response.Content.ReadFromJsonAsync<T>(ProductJson.Options, ct);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            readable = false;
        }

        Assert.That(readable, Is.True, $"HTTP {status} body could not be read as {typeof(T).Name}");
        Assert.That(value is not null, Is.True, $"HTTP {status} body deserialized to null as {typeof(T).Name}");
        return value!;
    }
}

/// <summary>
/// Admin portal API client. Every call returns the raw response; a non-success status never throws.
/// Bodies use JsonSerializerDefaults.Web. Logging happens only in the HTTP handler.
/// </summary>
public sealed class AdminApiClient
{
    private readonly HttpClient _http;
    private readonly Func<CancellationToken, Task<string?>> _bearer;

    public AdminApiClient(HttpClient adminHttp, Func<CancellationToken, Task<string?>> bearer)
    {
        ArgumentNullException.ThrowIfNull(adminHttp);
        ArgumentNullException.ThrowIfNull(bearer);
        _http = adminHttp;
        _bearer = bearer;
    }

    public static JsonSerializerOptions JsonOptions => ProductJson.Options;

    public Task<HttpResponseMessage> SendAsync(HttpMethod method, string route, object? json = null, CancellationToken ct = default) =>
        ApiHttp.SendAsync(_http, _bearer, method, route, json, ct);

    public Task<HttpResponseMessage> GetAsync(string route, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Get, route, null, ct);

    public Task<HttpResponseMessage> PostAsync(string route, object? json, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Post, route, json, ct);

    public Task<HttpResponseMessage> PutAsync(string route, object? json, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Put, route, json, ct);

    public Task<HttpResponseMessage> DeleteAsync(string route, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Delete, route, null, ct);

    public Task<HttpResponseMessage> GetClientAsync(int id, CancellationToken ct = default) =>
        GetAsync(AdminRoutes.Client(id), ct);

    public Task<HttpResponseMessage> CreateClientAsync(ClientCreate body, CancellationToken ct = default) =>
        PostAsync(AdminRoutes.ClientRoot, body, ct);

    public Task<HttpResponseMessage> UpdateClientAsync(object body, CancellationToken ct = default) =>
        PutAsync(AdminRoutes.ClientRoot, body, ct);

    public Task<HttpResponseMessage> DeleteClientAsync(int id, CancellationToken ct = default) =>
        DeleteAsync(AdminRoutes.Client(id), ct);

    public Task<HttpResponseMessage> CloneClientAsync(CloneRequest body, CancellationToken ct = default) =>
        PostAsync(AdminRoutes.ClientClone, body, ct);

    public Task<HttpResponseMessage> QueryAsync(string datasourceRoute, DataSourceRequest request, CancellationToken ct = default) =>
        PostAsync(datasourceRoute, request, ct);

    public Task<HttpResponseMessage> AddPropertyAsync(string root, object body, CancellationToken ct = default) =>
        PostAsync(root, body, ct);

    public Task<HttpResponseMessage> DeletePropertyAsync(string root, int id, CancellationToken ct = default) =>
        DeleteAsync(AdminRoutes.PropertyById(root, id), ct);

    public Task<HttpResponseMessage> GetHistoryAsync(HistoryEntity kind, int id, CancellationToken ct = default) =>
        GetAsync(AdminRoutes.History(kind, id), ct);

    public Task<HttpResponseMessage> PutRoleImportAsync(int clientId, RoleImportBody body, CancellationToken ct = default) =>
        PutAsync(AdminRoutes.RoleImport(clientId), body, ct);

    public Task<HttpResponseMessage> ValidateRoleImportAsync(int clientId, RoleImportBody body, CancellationToken ct = default) =>
        PostAsync(AdminRoutes.RoleImportValidation(clientId), body, ct);

    public Task<HttpResponseMessage> CreateApiResourceAsync(ApiResourceCreate body, CancellationToken ct = default) =>
        PostAsync(AdminRoutes.ApiResourceRoot, body, ct);

    public Task<HttpResponseMessage> DeleteApiResourceAsync(int id, CancellationToken ct = default) =>
        DeleteAsync(AdminRoutes.ApiResource(id), ct);

    public Task<HttpResponseMessage> CreateSystemPermissionAsync(SystemPermissionCreate body, CancellationToken ct = default) =>
        PostAsync(AdminRoutes.SystemPermissionRoot, body, ct);

    public Task<HttpResponseMessage> DeleteSystemPermissionAsync(int id, CancellationToken ct = default) =>
        DeleteAsync(AdminRoutes.SystemPermission(id), ct);

    public Task<HttpResponseMessage> CreateSystemPermissionEnvironmentAsync(SystemPermissionEnvironmentCreate body, CancellationToken ct = default) =>
        PostAsync(AdminRoutes.SystemPermissionEnvironmentRoot, body, ct);

    public Task<HttpResponseMessage> DeleteSystemPermissionEnvironmentAsync(int id, CancellationToken ct = default) =>
        DeleteAsync(AdminRoutes.SystemPermissionEnvironment(id), ct);

    /// <summary>Asserts a success status (only the status appears in the message) and deserializes with JsonSerializerDefaults.Web.</summary>
    public static Task<T> ReadAsync<T>(HttpResponseMessage r, CancellationToken ct = default) => ApiHttp.ReadAsync<T>(r, ct);
}

/// <summary>
/// IdentityServer management API client. Every call returns the raw response; a non-success status never throws.
/// A missing client yields 404 with a plain-text body, not ProblemDetails.
/// </summary>
public sealed class IdsManagementApiClient
{
    private readonly HttpClient _http;
    private readonly Func<CancellationToken, Task<string?>> _bearer;

    public IdsManagementApiClient(HttpClient idsHttp, Func<CancellationToken, Task<string?>> bearer)
    {
        ArgumentNullException.ThrowIfNull(idsHttp);
        ArgumentNullException.ThrowIfNull(bearer);
        _http = idsHttp;
        _bearer = bearer;
    }

    /// <summary>Raw bodies (for example a JsonObject for M2M-006 validation cases) are sent as given.</summary>
    public Task<HttpResponseMessage> SendAsync(HttpMethod method, string route, object? body = null, CancellationToken ct = default) =>
        ApiHttp.SendAsync(_http, _bearer, method, route, body, ct);

    public Task<HttpResponseMessage> SearchClientsAsync(IdsClientSearchRequest request, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Post, IdsRoutes.ClientsSearch, request, ct);

    public Task<HttpResponseMessage> GetClientAsync(string clientId, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Get, IdsRoutes.Client(clientId), null, ct);

    public Task<HttpResponseMessage> GetApiRolesReportAsync(ApiRolesReportRequest request, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Post, IdsRoutes.ApiRolesReport, request, ct);

    public Task<HttpResponseMessage> HealthAsync(CancellationToken ct = default) =>
        SendAsync(HttpMethod.Get, IdsRoutes.Health, null, ct);

    public static Task<T> ReadAsync<T>(HttpResponseMessage r, CancellationToken ct = default) => ApiHttp.ReadAsync<T>(r, ct);
}
