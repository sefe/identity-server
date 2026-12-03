using System.Net;
using IdentityServer.Automation.Api.Infrastructure;
using IdentityServer.Automation.Api.Infrastructure.Contracts;
using IdentityServer.Automation.Shared;

namespace IdentityServer.Automation.Api.Deployed.AdminRead;

[TestFixture]
[Category(Categories.Deployed)]
[Category(Categories.AdminRead)]
public sealed class AdminAuthorizationTests
{
    private const string ExpectedM2MAudience = "identityserver";

    private static ApiSuiteContext Ctx => ApiSuiteContext.For(Categories.AdminRead);

    [Test]
    [Description("ADMR-006: a client-credentials token issued for the IdentityServer API is forbidden on the Admin API.")]
    public async Task M2M_token_is_forbidden_on_admin_api()
    {
        var ctx = Ctx;
        var token = await ctx.GetM2MTokenAsync();
        var audienceMatches = JwtInspector.Parse(token).Audiences.Contains(ExpectedM2MAudience, StringComparer.Ordinal);
        if (!audienceMatches)
        {
            Assert.Fail("PREREQ_INVALID:IDS_M2M_CLIENT_ID");
        }

        using var response = await ctx.AdminAs(ApiSuiteContext.M2MCaller)
            .QueryAsync(AdminRoutes.ClientDatasource, DataSourceRequest.FirstPage(1));

        Assert.That(
            response.StatusCode,
            Is.EqualTo(HttpStatusCode.Forbidden),
            $"POST {AdminRoutes.ClientDatasource} with an M2M token");
    }
}
