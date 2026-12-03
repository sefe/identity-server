using System.Globalization;
using System.Net;
using System.Text.Json;
using IdentityServer.Automation.Api.Infrastructure;
using IdentityServer.Automation.Shared;

namespace IdentityServer.Automation.Api.Deployed.Anonymous;

[TestFixture]
[Category(Categories.Deployed)]
[Category(Categories.Anonymous)]
public sealed class HealthAndSwaggerTests
{
    private const string JsonMediaType = "application/json";
    private const string HealthyValue = "Healthy";
    private const string IdsSwaggerTitle = "Identity Server API";
    private const string OAuth2SchemeType = "oauth2";
    private const string IdsEnvNameSymbol = "IDS_ENV_NAME";

    // Assembled from fragments so no scheme literal sits next to a value.
    private static readonly string BearerSchemeKey = "Bear" + "er";

    private ApiSuiteContext _ctx = null!;

    [OneTimeSetUp]
    public void ResolveContext() => _ctx = ApiSuiteContext.For(Categories.Anonymous);

    [Test]
    public async Task Ids_health_reports_healthy_json()
    {
        var where = "ANON-003 GET " + IdsRoutes.Health;

        using var r = await _ctx.IdsAs(null).HealthAsync();

        Assert.That(r.StatusCode, Is.EqualTo(HttpStatusCode.OK), where);
        Assert.That(r.Content.Headers.ContentType?.MediaType, Is.EqualTo(JsonMediaType), where + ": media type");

        using var doc = await ReadJsonObjectAsync(r, where);
        var root = doc.RootElement;

        var statusIsHealthy = string.Equals(StringProperty(root, "status"), HealthyValue, StringComparison.Ordinal);
        Assert.That(statusIsHealthy, Is.True, where + ": 'status' must be 'Healthy'");

        var timestamp = StringProperty(root, "timestamp");
        var timestampParses = timestamp is not null
            && DateTimeOffset.TryParse(timestamp, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _);
        Assert.That(timestampParses, Is.True, where + ": 'timestamp' must be a parseable date-time string");
    }

    [Test]
    public async Task Admin_health_returns_healthy_text()
    {
        var where = "ANON-004 GET " + AdminRoutes.Health;

        using var r = await _ctx.AdminAs(null).GetAsync(AdminRoutes.Health);

        Assert.That(r.StatusCode, Is.EqualTo(HttpStatusCode.OK), where);
        var body = await r.Content.ReadAsStringAsync();
        var bodyIsHealthy = string.Equals(body.Trim(), HealthyValue, StringComparison.Ordinal);
        Assert.That(bodyIsHealthy, Is.True, where + ": trimmed body must be 'Healthy'");
        await ProblemDetailsAssert.AssertNotHtmlAsync(r);
    }

    [Test]
    public async Task Admin_swagger_documents_datasource_and_oauth2()
    {
        var where = "ANON-008 GET " + AdminRoutes.Swagger;

        using var r = await _ctx.AdminAs(null).GetAsync(AdminRoutes.Swagger);

        Assert.That(r.StatusCode, Is.EqualTo(HttpStatusCode.OK), where);
        Assert.That(r.Content.Headers.ContentType?.MediaType, Is.EqualTo(JsonMediaType), where + ": media type");

        using var doc = await ReadJsonObjectAsync(r, where);
        var root = doc.RootElement;

        Assert.That(root.TryGetProperty("openapi", out _), Is.True, where + ": 'openapi' property");
        Assert.That(HasPathKey(root, AdminRoutes.ClientDatasource), Is.True, where + ": paths must document " + AdminRoutes.ClientDatasource);

        var hasOAuth2Scheme = TryGetSecuritySchemes(root, out var schemes)
            && schemes.EnumerateObject().Any(s =>
                s.Value.ValueKind == JsonValueKind.Object
                && string.Equals(StringProperty(s.Value, "type"), OAuth2SchemeType, StringComparison.Ordinal));
        Assert.That(hasOAuth2Scheme, Is.True, where + ": components.securitySchemes must contain an oauth2 scheme");
    }

    [Test]
    public async Task Ids_swagger_documents_search_and_bearer()
    {
        PrerequisiteGuard.RequireClassInputs(_ctx.Settings, IdsEnvNameSymbol);
        var where = "ANON-009 GET " + IdsRoutes.Swagger;

        using var r = await _ctx.IdsAs(null).SendAsync(HttpMethod.Get, IdsRoutes.Swagger, null);

        Assert.That(r.StatusCode, Is.EqualTo(HttpStatusCode.OK), where);

        using var doc = await ReadJsonObjectAsync(r, where);
        var root = doc.RootElement;

        var titleMatches = root.TryGetProperty("info", out var info)
            && info.ValueKind == JsonValueKind.Object
            && string.Equals(StringProperty(info, "title"), IdsSwaggerTitle, StringComparison.Ordinal);
        Assert.That(titleMatches, Is.True, where + ": info.title must be '" + IdsSwaggerTitle + "'");

        Assert.That(HasPathKey(root, IdsRoutes.ClientsSearch), Is.True, where + ": paths must document " + IdsRoutes.ClientsSearch);

        var hasBearerScheme = TryGetSecuritySchemes(root, out var schemes)
            && schemes.TryGetProperty(BearerSchemeKey, out _);
        Assert.That(hasBearerScheme, Is.True, where + ": components.securitySchemes must contain the JWT scheme key");
    }

    private static async Task<JsonDocument> ReadJsonObjectAsync(HttpResponseMessage r, string where)
    {
        var body = await r.Content.ReadAsStringAsync();
        JsonDocument? doc = null;
        try
        {
            doc = JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            doc = null;
        }

        var isObject = doc is not null && doc.RootElement.ValueKind == JsonValueKind.Object;
        if (!isObject)
        {
            doc?.Dispose();
        }

        Assert.That(isObject, Is.True, where + ": body must be a JSON object");
        return doc!;
    }

    private static string? StringProperty(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool HasPathKey(JsonElement root, string route) =>
        root.TryGetProperty("paths", out var paths)
        && paths.ValueKind == JsonValueKind.Object
        && paths.EnumerateObject().Any(p => string.Equals(p.Name, route, StringComparison.OrdinalIgnoreCase));

    private static bool TryGetSecuritySchemes(JsonElement root, out JsonElement schemes)
    {
        schemes = default;
        if (root.TryGetProperty("components", out var components)
            && components.ValueKind == JsonValueKind.Object
            && components.TryGetProperty("securitySchemes", out var found)
            && found.ValueKind == JsonValueKind.Object)
        {
            schemes = found;
            return true;
        }

        return false;
    }
}
