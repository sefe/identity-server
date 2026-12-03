using System.Text.Json;
using IdentityServer.Automation.Api.Infrastructure;
using IdentityServer.Automation.Api.Infrastructure.Contracts;
using IdentityServer.Automation.Shared;

namespace IdentityServer.Automation.Api.Deployed.AdminWrite;

/// <summary>ADMW-008: API resource lifecycle, binding its scope to a client, and the client datasource scope filter.</summary>
[TestFixture]
[Category(Categories.Deployed)]
[Category(Categories.AdminWrite)]
[Category(Categories.Mutating)]
public sealed class ApiResourceLifecycleTests
{
    private const string InvalidName = "Bad.Name";
    private const string ReadSuffix = ".read";
    private const string NameErrorKey = "Name";

    private ApiSuiteContext ctx = null!;
    private AdminApiClient w = null!;
    private CleanupRegistry c = null!;

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        ctx = ApiSuiteContext.For(Categories.AdminWrite);
        w = ctx.AdminAs(ApiSuiteContext.WriterRole);
    }

    [SetUp]
    public void SetUp() => c = new CleanupRegistry(ctx.Settings);

    [TearDown]
    public async Task TearDown()
    {
        var leftovers = await c.RunAsync();
        CleanupRegistry.AssertNoLeftovers(leftovers);
    }

    [Test]
    [Description("ADMW-008")]
    public async Task Api_resource_scope_binds_to_client()
    {
        var (id, api) = await AdminWriteData.CreateApiResourceAsync(ctx, c);
        using (var read = await w.GetAsync(AdminRoutes.ApiResource(id)))
        {
            Assert.That((int)read.StatusCode, Is.EqualTo(200), "ADMW-008: GET " + AdminRoutes.ApiResource(id));
            var resource = await AdminApiClient.ReadAsync<ApiResourceRead>(read);
            Assert.That(resource.Name, Is.EqualTo(api), "ADMW-008: created API resource name");
        }

        await AssertInvalidNameRejectedAsync();

        var scope = api + ReadSuffix;
        var apiScopeId = await AdminWriteData.AddApiScopeAsync(ctx, id, scope, c);
        Assert.That(apiScopeId, Is.GreaterThan(0), "ADMW-008: API scope id");

        var cl = await AdminWriteData.CreateClientAsync(ctx, w, c);
        var clientScopeId = await AdminWriteData.AddClientScopeAsync(ctx, cl.Id, scope, c);
        Assert.That(clientScopeId, Is.GreaterThan(0), "ADMW-008: client scope id");

        using (var query = await w.QueryAsync(AdminRoutes.ClientDatasourceScope(scope), DataSourceRequest.FirstPage(10)))
        {
            Assert.That((int)query.StatusCode, Is.EqualTo(200), "ADMW-008: POST " + AdminRoutes.ClientDatasourceScope(scope));
            var envelope = await AdminApiClient.ReadAsync<DataEnvelope<ClientShortRead>>(query);
            Assert.That(envelope.TotalItemCount, Is.EqualTo(1), "ADMW-008: clients bound to the scope (totalItemCount)");
            var rows = envelope.CurrentPageData ?? Array.Empty<ClientShortRead>();
            Assert.That(rows, Has.Count.EqualTo(1), "ADMW-008: rows returned by the scope filter");
            Assert.That(rows[0].ClientId, Is.EqualTo(cl.ClientId), "ADMW-008: client bound to the scope");
        }

        using (var deletedClient = await w.DeleteClientAsync(cl.Id))
        {
            Assert.That((int)deletedClient.StatusCode, Is.EqualTo(200), "ADMW-008: DELETE " + AdminRoutes.Client(cl.Id));
        }

        using (var deletedApi = await w.DeleteApiResourceAsync(id))
        {
            Assert.That((int)deletedApi.StatusCode, Is.EqualTo(200), "ADMW-008: DELETE " + AdminRoutes.ApiResource(id));
        }

        using (var gone = await w.GetAsync(AdminRoutes.ApiResource(id)))
        {
            Assert.That((int)gone.StatusCode, Is.EqualTo(404), "ADMW-008: GET deleted " + AdminRoutes.ApiResource(id));
        }
    }

    private async Task AssertInvalidNameRejectedAsync()
    {
        using var r = await w.CreateApiResourceAsync(
            new ApiResourceCreate(InvalidName, InvalidName + " api", null, ctx.SystemPermissionEnvironmentId, true));
        var body = await r.Content.ReadAsStringAsync();
        if (r.IsSuccessStatusCode)
        {
            if (TryReadId(body, out var acceptedId))
            {
                RegisterApiResourceDelete(acceptedId);
            }

            Assert.Fail("ADMW-008: invalid API resource name accepted");
        }

        Assert.That((int)r.StatusCode, Is.EqualTo(400), "ADMW-008: invalid API resource name status");
        Assert.That(HasErrorKey(body, NameErrorKey), Is.True, "ADMW-008: validation errors contain the Name key");
    }

    private void RegisterApiResourceDelete(int resourceId)
    {
        var route = AdminRoutes.ApiResource(resourceId);
        c.Register(route, async ct =>
        {
            using var response = await w.DeleteApiResourceAsync(resourceId, ct);
            var status = (int)response.StatusCode;
            if (response.IsSuccessStatusCode || status == 404)
            {
                return;
            }

            throw new InvalidOperationException("cleanup DELETE " + route + " returned HTTP " + status);
        });
    }

    private static bool TryReadId(string body, out int id)
    {
        id = 0;
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("id", out var property)
                && property.ValueKind == JsonValueKind.Number
                && property.TryGetInt32(out id);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool HasErrorKey(string body, string key)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("errors", out var errors)
                && errors.ValueKind == JsonValueKind.Object
                && errors.EnumerateObject().Any(p => string.Equals(p.Name, key, StringComparison.OrdinalIgnoreCase));
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
