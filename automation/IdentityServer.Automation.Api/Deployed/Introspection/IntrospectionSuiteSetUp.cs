using IdentityServer.Automation.Api.Infrastructure;
using IdentityServer.Automation.Shared;
using NUnit.Framework;

namespace IdentityServer.Automation.Api.Deployed.Introspection;

[SetUpFixture]
public sealed class IntrospectionSuiteSetUp : ApiSuiteFixtureBase
{
    protected override string SuiteName => Categories.Introspection;
}
