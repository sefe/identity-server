using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using IdentityServer.Automation.Api.Infrastructure;
using IdentityServer.Automation.Api.Infrastructure.Contracts;
using IdentityServer.Automation.Shared;

namespace IdentityServer.Automation.Api.Deployed.M2M;

[TestFixture]
[Category(Categories.Deployed)]
[Category(Categories.M2M)]
public sealed class ClientsApiTests
{
    private const string ClientIdSymbol = "IDS_M2M_CLIENT_ID";
    private const string M2MPersona = "m2m";
    private const string ProblemJsonMediaType = "application/problem+json";
    private const string ValidSearchTerm = "abc";
    private const int FirstPage = 1;
    private const int DefaultPageSize = 10;
    private const int MinimumTermLength = 3;

    private ApiSuiteContext _ctx = null!;

    private string ClientId => _ctx.Settings.Require(ClientIdSymbol);

    private IdsManagementApiClient Ids => _ctx.IdsAs(M2MPersona);

    [OneTimeSetUp]
    public void ResolveContext() => _ctx = ApiSuiteContext.For(Categories.M2M);

    [Test]
    public async Task Search_finds_m2m_client()
    {
        const string where = "M2M-004 POST " + IdsRoutes.ClientsSearch;
        var id = ClientId;

        var result = await SearchAsync(id, FirstPage, DefaultPageSize, where);
        var items = result.Items;

        Assert.Multiple(() =>
        {
            Assert.That(result.TotalCount, Is.GreaterThanOrEqualTo(1), where + ": totalCount");
            Assert.That(
                items.Any(i => string.Equals(i.ClientId, id, StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(i.ClientName)),
                Is.True,
                where + ": the configured client must be listed with a non-empty clientName");
            Assert.That(result.PageNumber, Is.EqualTo(FirstPage), where + ": pageNumber");
            Assert.That(result.PageSize, Is.EqualTo(DefaultPageSize), where + ": pageSize");
            Assert.That(items.All(i => Matches(i, id)), Is.True, where + ": every item's clientId or clientName must contain the search term");
        });
    }

    [Test]
    public async Task Search_pages_are_stable()
    {
        const string where = "M2M-005 POST " + IdsRoutes.ClientsSearch;
        var id = ClientId;
        if (id.Length < MinimumTermLength)
        {
            Assert.Fail("PREREQ_INVALID:" + ClientIdSymbol);
        }

        var term = id[..MinimumTermLength];
        var page1 = await SearchAsync(term, 1, 1, where + " page 1");
        var page2 = await SearchAsync(term, 2, 1, where + " page 2");

        Assert.Multiple(() =>
        {
            Assert.That(page1.Items.Count, Is.LessThanOrEqualTo(1), where + ": page 1 item count");
            Assert.That(page2.Items.Count, Is.LessThanOrEqualTo(1), where + ": page 2 item count");
            Assert.That(page2.TotalCount, Is.EqualTo(page1.TotalCount), where + ": totalCount must be equal on both pages");
            Assert.That(page1.PageNumber, Is.EqualTo(1), where + ": page 1 pageNumber");
            Assert.That(page2.PageNumber, Is.EqualTo(2), where + ": page 2 pageNumber");
            Assert.That(page1.PageSize, Is.EqualTo(1), where + ": page 1 pageSize");
            Assert.That(page2.PageSize, Is.EqualTo(1), where + ": page 2 pageSize");
        });

        if (page1.TotalCount >= 2)
        {
            Assert.That(page1.Items, Has.Count.EqualTo(1), where + ": page 1 must hold one item when totalCount >= 2");
            Assert.That(page2.Items, Has.Count.EqualTo(1), where + ": page 2 must hold one item when totalCount >= 2");
            Assert.That(
                string.Equals(page1.Items[0].ClientId, page2.Items[0].ClientId, StringComparison.Ordinal),
                Is.False,
                where + ": pages 1 and 2 must return different clients");
        }
    }

    [TestCaseSource(nameof(InvalidSearchRequests))]
    public async Task Search_validation_rejects_bad_requests(JsonObject body, string field)
    {
        var where = "M2M-006 POST " + IdsRoutes.ClientsSearch + " (" + field + ")";

        using var r = await Ids.SendAsync(HttpMethod.Post, IdsRoutes.ClientsSearch, body);

        Assert.That(r.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), where + ": status");
        Assert.That(r.Content.Headers.ContentType?.MediaType, Is.EqualTo(ProblemJsonMediaType), where + ": media type");

        var (isObject, hasErrors, hasKey) = await InspectErrorsAsync(r, field);
        Assert.That(isObject, Is.True, where + ": body must be a JSON object");
        Assert.That(hasErrors, Is.True, where + ": body must carry an 'errors' object");
        Assert.That(hasKey, Is.True, where + ": 'errors' must have a key equal to '" + field + "'");
    }

    [Test]
    public async Task Get_client_by_id_and_missing()
    {
        const string where = "M2M-007 GET IdsRoutes.Client";
        var id = ClientId;

        using (var r = await Ids.GetClientAsync(id))
        {
            Assert.That(r.StatusCode, Is.EqualTo(HttpStatusCode.OK), where + ": status for the configured client");
            var item = await IdsManagementApiClient.ReadAsync<ClientSearchItem>(r);
            Assert.That(item.ClientId, Is.EqualTo(id), where + ": clientId");
        }

        using var missing = await Ids.GetClientAsync("missing-" + _ctx.RunId8);
        Assert.That(missing.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), where + ": status for an unknown clientId");
    }

    private static IEnumerable<TestCaseData> InvalidSearchRequests()
    {
        yield return Case("searchTerm-missing", new JsonObject { ["page"] = 1, ["pageSize"] = 10 }, "SearchTerm");
        yield return Case("searchTerm-2-chars", Body("ab", 1, 10), "SearchTerm");
        yield return Case("searchTerm-2-chars-padded", Body("  ab  ", 1, 10), "SearchTerm");
        yield return Case("searchTerm-201-chars", Body(new string('a', 201), 1, 10), "SearchTerm");
        yield return Case("pageSize-0", Body(ValidSearchTerm, 1, 0), "PageSize");
        yield return Case("pageSize-101", Body(ValidSearchTerm, 1, 101), "PageSize");
        yield return Case("page-0", Body(ValidSearchTerm, 0, 10), "Page");
    }

    private static JsonObject Body(string searchTerm, int page, int pageSize) =>
        new() { ["searchTerm"] = searchTerm, ["page"] = page, ["pageSize"] = pageSize };

    private static TestCaseData Case(string name, JsonObject body, string field) =>
        new TestCaseData(body, field).SetArgDisplayNames(name, field);

    private async Task<SearchResult<ClientSearchItem>> SearchAsync(string term, int page, int pageSize, string where)
    {
        using var r = await Ids.SearchClientsAsync(new IdsClientSearchRequest(term, page, pageSize));
        Assert.That(r.StatusCode, Is.EqualTo(HttpStatusCode.OK), where + ": status");
        var result = await IdsManagementApiClient.ReadAsync<SearchResult<ClientSearchItem>>(r);
        Assert.That(result.Items is not null, Is.True, where + ": the 'page' items array is missing");
        return result;
    }

    private static bool Matches(ClientSearchItem item, string term) =>
        (item.ClientId?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false)
        || (item.ClientName?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false);

    private static async Task<(bool IsObject, bool HasErrors, bool HasKey)> InspectErrorsAsync(HttpResponseMessage r, string field)
    {
        var text = await r.Content.ReadAsStringAsync();
        try
        {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return (false, false, false);
            }

            if (!root.TryGetProperty("errors", out var errors) || errors.ValueKind != JsonValueKind.Object)
            {
                return (true, false, false);
            }

            var hasKey = errors.EnumerateObject().Any(p => string.Equals(p.Name, field, StringComparison.OrdinalIgnoreCase));
            return (true, true, hasKey);
        }
        catch (JsonException)
        {
            return (false, false, false);
        }
    }
}
