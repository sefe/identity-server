using System.Globalization;
using System.Text.Json;
using IdentityServer.Automation.Api.Infrastructure;
using IdentityServer.Automation.Api.Infrastructure.Contracts;
using IdentityServer.Automation.Shared;

namespace IdentityServer.Automation.Api.Deployed.AdminWrite;

/// <summary>
/// RISK-SEC-02: a plaintext client or API resource secret is returned once at creation and never again by the Admin
/// or IdentityServer APIs. Secret text is only ever checked through SecretAssert; messages carry routes only.
/// </summary>
[TestFixture]
[Category(Categories.Deployed)]
[Category(Categories.AdminWrite)]
[Category(Categories.Mutating)]
public sealed class SecretExposureTests
{
    private const int PreviewMaxLength = 4;
    private const int SecretValidityYears = 1;
    private const int Ok = 200;
    private const int NotFound = 404;

    private ApiSuiteContext _ctx = null!;
    private TimeSpan _max;
    private CleanupRegistry _c = null!;

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        _ctx = ApiSuiteContext.For(Categories.AdminWrite);
        _max = TimeSpan.FromSeconds(PrerequisiteGuard.ConfigPropagationMaxSeconds(_ctx.Settings));
    }

    [SetUp]
    public void SetUp() => _c = new CleanupRegistry(_ctx.Settings);

    [TearDown]
    public async Task TearDownAsync()
    {
        var leftovers = await _c.RunAsync();
        CleanupRegistry.AssertNoLeftovers(leftovers);
    }

    [Test]
    public async Task Secrets_are_never_re_exposed()
    {
        var ctx = _ctx;
        var w = ctx.AdminAs(ApiSuiteContext.WriterRole);

        var client = await AdminWriteData.CreateClientAsync(ctx, w, _c);
        var (clientSecretId, v1) = await AdminWriteData.CreateClientSecretAsync(ctx, client, _c, ctx.Namer.Next("sec"), SecretValidityYears);
        var (apiId, apiName) = await AdminWriteData.CreateApiResourceAsync(ctx, _c);
        var (apiSecretId, v2) = await CreateApiResourceSecretAsync(w, apiId, ctx.Namer.Next("sec"));
        var secrets = new[] { v1, v2 };

        Assert.That(IsRegistered(v1), Is.True, "client secret value is not registered for redaction");
        Assert.That(IsRegistered(v2), Is.True, "api resource secret value is not registered for redaction");

        var clientRoute = AdminRoutes.Client(client.Id);
        var clientBody = await ReadOkBodyAsync(w.GetClientAsync(client.Id), clientRoute);
        AssertNotExposed(clientBody, clientRoute, secrets);
        var clientRead = Deserialize<ClientRead>(clientBody, clientRoute);
        var clientSecrets = clientRead.ClientSecrets ?? Array.Empty<SecretRead>();
        AssertNotExposed(JsonSerializer.Serialize(clientSecrets, ProductJson.Options), clientRoute + " clientSecrets", secrets);
        var listedClientSecret = clientSecrets.FirstOrDefault(s => s.Id == clientSecretId);
        Assert.That(listedClientSecret is not null, Is.True, $"{clientRoute}: created secret is not listed");
        AssertPreview(listedClientSecret!.Preview, v1, clientRoute);

        var apiRoute = AdminRoutes.ApiResource(apiId);
        var apiBody = await ReadOkBodyAsync(w.GetAsync(apiRoute), apiRoute);
        AssertNotExposed(apiBody, apiRoute, secrets);
        var apiRead = Deserialize<ApiResourceRead>(apiBody, apiRoute);
        Assert.That(string.Equals(apiRead.Name, apiName, StringComparison.Ordinal), Is.True, $"{apiRoute}: name differs from the created name");
        var apiSecrets = apiRead.Secrets ?? Array.Empty<SecretRead>();
        AssertNotExposed(JsonSerializer.Serialize(apiSecrets, ProductJson.Options), apiRoute + " secrets", secrets);
        var listedApiSecret = apiSecrets.FirstOrDefault(s => s.Id == apiSecretId);
        Assert.That(listedApiSecret is not null, Is.True, $"{apiRoute}: created secret is not listed");
        AssertPreview(listedApiSecret!.Preview, v2, apiRoute);

        var clientDsBody = await ReadOkBodyAsync(
            w.QueryAsync(AdminRoutes.ClientDatasource, DataSourceRequest.FilteredBy("ClientId", FilterOperators.IsEqualTo, client.ClientId)),
            AdminRoutes.ClientDatasource);
        AssertNotExposed(clientDsBody, AdminRoutes.ClientDatasource, secrets);
        var clientDs = Deserialize<DataEnvelope<ClientShortRead>>(clientDsBody, AdminRoutes.ClientDatasource);
        Assert.That(clientDs.TotalItemCount, Is.EqualTo(1), $"{AdminRoutes.ClientDatasource}: filtered row count");

        var apiDsBody = await ReadOkBodyAsync(
            w.QueryAsync(AdminRoutes.ApiResourceDatasource, DataSourceRequest.FilteredBy("Name", FilterOperators.IsEqualTo, apiName)),
            AdminRoutes.ApiResourceDatasource);
        AssertNotExposed(apiDsBody, AdminRoutes.ApiResourceDatasource, secrets);
        var apiDs = Deserialize<DataEnvelope<JsonElement>>(apiDsBody, AdminRoutes.ApiResourceDatasource);
        Assert.That(apiDs.TotalItemCount, Is.EqualTo(1), $"{AdminRoutes.ApiResourceDatasource}: filtered row count");

        var clientHistoryRoute = AdminRoutes.History(HistoryEntity.Application, client.Id);
        var clientHistoryBody = await ReadOkBodyAsync(w.GetHistoryAsync(HistoryEntity.Application, client.Id), clientHistoryRoute);
        AssertNotExposed(clientHistoryBody, clientHistoryRoute, secrets);

        var apiHistoryRoute = AdminRoutes.History(HistoryEntity.ApiResource, apiId);
        var apiHistoryBody = await ReadOkBodyAsync(w.GetHistoryAsync(HistoryEntity.ApiResource, apiId), apiHistoryRoute);
        AssertNotExposed(apiHistoryBody, apiHistoryRoute, secrets);

        var cloneClientId = ctx.Namer.Next("cl");
        var cloneBody = await CloneAsync(w, new CloneRequest(client.Id, cloneClientId, cloneClientId + " name", ctx.SystemPermissionEnvironmentId));
        AssertNotExposed(cloneBody.Body, AdminRoutes.ClientClone, secrets);
        var cloneRoute = AdminRoutes.Client(cloneBody.Id);
        var cloneGetBody = await ReadOkBodyAsync(w.GetClientAsync(cloneBody.Id), cloneRoute);
        AssertNotExposed(cloneGetBody, cloneRoute, secrets);
        var cloneRead = Deserialize<ClientRead>(cloneGetBody, cloneRoute);
        Assert.That(string.Equals(cloneRead.ClientId, cloneClientId, StringComparison.Ordinal), Is.True, $"{cloneRoute}: clone client id differs from the requested id");
        Assert.That(cloneRead.ClientSecrets?.Count ?? 0, Is.EqualTo(0), $"{cloneRoute}: clone secret count");

        var validationRoute = AdminRoutes.RoleImportValidation(client.Id);
        var importBody = new RoleImportBody(
            null,
            new[]
            {
                new RoleImportRole(
                    ctx.Namer.NextCompact("ro"),
                    new[] { new RoleImportMapping(RoleMapTypes.SecurityGroup, Guid.NewGuid().ToString("D"), null) }),
            },
            RoleImportBody.ImportAdd);
        var validationBody = await ReadOkBodyAsync(w.ValidateRoleImportAsync(client.Id, importBody), validationRoute);
        AssertNotExposed(validationBody, validationRoute, secrets);

        var ids = ctx.IdsAs(ApiSuiteContext.M2MCaller);
        var idsClientRoute = IdsRoutes.Client(client.ClientId);
        var idsClient = await Poll.AssertEventuallyAsync(
            idsClientRoute + " visible to m2m",
            async ct =>
            {
                using var r = await ids.GetClientAsync(client.ClientId, ct);
                var status = (int)r.StatusCode;
                var body = await r.Content.ReadAsStringAsync(ct);
                return new IdsObservation(status, body, status == Ok);
            },
            o => o.Visible,
            _max,
            describe: o => o.ToString());
        AssertNotExposed(idsClient.Body, idsClientRoute, secrets);

        var idsSearch = await Poll.AssertEventuallyAsync(
            IdsRoutes.ClientsSearch + " lists the client",
            async ct =>
            {
                using var r = await ids.SearchClientsAsync(new IdsClientSearchRequest(client.ClientId), ct);
                var status = (int)r.StatusCode;
                var body = await r.Content.ReadAsStringAsync(ct);
                return new IdsObservation(status, body, status == Ok && SearchListsClient(body, client.ClientId));
            },
            o => o.Visible,
            _max,
            describe: o => o.ToString());
        AssertNotExposed(idsSearch.Body, IdsRoutes.ClientsSearch, secrets);
    }

    private async Task<(int Id, string Value)> CreateApiResourceSecretAsync(AdminApiClient w, int apiId, string description)
    {
        var root = AdminRoutes.ApiResourceSecret;
        using var response = await w.AddPropertyAsync(root, new ApiResourceSecretCreate(apiId, description, SecretValidityYears));
        var status = (int)response.StatusCode;
        Assert.That(response.IsSuccessStatusCode, Is.True, $"{root}: expected a 2xx status, received HTTP {Status(status)}");

        var text = await response.Content.ReadAsStringAsync();
        var hasId = false;
        var id = 0;
        string? value = null;
        try
        {
            using var document = JsonDocument.Parse(text);
            var json = document.RootElement;
            hasId = TryGetInt(json, "id", out id);
            value = TryGetString(json, "value");
        }
        catch (JsonException)
        {
            hasId = false;
        }

        if (!string.IsNullOrEmpty(value))
        {
            SecretRegistry.Register(value);
        }

        if (hasId)
        {
            var secretId = id;
            RegisterWriterDelete(AdminRoutes.PropertyById(root, secretId), (a, ct) => a.DeletePropertyAsync(root, secretId, ct));
        }

        Assert.That(hasId, Is.True, $"{root}: response has no integer id");
        Assert.That(string.IsNullOrEmpty(value), Is.False, $"{root}: response has no secret value");
        return (id, value!);
    }

    private async Task<(int Id, string Body)> CloneAsync(AdminApiClient w, CloneRequest request)
    {
        var route = AdminRoutes.ClientClone;
        using var response = await w.CloneClientAsync(request);
        var status = (int)response.StatusCode;
        var text = await response.Content.ReadAsStringAsync();
        var hasId = false;
        var id = 0;
        if (response.IsSuccessStatusCode)
        {
            hasId = TryReadId(text, out id);
            if (hasId)
            {
                var cloneId = id;
                RegisterWriterDelete(AdminRoutes.Client(cloneId), (a, ct) => a.DeleteClientAsync(cloneId, ct));
            }
        }

        Assert.That(status, Is.EqualTo(Ok), $"{route}: status");
        Assert.That(hasId, Is.True, $"{route}: response has no integer id");
        return (id, text);
    }

    private void RegisterWriterDelete(string route, Func<AdminApiClient, CancellationToken, Task<HttpResponseMessage>> delete)
    {
        var ctx = _ctx;
        _c.Register(route, async ct =>
        {
            using var response = await delete(ctx.AdminAs(ApiSuiteContext.WriterRole), ct);
            var status = (int)response.StatusCode;
            if (response.IsSuccessStatusCode || status == NotFound)
            {
                return;
            }

            throw new InvalidOperationException($"cleanup DELETE {route} returned HTTP {Status(status)}");
        });
    }

    private static async Task<string> ReadOkBodyAsync(Task<HttpResponseMessage> call, string where)
    {
        using var response = await call;
        Assert.That((int)response.StatusCode, Is.EqualTo(Ok), $"{where}: status");
        return await response.Content.ReadAsStringAsync();
    }

    private static void AssertNotExposed(string? body, string where, IReadOnlyList<string> secrets)
    {
        foreach (var secret in secrets)
        {
            SecretAssert.NotExposed(body, secret, where);
        }
    }

    private static void AssertPreview(string? preview, string secret, string where)
    {
        var shown = preview ?? string.Empty;
        Assert.That(shown.Length, Is.LessThanOrEqualTo(PreviewMaxLength), $"{where}: secret preview length");
        Assert.That(secret.StartsWith(shown, StringComparison.Ordinal), Is.True, $"{where}: secret preview is not a prefix of the secret");
    }

    private static bool IsRegistered(string secret) =>
        SecretRegistry.Snapshot().Any(s => string.Equals(s, secret, StringComparison.Ordinal));

    private static T Deserialize<T>(string body, string where)
        where T : class
    {
        T? value = null;
        var readable = true;
        try
        {
            value = JsonSerializer.Deserialize<T>(body, ProductJson.Options);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            readable = false;
        }

        Assert.That(readable && value is not null, Is.True, $"{where}: body could not be read as {typeof(T).Name}");
        return value!;
    }

    private static bool SearchListsClient(string body, string clientId)
    {
        try
        {
            var result = JsonSerializer.Deserialize<SearchResult<ClientSearchItem>>(body, ProductJson.Options);
            return result?.Items is not null
                && result.Items.Any(i => string.Equals(i.ClientId, clientId, StringComparison.Ordinal));
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            return false;
        }
    }

    private static bool TryReadId(string text, out int id)
    {
        id = 0;
        try
        {
            using var document = JsonDocument.Parse(text);
            return TryGetInt(document.RootElement, "id", out id);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryGetInt(JsonElement json, string name, out int value)
    {
        value = 0;
        return json.ValueKind == JsonValueKind.Object
            && json.TryGetProperty(name, out var property)
            && property.ValueKind == JsonValueKind.Number
            && property.TryGetInt32(out value);
    }

    private static string? TryGetString(JsonElement json, string name) =>
        json.ValueKind == JsonValueKind.Object
            && json.TryGetProperty(name, out var property)
            && property.ValueKind == JsonValueKind.String
                ? property.GetString()
                : null;

    private static string Status(int status) => status.ToString(CultureInfo.InvariantCulture);

    private sealed record IdsObservation(int Status, string Body, bool Visible)
    {
        public override string ToString() => "HTTP " + Status.ToString(CultureInfo.InvariantCulture) + ", visible " + (Visible ? "true" : "false");
    }
}
