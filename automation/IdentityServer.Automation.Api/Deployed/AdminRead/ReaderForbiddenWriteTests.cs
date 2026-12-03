using System.Text.Json.Nodes;
using IdentityServer.Automation.Api.Infrastructure;
using IdentityServer.Automation.Api.Infrastructure.Contracts;
using IdentityServer.Automation.Shared;

namespace IdentityServer.Automation.Api.Deployed.AdminRead;

/// <summary>
/// ADMR-005: every Reader write attempt is forbidden. Probes carry invalid bodies and target a non-existent id,
/// so even a broken authorization layer cannot persist data or touch a real entity (SR-02/SR-11).
/// </summary>
[TestFixture]
[Category(Categories.Deployed)]
[Category(Categories.AdminRead)]
public sealed class ReaderForbiddenWriteTests
{
    private const int NonExistentId = int.MaxValue;
    private const int ForbiddenStatus = 403;

    private static IEnumerable<TestCaseData> WriteProbes()
    {
        yield return Probe(HttpMethod.Post, AdminRoutes.ClientRoot, new JsonObject());
        yield return Probe(
            HttpMethod.Put,
            AdminRoutes.ClientRoot,
            new JsonObject { ["id"] = NonExistentId, ["clientId"] = string.Empty });
        yield return Probe(HttpMethod.Delete, AdminRoutes.Client(NonExistentId), null);
        yield return Probe(
            HttpMethod.Post,
            AdminRoutes.ClientSecret,
            new JsonObject { ["clientId"] = NonExistentId, ["description"] = string.Empty, ["validityPeriodYears"] = 0 });
        yield return Probe(HttpMethod.Put, AdminRoutes.RoleImport(NonExistentId), new JsonObject { ["roles"] = new JsonArray() });
        yield return Probe(HttpMethod.Post, AdminRoutes.SystemPermissionRoot, new JsonObject { ["name"] = "Bad Name!" });
    }

    [TestCaseSource(nameof(WriteProbes))]
    public async Task Reader_write_routes_are_forbidden(HttpMethod method, string route, JsonObject? body)
    {
        var ctx = ApiSuiteContext.For(Categories.AdminRead);
        var r = ctx.AdminAs(ApiSuiteContext.ReaderRole);
        var first = await AdminReadData.FirstClientAsync(ctx);
        var before = await ReadClientAsync(r, first.Id);
        var probe = method.Method + " " + route;

        using (var response = await r.SendAsync(method, route, body))
        {
            Assert.That((int)response.StatusCode, Is.EqualTo(ForbiddenStatus), probe + " as Reader");
        }

        var after = await ReadClientAsync(r, first.Id);
        Assert.That(after.ClientId, Is.EqualTo(before.ClientId), "ClientId of the first visible client changed after " + probe);
        Assert.That(after.ClientName, Is.EqualTo(before.ClientName), "ClientName of the first visible client changed after " + probe);
    }

    private static TestCaseData Probe(HttpMethod method, string route, JsonObject? body) =>
        new TestCaseData(method, route, body).SetArgDisplayNames(method.Method, route);

    private static async Task<ClientRead> ReadClientAsync(AdminApiClient reader, int id)
    {
        using var response = await reader.GetClientAsync(id);
        return await AdminApiClient.ReadAsync<ClientRead>(response);
    }
}
