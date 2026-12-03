using Duende.IdentityModel.Client;
using IdentityServer.Automation.Api.Infrastructure;
using IdentityServer.Automation.Api.Infrastructure.Contracts;
using IdentityServer.Automation.Shared;

namespace IdentityServer.Automation.Api.Deployed.AdminWrite;

/// <summary>
/// ADMW-009, RISK-SEC-01 (b, d, disable) and RISK-DI-01 (a, d, e): Admin API changes reach the IdentityServer token endpoint.
/// Each change is polled until it applies and then held for 10 seconds. A test chains at most three Poll waits.
/// Wait descriptions carry only IsError and Error. Every client gets an API-resource scope because the product adds no default scopes.
/// </summary>
[TestFixture]
[Category(Categories.Deployed)]
[Category(Categories.AdminWrite)]
[Category(Categories.Mutating)]
public sealed class AdminToIdsPropagationTests
{
    private const string InvalidClient = "invalid_client";
    private const string ReadSuffix = ".read";
    private const string BaseSuffix = ".base";
    private const int SecretValidityYears = 1;
    private static readonly TimeSpan StaysFor = TimeSpan.FromSeconds(10);

    private ApiSuiteContext ctx = null!;
    private AdminApiClient writer = null!;
    private CleanupRegistry c = null!;
    private TimeSpan max;

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        ctx = ApiSuiteContext.For(Categories.AdminWrite);
        max = TimeSpan.FromSeconds(PrerequisiteGuard.ConfigPropagationMaxSeconds(ctx.Settings));
        writer = ctx.AdminAs(ApiSuiteContext.WriterRole);
    }

    [SetUp]
    public void SetUp() => c = new CleanupRegistry(ctx.Settings);

    [TearDown]
    public async Task TearDown()
    {
        var leftovers = await c.RunAsync();
        CleanupRegistry.AssertNoLeftovers(leftovers);
    }

    [Test]
    [Description("ADMW-009 create; RISK-DI-01a")]
    public async Task Created_client_becomes_usable_and_stays_usable()
    {
        var planned = ctx.Namer.Next("cl");
        var before = await AdminWriteData.TokenStatusAsync(ctx, planned, NonSecretValue());
        ProblemDetailsAssert.AssertOAuthError(before, InvalidClient);

        var api = await CreateApiWithScopeAsync(ReadSuffix);
        var cred = await CreateClientWithSecretAsync(api.Scope, planned);
        Assert.That(cred.Client.ClientId, Is.EqualTo(planned), "ADMW-009: created client id");

        var issued = await Poll.AssertEventuallyAsync<TokenResponse>(
            "ADMW-009: created client usable with its scope", Probe(cred), IsUsable, max, null, Describe);
        var jwt = JwtInspector.Parse(issued.AccessToken ?? string.Empty);
        Assert.That(jwt.ClientId, Is.EqualTo(planned), "ADMW-009: client_id claim");
        Assert.That(jwt.Scopes.Contains(api.Scope, StringComparer.Ordinal), Is.True, "RISK-DI-01a: scope claim contains the client scope");

        await Poll.AssertStaysAsync<TokenResponse>(
            "RISK-DI-01a: created client stays usable", Probe(cred), IsUsable, StaysFor, null, Describe);
    }

    [Test]
    [Description("ADMW-009 disable; RISK-SEC-01 disable")]
    public async Task Disabled_client_is_rejected_and_stays_rejected()
    {
        var api = await CreateApiWithScopeAsync(ReadSuffix);
        var cred = await CreateClientWithSecretAsync(api.Scope);
        await Poll.AssertEventuallyAsync<TokenResponse>(
            "ADMW-009: client usable before disable", Probe(cred), IsUsable, max, null, Describe);

        using (var updated = await writer.UpdateClientAsync(cred.Client with { Enabled = false }))
        {
            Assert.That((int)updated.StatusCode, Is.EqualTo(200), "PUT " + AdminRoutes.ClientRoot + " (Enabled=false)");
        }

        await Poll.AssertEventuallyAsync<TokenResponse>(
            "RISK-SEC-01: disabled client rejected", Probe(cred), IsInvalidClient, max, null, Describe);
        await Poll.AssertStaysAsync<TokenResponse>(
            "RISK-SEC-01: disabled client stays rejected", Probe(cred), IsInvalidClient, StaysFor, null, Describe);
    }

    [Test]
    [Description("RISK-SEC-01b")]
    public async Task Deleted_secret_stops_working()
    {
        var api = await CreateApiWithScopeAsync(ReadSuffix);
        var cred = await CreateClientWithSecretAsync(api.Scope);
        await Poll.AssertEventuallyAsync<TokenResponse>(
            "RISK-SEC-01b: secret usable before delete", Probe(cred), IsUsable, max, null, Describe);

        using (var deleted = await writer.DeletePropertyAsync(AdminRoutes.ClientSecret, cred.SecretId))
        {
            Assert.That((int)deleted.StatusCode, Is.EqualTo(200), "DELETE " + AdminRoutes.PropertyById(AdminRoutes.ClientSecret, cred.SecretId));
        }

        await Poll.AssertEventuallyAsync<TokenResponse>(
            "RISK-SEC-01b: deleted secret rejected", Probe(cred), IsInvalidClient, max, null, Describe);
        await Poll.AssertStaysAsync<TokenResponse>(
            "RISK-SEC-01b: deleted secret stays rejected", Probe(cred), IsInvalidClient, StaysFor, null, Describe);
    }

    [Test]
    [Description("RISK-SEC-01d")]
    public async Task Deleted_client_stops_working()
    {
        var api = await CreateApiWithScopeAsync(ReadSuffix);
        var k1 = await CreateClientWithSecretAsync(api.Scope);
        var k2 = await CreateClientWithSecretAsync(api.Scope);
        var both = PairProbe(Probe(k1), Probe(k2));

        await Poll.AssertEventuallyAsync<Pair>(
            "RISK-SEC-01d: k1 and k2 usable", both, p => IsUsable(p.First) && IsUsable(p.Second), max, null, DescribePair);

        using (var deleted = await writer.DeleteClientAsync(k2.Client.Id))
        {
            Assert.That((int)deleted.StatusCode, Is.EqualTo(200), "DELETE " + AdminRoutes.Client(k2.Client.Id));
        }

        await Poll.AssertEventuallyAsync<TokenResponse>(
            "RISK-SEC-01d: deleted client k2 rejected", Probe(k2), IsInvalidClient, max, null, Describe);
        await Poll.AssertStaysAsync<Pair>(
            "RISK-SEC-01d: k2 stays rejected and k1 stays usable", both, p => IsUsable(p.First) && IsInvalidClient(p.Second), StaysFor, null, DescribePair);
    }

    [Test]
    [Description("RISK-DI-01d")]
    public async Task Second_secret_works()
    {
        var api = await CreateApiWithScopeAsync(ReadSuffix);
        var cred = await CreateClientWithSecretAsync(api.Scope);
        var first = Probe(cred);
        await Poll.AssertEventuallyAsync<TokenResponse>(
            "RISK-DI-01d: first secret usable", first, IsUsable, max, null, Describe);

        var s2 = await AdminWriteData.CreateClientSecretAsync(ctx, cred.Client, c, "s2", SecretValidityYears);
        var both = PairProbe(first, Probe(cred.Client.ClientId, s2.Value, cred.Scope));

        await Poll.AssertEventuallyAsync<Pair>(
            "RISK-DI-01d: first and second secret usable", both, p => IsUsable(p.First) && IsUsable(p.Second), max, null, DescribePair);
        await Poll.AssertStaysAsync<Pair>(
            "RISK-DI-01d: both secrets stay usable", both, p => IsUsable(p.First) && IsUsable(p.Second), StaysFor, null, DescribePair);
    }

    [Test]
    [Description("RISK-DI-01e")]
    public async Task New_scope_appears_in_token()
    {
        var api = await CreateApiWithScopeAsync(BaseSuffix);
        var cred = await CreateClientWithSecretAsync(api.Scope);
        await Poll.AssertEventuallyAsync<TokenResponse>(
            "RISK-DI-01e: client usable without a requested scope", Probe(cred.Client.ClientId, cred.Secret, null), IsUsable, max, null, Describe);

        var added = api.Name + ReadSuffix;
        await AdminWriteData.AddApiScopeAsync(ctx, api.Id, added, c);
        await AdminWriteData.AddClientScopeAsync(ctx, cred.Client.Id, added, c);
        var withAdded = Probe(cred.Client.ClientId, cred.Secret, added);

        await Poll.AssertEventuallyAsync<TokenResponse>(
            "RISK-DI-01e: token for the new scope contains it", withAdded, r => HasScope(r, added), max, null, Describe);
        await Poll.AssertStaysAsync<TokenResponse>(
            "RISK-DI-01e: token keeps containing the new scope", withAdded, r => HasScope(r, added), StaysFor, null, Describe);
    }

    private async Task<(int Id, string Name, string Scope)> CreateApiWithScopeAsync(string suffix)
    {
        var (apiId, apiName) = await AdminWriteData.CreateApiResourceAsync(ctx, c);
        var scope = apiName + suffix;
        await AdminWriteData.AddApiScopeAsync(ctx, apiId, scope, c);
        return (apiId, apiName, scope);
    }

    private async Task<Credential> CreateClientWithSecretAsync(string scope, string? clientId = null)
    {
        var client = await AdminWriteData.CreateClientAsync(ctx, writer, c, clientId);
        var (secretId, secret) = await AdminWriteData.CreateClientSecretAsync(ctx, client, c, "s1", SecretValidityYears);
        await AdminWriteData.AddClientScopeAsync(ctx, client.Id, scope, c);
        return new Credential(client, secretId, secret, scope);
    }

    private Func<CancellationToken, Task<TokenResponse>> Probe(Credential k) => Probe(k.Client.ClientId, k.Secret, k.Scope);

    private Func<CancellationToken, Task<TokenResponse>> Probe(string clientId, string secret, string? scope) =>
        ct => AdminWriteData.TokenStatusAsync(ctx, clientId, secret, scope, ct);

    private static Func<CancellationToken, Task<Pair>> PairProbe(
        Func<CancellationToken, Task<TokenResponse>> first,
        Func<CancellationToken, Task<TokenResponse>> second) =>
        async ct => new Pair(await first(ct), await second(ct));

    private static bool IsUsable(TokenResponse r) => !r.IsError;

    private static bool IsInvalidClient(TokenResponse r) => r.IsError && string.Equals(r.Error, InvalidClient, StringComparison.Ordinal);

    private static bool HasScope(TokenResponse r, string scope)
    {
        if (r.IsError || string.IsNullOrEmpty(r.AccessToken))
        {
            return false;
        }

        try
        {
            return JwtInspector.Parse(r.AccessToken).Scopes.Contains(scope, StringComparer.Ordinal);
        }
        catch (AssertionException)
        {
            return false;
        }
    }

    private static string Describe(TokenResponse r) => $"IsError={r.IsError}, Error={r.Error ?? "none"}";

    private static string DescribePair(Pair p) => "first: " + Describe(p.First) + "; second: " + Describe(p.Second);

    private static string NonSecretValue() => "unknown-" + Guid.NewGuid().ToString("N");

    private sealed record Credential(ClientRead Client, int SecretId, string Secret, string Scope)
    {
        public override string ToString() => "Credential(" + Client.ClientId + ")";
    }

    private sealed record Pair(TokenResponse First, TokenResponse Second)
    {
        public override string ToString() => DescribePair(this);
    }
}
