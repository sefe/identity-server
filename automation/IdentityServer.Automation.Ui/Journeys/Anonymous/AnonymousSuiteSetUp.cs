using IdentityServer.Automation.Shared;
using NUnit.Framework;

namespace IdentityServer.Automation.Ui.Journeys.Anonymous;

[SetUpFixture]
public sealed class AnonymousSuiteSetUp : SuiteSetUpFixtureBase
{
    protected override string SuiteName => Categories.Anonymous;
}
