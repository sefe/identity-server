using System.Net;
using IdentityServer.Automation.Api.Infrastructure;
using IdentityServer.Automation.Api.Infrastructure.Contracts;
using IdentityServer.Automation.Shared;

namespace IdentityServer.Automation.Api.Deployed.AdminRead;

[TestFixture]
[Category(Categories.Deployed)]
[Category(Categories.AdminRead)]
public sealed class ClientReadTests
{
    private const int NonExistentId = 2147483647;

    private static ApiSuiteContext Ctx => ApiSuiteContext.For(Categories.AdminRead);

    [Test]
    [Property("ScenarioId", "ADMR-004")]
    public async Task Get_client_by_id()
    {
        var ctx = Ctx;
        var a = ctx.AdminAs(ApiSuiteContext.ReaderRole);
        var first = await AdminReadData.FirstClientAsync(ctx);

        var route = "GET " + AdminRoutes.Client(first.Id);
        using (var response = await a.GetClientAsync(first.Id))
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), route);
            var client = await AdminApiClient.ReadAsync<ClientRead>(response);
            Assert.That(client.Id, Is.EqualTo(first.Id), route + ": id");
            Assert.That(client.ClientId, Is.EqualTo(first.ClientId), route + ": clientId");
        }

        var missingRoute = "GET " + AdminRoutes.Client(NonExistentId);
        using (var missing = await a.GetClientAsync(NonExistentId))
        {
            Assert.That(missing.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), missingRoute);
        }
    }

    [Test]
    [Property("ScenarioId", "ADMR-008")]
    public async Task Application_history_contract()
    {
        var ctx = Ctx;
        var a = ctx.AdminAs(ApiSuiteContext.ReaderRole);
        var first = await AdminReadData.FirstClientAsync(ctx);

        var route = "GET " + AdminRoutes.History(HistoryEntity.Application, first.Id);
        using (var response = await a.GetHistoryAsync(HistoryEntity.Application, first.Id))
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), route);
            var history = await AdminApiClient.ReadAsync<HistoryResponseDto>(response);
            Assert.That(history.EntityId, Is.EqualTo(first.Id), route + ": entityId");
            Assert.That(string.IsNullOrEmpty(history.EntityName), Is.False, route + ": entityName is empty");
            Assert.That(history.History is not null, Is.True, route + ": history is null");
        }

        var missingRoute = "GET " + AdminRoutes.History(HistoryEntity.Application, NonExistentId);
        using (var missing = await a.GetHistoryAsync(HistoryEntity.Application, NonExistentId))
        {
            Assert.That(missing.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), missingRoute);
        }
    }
}
