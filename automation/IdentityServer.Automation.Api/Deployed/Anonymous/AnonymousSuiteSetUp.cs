using IdentityServer.Automation.Api.Infrastructure;
using IdentityServer.Automation.Shared;

namespace IdentityServer.Automation.Api.Deployed.Anonymous;

[SetUpFixture]
public sealed class AnonymousSuiteSetUp : ApiSuiteFixtureBase
{
    protected override string SuiteName => Categories.Anonymous;
}
