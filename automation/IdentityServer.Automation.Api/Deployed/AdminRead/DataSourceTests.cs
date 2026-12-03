using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using IdentityServer.Automation.Api.Infrastructure;
using IdentityServer.Automation.Api.Infrastructure.Contracts;
using IdentityServer.Automation.Shared;

namespace IdentityServer.Automation.Api.Deployed.AdminRead;

[TestFixture]
[Category(Categories.Deployed)]
[Category(Categories.AdminRead)]
public sealed class DataSourceTests
{
    private const string ReaderPersona = "Reader";
    private const string StepsFile = "steps.txt";
    private const string GroupMember = "SystemPermissionEnvironmentName";
    private const string InvalidIdValue = "not-an-int";

    private ApiSuiteContext _ctx = null!;
    private AdminApiClient _reader = null!;

    [OneTimeSetUp]
    public void ResolveContext()
    {
        _ctx = ApiSuiteContext.For(Categories.AdminRead);
        _reader = _ctx.AdminAs(ReaderPersona);
    }

    [Test]
    [Description("ADMR-001: the Reader gets the first client datasource page as a flat envelope.")]
    public async Task Client_datasource_first_page()
    {
        using var response = await _reader.QueryAsync(AdminRoutes.ClientDatasource, DataSourceRequest.FirstPage(5));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), AdminRoutes.ClientDatasource);
        var envelope = await AdminApiClient.ReadAsync<DataEnvelope<ClientShortRead>>(response);

        Assert.That(envelope.CurrentPageData, Is.Not.Null, AdminRoutes.ClientDatasource + " currentPageData");
        var rows = envelope.CurrentPageData!;
        Assert.Multiple(() =>
        {
            Assert.That(envelope.TotalItemCount, Is.GreaterThanOrEqualTo(0), AdminRoutes.ClientDatasource + " totalItemCount");
            Assert.That(rows.Count, Is.LessThanOrEqualTo(5), AdminRoutes.ClientDatasource + " page size");
            Assert.That(rows.Count, Is.LessThanOrEqualTo(envelope.TotalItemCount), AdminRoutes.ClientDatasource + " rows within total");
            Assert.That(rows.All(r => r.Id > 0), Is.True, AdminRoutes.ClientDatasource + " every row has id > 0");
            Assert.That(rows.All(r => !string.IsNullOrWhiteSpace(r.ClientId)), Is.True, AdminRoutes.ClientDatasource + " every row has a clientId");
            Assert.That(IsNullOrEmpty(envelope.GroupedData), Is.True, AdminRoutes.ClientDatasource + " ungrouped request carries no groups");
        });
    }

    [Test]
    [Description("ADMR-002: raw paging bodies agree on the total and return different rows; a grouped body returns groups only.")]
    public async Task Paging_and_grouping()
    {
        var first = await ReadClientPageAsync(PageBody(skip: 0, page: 1, pageSize: 1), "page 1");
        var second = await ReadClientPageAsync(PageBody(skip: 1, page: 2, pageSize: 1), "page 2");

        Assert.That(second.TotalItemCount, Is.EqualTo(first.TotalItemCount), AdminRoutes.ClientDatasource + " totalItemCount is stable across pages");
        if (first.TotalItemCount >= 2)
        {
            Assert.That(first.CurrentPageData, Is.Not.Null, AdminRoutes.ClientDatasource + " page 1 currentPageData");
            Assert.That(second.CurrentPageData, Is.Not.Null, AdminRoutes.ClientDatasource + " page 2 currentPageData");
            Assert.Multiple(() =>
            {
                Assert.That(first.CurrentPageData!.Count, Is.EqualTo(1), AdminRoutes.ClientDatasource + " page 1 row count");
                Assert.That(second.CurrentPageData!.Count, Is.EqualTo(1), AdminRoutes.ClientDatasource + " page 2 row count");
            });
            Assert.That(second.CurrentPageData![0].Id, Is.Not.EqualTo(first.CurrentPageData![0].Id), AdminRoutes.ClientDatasource + " page 2 differs from page 1");
        }

        var groupedBody = PageBody(skip: 0, page: 1, pageSize: 5);
        groupedBody["groups"] = new JsonArray(new JsonObject { ["member"] = GroupMember });
        var grouped = await ReadClientPageAsync(groupedBody, "grouped");

        Assert.That(grouped.GroupedData, Is.Not.Null, AdminRoutes.ClientDatasource + " grouped groupedData");
        Assert.Multiple(() =>
        {
            Assert.That(IsNullOrEmpty(grouped.CurrentPageData), Is.True, AdminRoutes.ClientDatasource + " grouped request carries no flat rows");
            Assert.That(grouped.TotalItemCount, Is.GreaterThanOrEqualTo(0), AdminRoutes.ClientDatasource + " grouped totalItemCount");
            if (grouped.TotalItemCount > 0)
            {
                Assert.That(grouped.GroupedData!.Count, Is.GreaterThan(0), AdminRoutes.ClientDatasource + " grouped data has at least one group");
            }
        });
    }

    [Test]
    [Description("ADMR-003: a filter value that cannot be cast to the member type is rejected with 400.")]
    public async Task Invalid_filter_value_is_400()
    {
        var body = PageBody(skip: 0, page: 1, pageSize: 5);
        body["filter"] = new JsonObject
        {
            ["logic"] = "and",
            ["filters"] = new JsonArray(new JsonObject
            {
                ["member"] = "Id",
                ["operator"] = "eq",
                ["value"] = InvalidIdValue,
            }),
        };
        body["filters"] = new JsonArray(new JsonObject
        {
            ["member"] = "Id",
            ["operator"] = FilterOperators.IsEqualTo,
            ["value"] = InvalidIdValue,
        });

        using var response = await _reader.PostAsync(AdminRoutes.ClientDatasource, body);
        var status = (int)response.StatusCode;
        var mediaType = response.Content.Headers.ContentType?.MediaType ?? "(none)";
        DiagnosticsSink.ForCurrentTest(_ctx.Settings).AppendLine(
            StepsFile,
            $"ADMR-003 POST {AdminRoutes.ClientDatasource} invalid filter value -> HTTP {status}; REC-04 media type: {mediaType}");

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), AdminRoutes.ClientDatasource + " invalid filter value");
    }

    [TestCase(AdminRoutes.ApiResourceDatasource)]
    [TestCase(AdminRoutes.SystemPermissionDatasource)]
    [Description("ADMR-007: the other Admin datasources answer the Reader with a flat envelope.")]
    public async Task Other_datasources_respond(string route)
    {
        using var response = await _reader.QueryAsync(route, DataSourceRequest.FirstPage(5));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), route);
        var envelope = await AdminApiClient.ReadAsync<DataEnvelope<JsonElement>>(response);

        Assert.That(envelope.TotalItemCount, Is.GreaterThanOrEqualTo(0), route + " totalItemCount");
    }

    private async Task<DataEnvelope<ClientShortRead>> ReadClientPageAsync(JsonObject body, string step)
    {
        using var response = await _reader.PostAsync(AdminRoutes.ClientDatasource, body);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), AdminRoutes.ClientDatasource + " (" + step + ")");
        return await AdminApiClient.ReadAsync<DataEnvelope<ClientShortRead>>(response);
    }

    private static JsonObject PageBody(int skip, int page, int pageSize) => new()
    {
        ["skip"] = skip,
        ["page"] = page,
        ["pageSize"] = pageSize,
    };

    // The product envelope initialises both lists, so the branch not in use arrives as an empty array.
    private static bool IsNullOrEmpty<T>(IReadOnlyList<T>? items) => items is null || items.Count == 0;
}
