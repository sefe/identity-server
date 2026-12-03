using System.Globalization;
using System.Net;
using System.Text.Json;
using IdentityServer.Automation.Api.Infrastructure;
using IdentityServer.Automation.Api.Infrastructure.Contracts;
using IdentityServer.Automation.Shared;

namespace IdentityServer.Automation.Api.Deployed.AdminWrite;

/// <summary>
/// ADMW-010 environment isolation and ADMW-011 blank system permission. Every cleanup deletion uses the Admin persona and tolerates 404.
/// </summary>
[TestFixture]
[Category(Categories.Deployed)]
[Category(Categories.AdminWrite)]
[Category(Categories.Mutating)]
public sealed class EnvironmentIsolationTests
{
    private const string DevelopmentEnvironment = "Development";
    private const string ClientCredentialsGrant = "client_credentials";
    private const string WriterPrerequisite = "PREREQ_INVALID:ADMIN_WRITER_USERNAME";
    private const int DatasourcePageSize = 100;
    private const int MaxDatasourcePages = 500;

    private ApiSuiteContext _ctx = null!;
    private AdminApiClient _admin = null!;
    private AdminApiClient _writer = null!;
    private AdminApiClient _reader = null!;
    private CleanupRegistry? _cleanup;

    private CleanupRegistry Cleanup => _cleanup ?? throw new InvalidOperationException("cleanup registry not initialised");

    [SetUp]
    public void SetUp()
    {
        _cleanup = null;
        _ctx = ApiSuiteContext.For(Categories.AdminWrite);
        _admin = _ctx.AdminAs(ApiSuiteContext.AdminRole);
        _writer = _ctx.AdminAs(ApiSuiteContext.WriterRole);
        _reader = _ctx.AdminAs(ApiSuiteContext.ReaderRole);
        _cleanup = new CleanupRegistry(_ctx.Settings);
    }

    [TearDown]
    public async Task TearDown()
    {
        var cleanup = _cleanup;
        _cleanup = null;
        if (cleanup is null)
        {
            return;
        }

        var leftovers = await cleanup.RunAsync(CancellationToken.None);
        CleanupRegistry.AssertNoLeftovers(leftovers);
    }

    [Test]
    [Description("ADMW-010")]
    public async Task Writer_cannot_write_into_unassigned_environment()
    {
        int spId;
        using (var spResponse = await _admin.CreateSystemPermissionAsync(new SystemPermissionCreate(_ctx.Namer.Next("sp"), null)))
        {
            spId = await RegisterCreatedAsync(
                spResponse,
                "ADMW-010: admin POST " + AdminRoutes.SystemPermissionRoot,
                AdminRoutes.SystemPermission,
                (admin, id, ct) => admin.DeleteSystemPermissionAsync(id, ct));
        }

        var envId = await CreateDevelopmentEnvironmentAsync(spId);

        if (await WriterSeesEnvironmentAsync(envId))
        {
            Assert.Fail(WriterPrerequisite);
        }

        var writerClientId = _ctx.Namer.Next("cl");
        using (var writerResponse = await _writer.CreateClientAsync(NewClient(writerClientId, envId)))
        {
            if (writerResponse.IsSuccessStatusCode)
            {
                var unexpectedId = IntProperty(await ReadJsonAsync(writerResponse), "id");
                if (unexpectedId is int strayId)
                {
                    RegisterAdminDelete(AdminRoutes.Client(strayId), (admin, ct) => admin.DeleteClientAsync(strayId, ct));
                }

                Assert.Fail("ADMW-010: writer created a client in an unassigned environment");
            }

            await ProblemDetailsAssert.AssertProblemAsync(writerResponse, HttpStatusCode.Forbidden, ProblemDetailsAssert.Titles.Unauthorized);
        }

        var xClientId = _ctx.Namer.Next("cl");
        int xId;
        using (var xResponse = await _admin.CreateClientAsync(NewClient(xClientId, envId)))
        {
            xId = await RegisterCreatedAsync(
                xResponse,
                "ADMW-010: admin POST " + AdminRoutes.ClientRoot,
                AdminRoutes.Client,
                (admin, id, ct) => admin.DeleteClientAsync(id, ct));
        }

        Assert.That(await CountClientsAsync(_admin, xClientId), Is.EqualTo(1), "ADMW-010: admin " + AdminRoutes.ClientDatasource + " totalItemCount");
        Assert.That(await CountClientsAsync(_reader, xClientId), Is.EqualTo(0), "ADMW-010: reader " + AdminRoutes.ClientDatasource + " totalItemCount");

        using var readerGet = await _reader.GetClientAsync(xId);
        Assert.That((int)readerGet.StatusCode, Is.EqualTo(403), "ADMW-010: reader GET " + AdminRoutes.Client(xId));
    }

    [Test]
    [Description("ADMW-011")]
    public async Task Writer_creates_and_deletes_blank_system_permission()
    {
        int id;
        using (var created = await _writer.CreateSystemPermissionAsync(new SystemPermissionCreate(_ctx.Namer.Next("sp"), null)))
        {
            id = await RegisterCreatedAsync(
                created,
                "ADMW-011: writer POST " + AdminRoutes.SystemPermissionRoot,
                AdminRoutes.SystemPermission,
                (admin, spId, ct) => admin.DeleteSystemPermissionAsync(spId, ct));
        }

        using (var deleted = await _writer.DeleteSystemPermissionAsync(id))
        {
            Assert.That((int)deleted.StatusCode, Is.EqualTo(200), "ADMW-011: writer DELETE " + AdminRoutes.SystemPermission(id));
        }

        using var read = await _writer.GetAsync(AdminRoutes.SystemPermission(id));
        Assert.That((int)read.StatusCode, Is.EqualTo(404), "ADMW-011: writer GET " + AdminRoutes.SystemPermission(id));
    }

    private static ClientCreate NewClient(string clientId, int environmentId) =>
        new(clientId, clientId + " name", new[] { ClientCredentialsGrant }, environmentId, ClientAccessTokenTypes.Jwt);

    private async Task<int> CreateDevelopmentEnvironmentAsync(int spId)
    {
        const string operation = "ADMW-010: admin POST " + AdminRoutes.SystemPermissionEnvironmentRoot;
        using var response = await _admin.CreateSystemPermissionEnvironmentAsync(new SystemPermissionEnvironmentCreate(DevelopmentEnvironment, spId));
        var status = (int)response.StatusCode;
        int? envId = null;
        if (response.IsSuccessStatusCode)
        {
            envId = DevelopmentEnvironmentId(await ReadJsonAsync(response));
            if (envId is int id)
            {
                RegisterAdminDelete(AdminRoutes.SystemPermissionEnvironment(id), (admin, ct) => admin.DeleteSystemPermissionEnvironmentAsync(id, ct));
            }
        }

        Assert.That(status, Is.EqualTo(200), operation);
        if (envId is null)
        {
            Assert.Fail("ADMW-010: environment not returned");
        }

        return envId!.Value;
    }

    private async Task<bool> WriterSeesEnvironmentAsync(int envId)
    {
        var request = DataSourceRequest.FirstPage(DatasourcePageSize);
        for (var page = 0; page < MaxDatasourcePages; page++)
        {
            using var response = await _writer.QueryAsync(AdminRoutes.SystemPermissionEnvironmentDatasource, request);
            var envelope = await AdminApiClient.ReadAsync<DataEnvelope<SystemPermissionEnvironmentRead>>(response);
            var rows = envelope.CurrentPageData ?? Array.Empty<SystemPermissionEnvironmentRead>();
            if (rows.Any(row => row.Id == envId))
            {
                return true;
            }

            if (rows.Count == 0 || !request.HasMorePages(envelope.TotalItemCount))
            {
                return false;
            }

            request = request.NextPage();
        }

        Assert.Fail("ADMW-010: writer " + AdminRoutes.SystemPermissionEnvironmentDatasource + " paging did not terminate");
        return true;
    }

    private static async Task<int> CountClientsAsync(AdminApiClient caller, string clientId)
    {
        using var response = await caller.QueryAsync(
            AdminRoutes.ClientDatasource,
            DataSourceRequest.FilteredBy("ClientId", FilterOperators.IsEqualTo, clientId, 10));
        var envelope = await AdminApiClient.ReadAsync<DataEnvelope<ClientShortRead>>(response);
        return envelope.TotalItemCount;
    }

    /// <summary>Registers the Admin deletion as soon as a 2xx carries an id, then asserts exactly 200 and an integer id.</summary>
    private async Task<int> RegisterCreatedAsync(
        HttpResponseMessage response,
        string operation,
        Func<int, string> route,
        Func<AdminApiClient, int, CancellationToken, Task<HttpResponseMessage>> delete)
    {
        var status = (int)response.StatusCode;
        int? createdId = null;
        if (response.IsSuccessStatusCode)
        {
            createdId = IntProperty(await ReadJsonAsync(response), "id");
            if (createdId is int id)
            {
                RegisterAdminDelete(route(id), (admin, ct) => delete(admin, id, ct));
            }
        }

        Assert.That(status, Is.EqualTo(200), operation);
        Assert.That(createdId.HasValue, Is.True, operation + ": response has no integer id");
        return createdId!.Value;
    }

    private void RegisterAdminDelete(string route, Func<AdminApiClient, CancellationToken, Task<HttpResponseMessage>> delete)
    {
        var admin = _admin;
        Cleanup.Register(route, async ct =>
        {
            using var response = await delete(admin, ct);
            var status = (int)response.StatusCode;
            if (response.IsSuccessStatusCode || status == 404)
            {
                return;
            }

            throw new InvalidOperationException(
                $"cleanup DELETE {route} returned HTTP {status.ToString(CultureInfo.InvariantCulture)}");
        });
    }

    private static int? DevelopmentEnvironmentId(JsonElement? systemPermission)
    {
        if (systemPermission is not { ValueKind: JsonValueKind.Object } root
            || !root.TryGetProperty("environments", out var environments)
            || environments.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var matches = environments.EnumerateArray()
            .Where(element => element.ValueKind == JsonValueKind.Object
                && element.TryGetProperty("environment", out var name)
                && name.ValueKind == JsonValueKind.String
                && string.Equals(name.GetString(), DevelopmentEnvironment, StringComparison.Ordinal))
            .Select(element => IntProperty(element, "id"))
            .ToList();
        return matches.Count == 1 ? matches[0] : null;
    }

    private static async Task<JsonElement?> ReadJsonAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        try
        {
            using var document = JsonDocument.Parse(text);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static int? IntProperty(JsonElement? element, string name) =>
        element is { ValueKind: JsonValueKind.Object } value
        && value.TryGetProperty(name, out var property)
        && property.ValueKind == JsonValueKind.Number
        && property.TryGetInt32(out var number)
            ? number
            : null;
}
