using System.Globalization;
using System.Net;
using System.Text.Json;
using IdentityServer.Automation.Api.Infrastructure;
using IdentityServer.Automation.Api.Infrastructure.Contracts;
using IdentityServer.Automation.Shared;

namespace IdentityServer.Automation.Api.Deployed.AdminWrite;

/// <summary>
/// ADMW-005: client redirect, CORS and secret properties. Creates that are expected to fail use raw calls; an unexpected 2xx
/// is registered for Writer cleanup before its status assertion fails.
/// </summary>
[TestFixture]
[Category(Categories.Deployed)]
[Category(Categories.AdminWrite)]
[Category(Categories.Mutating)]
public sealed class ClientPropertyTests
{
    private const string Scenario = "ADMW-005";
    private const string WildcardOrigin = "*";
    private const string TrailingSlashOrigin = "https://a.test/";

    private ApiSuiteContext _ctx = null!;
    private AdminApiClient _writer = null!;
    private CleanupRegistry _cleanup = null!;
    private int _maxValidityYears;

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        _ctx = ApiSuiteContext.For(Categories.AdminWrite);
        _maxValidityYears = PrerequisiteGuard.SecretMaxValidityYears(_ctx.Settings);
        _writer = _ctx.AdminAs(ApiSuiteContext.WriterRole);
    }

    [SetUp]
    public void SetUp() => _cleanup = new CleanupRegistry(_ctx.Settings);

    [TearDown]
    public async Task TearDownAsync()
    {
        var leftovers = await _cleanup.RunAsync();
        CleanupRegistry.AssertNoLeftovers(leftovers);
    }

    [Test]
    [Description("ADMW-005: redirect, CORS and secret properties validate and persist with exact outcomes.")]
    public async Task Client_properties_validate_and_persist()
    {
        var client = await AdminWriteData.CreateClientAsync(_ctx, _writer, _cleanup);
        var clientRoute = AdminRoutes.Client(client.Id);

        var redirectUri = "https://" + client.ClientId + ".example.test/cb";
        int? redirectId;
        using (var redirect = await _writer.AddPropertyAsync(AdminRoutes.ClientRedirect, new RedirectCreate(client.Id, redirectUri)))
        {
            redirectId = await RegisterIfCreatedAsync(redirect, AdminRoutes.ClientRedirect);
            AssertStatus(redirect, HttpStatusCode.OK, $"{Scenario} POST {AdminRoutes.ClientRedirect}");
        }

        Assert.That(redirectId.HasValue, Is.True, $"{Scenario} POST {AdminRoutes.ClientRedirect}: response has no integer id");
        var expectedRedirectId = redirectId ?? 0;
        var (withRedirect, _) = await ReadClientAsync(client.Id);
        var redirectListed = withRedirect.RedirectUris?.Any(r =>
            r.Id == expectedRedirectId && string.Equals(r.RedirectUri, redirectUri, StringComparison.Ordinal)) ?? false;
        Assert.That(redirectListed, Is.True, $"{Scenario} GET {clientRoute}: created redirect URI is not listed");

        foreach (var origin in new[] { WildcardOrigin, TrailingSlashOrigin })
        {
            using var cors = await _writer.AddPropertyAsync(AdminRoutes.ClientCors, new CorsCreate(client.Id, origin));
            await RegisterIfCreatedAsync(cors, AdminRoutes.ClientCors);
            AssertStatus(cors, HttpStatusCode.BadRequest, $"{Scenario} POST {AdminRoutes.ClientCors} origin '{origin}'");
        }

        var requestedAt = DateTimeOffset.UtcNow;
        var (secretId, secretValue) = await AdminWriteData.CreateClientSecretAsync(_ctx, client, _cleanup, "adm005 one year", 1);
        Assert.That(string.IsNullOrEmpty(secretValue), Is.False, $"{Scenario} POST {AdminRoutes.ClientSecret}: secret value is empty");

        var (withSecret, withSecretBody) = await ReadClientAsync(client.Id);
        var listedAt = DateTimeOffset.UtcNow;
        SecretAssert.NotExposed(withSecretBody, secretValue, "GET " + clientRoute);
        var listedSecrets = withSecret.ClientSecrets?.Where(s => s.Id == secretId).ToArray() ?? Array.Empty<SecretRead>();
        Assert.That(listedSecrets.Length, Is.EqualTo(1), $"{Scenario} GET {clientRoute}: created secret is not listed exactly once");
        var expiration = listedSecrets[0].Expiration;
        Assert.That(expiration.HasValue, Is.True, $"{Scenario} GET {clientRoute}: listed secret has no expiration");
        var earliest = requestedAt.AddYears(1).AddDays(-1);
        var latest = listedAt.AddYears(1);
        Assert.That(
            expiration.GetValueOrDefault(),
            Is.InRange(earliest, latest),
            $"{Scenario} GET {clientRoute}: one-year secret expiration is outside [now + 1y - 1d, now + 1y]");
        var secretCount = withSecret.ClientSecrets?.Count ?? 0;

        using (var zero = await _writer.AddPropertyAsync(AdminRoutes.ClientSecret, new ClientSecretCreate(client.Id, "adm005 zero years", 0)))
        {
            await RegisterIfCreatedAsync(zero, AdminRoutes.ClientSecret);
            AssertStatus(zero, HttpStatusCode.BadRequest, $"{Scenario} POST {AdminRoutes.ClientSecret} validity 0");
        }

        var overMax = _maxValidityYears + 1;
        using (var tooLong = await _writer.AddPropertyAsync(AdminRoutes.ClientSecret, new ClientSecretCreate(client.Id, "adm005 over max", overMax)))
        {
            await RegisterIfCreatedAsync(tooLong, AdminRoutes.ClientSecret);
            await ProblemDetailsAssert.AssertProblemAsync(tooLong, HttpStatusCode.BadRequest, ProblemDetailsAssert.Titles.Invalid);
        }

        var (afterRejected, _) = await ReadClientAsync(client.Id);
        Assert.That(
            afterRejected.ClientSecrets?.Count ?? 0,
            Is.EqualTo(secretCount),
            $"{Scenario} REC-03 GET {clientRoute}: secret count changed after rejected secret creates");

        var secretRoute = AdminRoutes.PropertyById(AdminRoutes.ClientSecret, secretId);
        using (var deleted = await _writer.DeletePropertyAsync(AdminRoutes.ClientSecret, secretId))
        {
            AssertStatus(deleted, HttpStatusCode.OK, $"{Scenario} DELETE {secretRoute}");
        }

        using (var repeated = await _writer.DeletePropertyAsync(AdminRoutes.ClientSecret, secretId))
        {
            AssertStatus(repeated, HttpStatusCode.NotFound, $"{Scenario} repeated DELETE {secretRoute}");
        }
    }

    private static void AssertStatus(HttpResponseMessage response, HttpStatusCode expected, string what) =>
        Assert.That((int)response.StatusCode, Is.EqualTo((int)expected), what);

    private async Task<(ClientRead Client, string Body)> ReadClientAsync(int id)
    {
        var route = AdminRoutes.Client(id);
        using var response = await _writer.GetClientAsync(id);
        AssertStatus(response, HttpStatusCode.OK, $"{Scenario} GET {route}");
        var body = await response.Content.ReadAsStringAsync();
        ClientRead? read;
        try
        {
            read = JsonSerializer.Deserialize<ClientRead>(body, ProductJson.Options);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            read = null;
        }

        Assert.That(read is not null, Is.True, $"{Scenario} GET {route}: body could not be read as ClientRead");
        return (read!, body);
    }

    /// <summary>For a 2xx response, registers any returned secret value and a Writer delete of the created property. Returns the id when present.</summary>
    private async Task<int?> RegisterIfCreatedAsync(HttpResponseMessage response, string root)
    {
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        var body = await response.Content.ReadAsStringAsync();
        int? id = null;
        string? value = null;
        try
        {
            using var document = JsonDocument.Parse(body);
            var json = document.RootElement;
            if (json.ValueKind == JsonValueKind.Object)
            {
                if (json.TryGetProperty("value", out var valueElement) && valueElement.ValueKind == JsonValueKind.String)
                {
                    value = valueElement.GetString();
                }

                if (json.TryGetProperty("id", out var idElement)
                    && idElement.ValueKind == JsonValueKind.Number
                    && idElement.TryGetInt32(out var parsed))
                {
                    id = parsed;
                }
            }
        }
        catch (JsonException)
        {
            id = null;
        }

        SecretRegistry.Register(value);
        if (id is int created)
        {
            RegisterPropertyDelete(root, created);
        }

        return id;
    }

    private void RegisterPropertyDelete(string root, int id)
    {
        var route = AdminRoutes.PropertyById(root, id);
        _cleanup.Register(route, async ct =>
        {
            using var response = await _ctx.AdminAs(ApiSuiteContext.WriterRole).DeletePropertyAsync(root, id, ct);
            var status = (int)response.StatusCode;
            if (response.IsSuccessStatusCode || status == (int)HttpStatusCode.NotFound)
            {
                return;
            }

            throw new InvalidOperationException(
                $"cleanup DELETE {route} returned HTTP {status.ToString(CultureInfo.InvariantCulture)}");
        });
    }
}
