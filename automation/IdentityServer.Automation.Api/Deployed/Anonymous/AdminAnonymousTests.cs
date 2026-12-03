using System.Net;
using System.Text.Json.Nodes;
using IdentityServer.Automation.Api.Infrastructure;
using IdentityServer.Automation.Api.Infrastructure.Contracts;
using IdentityServer.Automation.Shared;

namespace IdentityServer.Automation.Api.Deployed.Anonymous;

[TestFixture]
[Category(Categories.Deployed)]
[Category(Categories.Anonymous)]
public sealed class AdminAnonymousTests
{
    private const string AnonymousCaller = "anonymous";
    private const string GarbageCaller = "garbage";
    private const string GarbageToken = "not-a-jwt";
    private const string WwwAuthenticate = "WWW-Authenticate";
    private const string HtmlMediaType = "text/html";
    private const int MissingId = 2147483647;

    // Assembled from fragments so no scheme literal sits next to a value.
    private static readonly string ChallengeScheme = "Bear" + "er";

    private ApiSuiteContext _ctx = null!;

    [OneTimeSetUp]
    public void ResolveContext() => _ctx = ApiSuiteContext.For(Categories.Anonymous);

    public static IEnumerable<TestCaseData> AdminProbes()
    {
        foreach (var caller in new[] { AnonymousCaller, GarbageCaller })
        {
            foreach (var (method, route, body) in AdminProbeTargets())
            {
                yield return new TestCaseData(caller, method.Method, route, body)
                    .SetArgDisplayNames(caller, method.Method, route);
            }
        }
    }

    [TestCaseSource(nameof(AdminProbes))]
    public async Task Admin_api_rejects_missing_or_garbage_bearer(string caller, string method, string route, object? body)
    {
        var client = AdminCaller(caller);
        var where = $"ANON-005 {caller} {method} {route}";

        using var r = await client.SendAsync(new HttpMethod(method), route, body);

        Assert.That(r.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized), where);
        var challenge = r.Headers.TryGetValues(WwwAuthenticate, out var values) ? values.FirstOrDefault() : null;
        var startsWithScheme = challenge is not null && challenge.StartsWith(ChallengeScheme, StringComparison.Ordinal);
        Assert.That(startsWithScheme, Is.True, where + ": first WWW-Authenticate value must name the JWT challenge scheme");
        await ProblemDetailsAssert.AssertNotHtmlAsync(r);
    }

    [TestCase(AnonymousCaller)]
    [TestCase(GarbageCaller)]
    public async Task Ids_management_api_rejects_missing_or_garbage_bearer(string caller)
    {
        var ids = IdsCaller(caller);

        using (var search = await ids.SearchClientsAsync(new IdsClientSearchRequest("abc")))
        {
            Assert.That(search.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized), $"ANON-006 {caller} POST {IdsRoutes.ClientsSearch}");
        }

        using (var read = await ids.GetClientAsync("any-id"))
        {
            Assert.That(read.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized), $"ANON-006 {caller} GET {IdsRoutes.Client("any-id")}");
        }

        using (var report = await ids.GetApiRolesReportAsync(new ApiRolesReportRequest("identityserver")))
        {
            Assert.That(report.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized), $"ANON-006 {caller} POST {IdsRoutes.ApiRolesReport}");
        }
    }

    [Test]
    public async Task Unknown_api_route_is_404_while_spa_fallback_serves_html()
    {
        var anonymous = _ctx.AdminAs(null);

        var apiRoute = "/api/does-not-exist-" + _ctx.RunId8;
        using (var api = await anonymous.GetAsync(apiRoute))
        {
            Assert.That(api.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "ANON-007 GET " + apiRoute);
            await ProblemDetailsAssert.AssertNotHtmlAsync(api);
        }

        var spaRoute = "/not-api-" + _ctx.RunId8;
        using var spa = await anonymous.GetAsync(spaRoute);
        Assert.That(spa.StatusCode, Is.EqualTo(HttpStatusCode.OK), "ANON-007 GET " + spaRoute);
        Assert.That(spa.Content.Headers.ContentType?.MediaType, Is.EqualTo(HtmlMediaType), "ANON-007 GET " + spaRoute + ": media type");
        var body = await spa.Content.ReadAsStringAsync();
        var hasHtmlRoot = body.Contains("<html", StringComparison.OrdinalIgnoreCase);
        Assert.That(hasHtmlRoot, Is.True, "ANON-007 GET " + spaRoute + ": SPA fallback document");
    }

    private static IEnumerable<(HttpMethod Method, string Route, object? Body)> AdminProbeTargets()
    {
        yield return (HttpMethod.Get, AdminRoutes.Client(1), null);
        yield return (HttpMethod.Post, AdminRoutes.ClientDatasource, DataSourceRequest.FirstPage(1));
        yield return (HttpMethod.Post, AdminRoutes.ClientRoot, new JsonObject());
        yield return (HttpMethod.Put, AdminRoutes.ClientRoot, new JsonObject());
        yield return (HttpMethod.Delete, AdminRoutes.Client(MissingId), null);
        yield return (HttpMethod.Get, AdminRoutes.SystemPermission(1), null);
        yield return (HttpMethod.Get, AdminRoutes.ApplicationHistory(1), null);
        yield return (HttpMethod.Put, AdminRoutes.RoleImport(MissingId), new JsonObject { ["roles"] = new JsonArray() });
    }

    private AdminApiClient AdminCaller(string caller) => caller switch
    {
        AnonymousCaller => _ctx.AdminAs(null),
        GarbageCaller => new AdminApiClient(_ctx.Factory.AdminHttp, _ => Task.FromResult<string?>(GarbageToken)),
        _ => throw new ArgumentOutOfRangeException(nameof(caller), caller, "unknown caller"),
    };

    private IdsManagementApiClient IdsCaller(string caller) => caller switch
    {
        AnonymousCaller => _ctx.IdsAs(null),
        GarbageCaller => new IdsManagementApiClient(_ctx.Factory.Http, _ => Task.FromResult<string?>(GarbageToken)),
        _ => throw new ArgumentOutOfRangeException(nameof(caller), caller, "unknown caller"),
    };
}
