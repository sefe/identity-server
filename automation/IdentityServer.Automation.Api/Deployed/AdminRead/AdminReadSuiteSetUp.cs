using IdentityServer.Automation.Api.Infrastructure;
using IdentityServer.Automation.Api.Infrastructure.Contracts;
using IdentityServer.Automation.Shared;

namespace IdentityServer.Automation.Api.Deployed.AdminRead;

/// <summary>AdminRead suite fixture. The base verifies prerequisites, builds the context and runs the Reader role preflight.</summary>
[SetUpFixture]
public sealed class AdminReadSuiteSetUp : ApiSuiteFixtureBase
{
    protected override string SuiteName => Categories.AdminRead;
}

internal static class AdminReadData
{
    public const string NoVisibleClientCode = "PREREQ_INVALID:ADMIN_READER_USERNAME";

    /// <summary>First client visible to the Reader persona; fails when the Reader sees no clients.</summary>
    public static async Task<ClientShortRead> FirstClientAsync(ApiSuiteContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        using var response = await ctx.AdminAs(ApiSuiteContext.ReaderRole)
            .QueryAsync(AdminRoutes.ClientDatasource, DataSourceRequest.FirstPage(1));
        var envelope = await AdminApiClient.ReadAsync<DataEnvelope<ClientShortRead>>(response);
        var first = envelope.CurrentPageData?.FirstOrDefault();
        if (first is null)
        {
            Assert.Fail(NoVisibleClientCode);
            throw new InvalidOperationException(NoVisibleClientCode);
        }

        return first;
    }
}
