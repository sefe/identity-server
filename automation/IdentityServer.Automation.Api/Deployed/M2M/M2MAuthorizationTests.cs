using System.Net;
using IdentityServer.Automation.Api.Infrastructure;
using IdentityServer.Automation.Api.Infrastructure.Contracts;
using IdentityServer.Automation.Shared;

namespace IdentityServer.Automation.Api.Deployed.M2M;

[TestFixture]
[Category(Categories.Deployed)]
[Category(Categories.M2M)]
public sealed class M2MAuthorizationTests
{
    private const string M2MClientIdSymbol = "IDS_M2M_CLIENT_ID";
    private const string ClientsReadScope = "identityserver.clients.read";
    private const string ReportsReadScope = "identityserver.reports.read";
    private const string ReportApiResourceName = "identityserver";

    private static ApiSuiteContext Ctx => ApiSuiteContext.For(Categories.M2M);

    [Test]
    [Description("M2M-010: a token downscoped to one management scope is forbidden on endpoints that require the other scope.")]
    public async Task Downscoped_tokens_are_forbidden_outside_scope()
    {
        var ctx = Ctx;
        var clientId = ctx.Settings.Require(M2MClientIdSymbol);

        var clientsOnly = await DownscopedTokenAsync(ctx, ClientsReadScope, ReportsReadScope);
        using (var report = await With(ctx, clientsOnly).GetApiRolesReportAsync(new ApiRolesReportRequest(ReportApiResourceName)))
        {
            Assert.That(
                report.StatusCode,
                Is.EqualTo(HttpStatusCode.Forbidden),
                $"POST {IdsRoutes.ApiRolesReport} with a {ClientsReadScope}-only token");
        }

        var reportsOnly = await DownscopedTokenAsync(ctx, ReportsReadScope, ClientsReadScope);
        var reportsClient = With(ctx, reportsOnly);
        using (var search = await reportsClient.SearchClientsAsync(new IdsClientSearchRequest(clientId)))
        {
            Assert.That(
                search.StatusCode,
                Is.EqualTo(HttpStatusCode.Forbidden),
                $"POST {IdsRoutes.ClientsSearch} with a {ReportsReadScope}-only token");
        }

        using (var read = await reportsClient.GetClientAsync(clientId))
        {
            Assert.That(
                read.StatusCode,
                Is.EqualTo(HttpStatusCode.Forbidden),
                $"GET client by {M2MClientIdSymbol} with a {ReportsReadScope}-only token");
        }
    }

    [Test]
    [Description("M2M-011: the limited client is forbidden on client search and client read.")]
    public async Task Limited_client_is_forbidden()
    {
        var ctx = Ctx;
        var clientId = ctx.Settings.Require(M2MClientIdSymbol);
        var limited = ctx.IdsAs(ApiSuiteContext.LimitedCaller);

        using (var search = await limited.SearchClientsAsync(new IdsClientSearchRequest(clientId)))
        {
            Assert.That(
                search.StatusCode,
                Is.EqualTo(HttpStatusCode.Forbidden),
                $"POST {IdsRoutes.ClientsSearch} with the limited client token");
        }

        using (var read = await limited.GetClientAsync(clientId))
        {
            Assert.That(
                read.StatusCode,
                Is.EqualTo(HttpStatusCode.Forbidden),
                $"GET client by {M2MClientIdSymbol} with the limited client token");
        }
    }

    [Test]
    [Description("M2M-012: an M2M token whose signature was altered is rejected as unauthorized.")]
    public async Task Tampered_signature_is_unauthorized()
    {
        var ctx = Ctx;
        var clientId = ctx.Settings.Require(M2MClientIdSymbol);
        var tampered = JwtInspector.TamperSignature(await ctx.GetM2MTokenAsync());

        using var search = await With(ctx, tampered).SearchClientsAsync(new IdsClientSearchRequest(clientId));

        Assert.That(
            search.StatusCode,
            Is.EqualTo(HttpStatusCode.Unauthorized),
            $"POST {IdsRoutes.ClientsSearch} with a tampered-signature token");
    }

    private static IdsManagementApiClient With(ApiSuiteContext ctx, string token) =>
        new(ctx.Factory.Http, _ => Task.FromResult<string?>(token));

    private static async Task<string> DownscopedTokenAsync(ApiSuiteContext ctx, string scope, string excludedScope)
    {
        var token = await ctx.GetM2MTokenAsync(scope);
        if (JwtInspector.Parse(token).Scopes.Contains(excludedScope, StringComparer.Ordinal))
        {
            Assert.Fail("PREREQ_INVALID:" + M2MClientIdSymbol);
        }

        return token;
    }
}
