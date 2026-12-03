using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using IdentityServer.Automation.Api.Infrastructure;
using IdentityServer.Automation.Api.Infrastructure.Contracts;
using IdentityServer.Automation.Shared;

namespace IdentityServer.Automation.Api.Deployed.AdminWrite;

/// <summary>
/// ADMW-002 and ADMW-003: client create validation and duplicate detection. A create that is expected to fail but returns 2xx
/// is registered for Writer cleanup before its status assertion fails.
/// </summary>
[TestFixture]
[Category(Categories.Deployed)]
[Category(Categories.AdminWrite)]
[Category(Categories.Mutating)]
public sealed class ClientValidationTests
{
    private const string ValidationScenario = "ADMW-002";
    private const string DuplicateScenario = "ADMW-003";
    private const string ValidGrant = "client_credentials";
    private const string ClientIdMember = "ClientId";
    private const int ProbePageSize = 50;
    private const int MaxProbePages = 20;

    private readonly List<string> _attemptedClientIds = new();
    private ApiSuiteContext _ctx = null!;
    private AdminApiClient _writer = null!;
    private CleanupRegistry _cleanup = null!;

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        _ctx = ApiSuiteContext.For(Categories.AdminWrite);
        _writer = _ctx.AdminAs(ApiSuiteContext.WriterRole);
    }

    [SetUp]
    public void SetUp()
    {
        _cleanup = new CleanupRegistry(_ctx.Settings);
        _attemptedClientIds.Clear();
    }

    [TearDown]
    public async Task TearDownAsync()
    {
        var leftovers = await _cleanup.RunAsync();
        CleanupRegistry.AssertNoLeftovers(leftovers);
    }

    [TestCase("clientId-pattern", "ClientId")]
    [TestCase("clientId-51-chars", "ClientId")]
    [TestCase("clientName-empty", "ClientName")]
    [TestCase("clientName-101-chars", "ClientName")]
    [TestCase("grants-empty", "AllowedGrantTypes")]
    [TestCase("grants-password", "AllowedGrantTypes")]
    [TestCase("grants-implicit-code", "AllowedGrantTypes")]
    [TestCase("grants-code-hybrid", "AllowedGrantTypes")]
    [TestCase("environment-zero", "SystemPermissionEnvironmentId")]
    [Description("ADMW-002: an invalid client create returns 400 naming the invalid field and persists nothing.")]
    public async Task Invalid_client_create_is_400(string mutation, string field)
    {
        var clientId = _ctx.Namer.Next("cl");
        var body = BaseBody(clientId);
        Mutate(body, mutation, clientId);
        var sentId = body["clientId"]?.GetValue<string>() ?? clientId;
        _attemptedClientIds.Add(clientId);
        _attemptedClientIds.Add(sentId);
        var what = $"{ValidationScenario} POST {AdminRoutes.ClientRoot} [{mutation}]";

        string text;
        using (var response = await _writer.PostAsync(AdminRoutes.ClientRoot, body))
        {
            await RegisterIfCreatedAsync(response, what);
            AssertStatus(response, HttpStatusCode.BadRequest, what);
            text = await response.Content.ReadAsStringAsync();
        }

        var problem = ReadProblem(text, what);
        Assert.That(
            problem.HasErrorKey(field),
            Is.True,
            $"{what}: 'errors' has no '{field}' key; keys: {DiagnosticText.Excerpt(string.Join(", ", problem.Errors?.Keys ?? Enumerable.Empty<string>()))}");

        await AssertNotPersistedAsync(what);
    }

    [Test]
    [Description("ADMW-003: creating a client with an existing ClientId returns 400 'Entity already exists' as problem+json with an instance (REC-04).")]
    public async Task Duplicate_client_is_already_exists()
    {
        var existing = await AdminWriteData.CreateClientAsync(_ctx, _writer, _cleanup);
        var what = $"{DuplicateScenario} duplicate POST {AdminRoutes.ClientRoot}";
        var duplicate = new ClientCreate(
            existing.ClientId,
            existing.ClientId + " duplicate",
            new[] { ValidGrant },
            _ctx.SystemPermissionEnvironmentId,
            ClientAccessTokenTypes.Jwt);

        using var response = await _writer.CreateClientAsync(duplicate);
        await RegisterIfCreatedAsync(response, what);
        await ProblemDetailsAssert.AssertProblemAsync(
            response,
            HttpStatusCode.BadRequest,
            ProblemDetailsAssert.Titles.AlreadyExists,
            new ProblemOptions(RequireProblemJson: true, RequireInstance: true));
    }

    private JsonObject BaseBody(string clientId) => new()
    {
        ["clientId"] = clientId,
        ["clientName"] = clientId + " name",
        ["enabled"] = true,
        ["requirePkce"] = true,
        ["requireClientSecret"] = true,
        ["accessTokenType"] = ClientAccessTokenTypes.Jwt,
        ["allowedGrantTypes"] = Grants(ValidGrant),
        ["systemPermissionEnvironmentId"] = _ctx.SystemPermissionEnvironmentId,
    };

    private static void Mutate(JsonObject body, string mutation, string clientId)
    {
        switch (mutation)
        {
            case "clientId-pattern":
                body["clientId"] = "Bad_ID";
                break;
            case "clientId-51-chars":
                body["clientId"] = Padded(clientId, 51);
                break;
            case "clientName-empty":
                body["clientName"] = string.Empty;
                break;
            case "clientName-101-chars":
                body["clientName"] = new string('n', 101);
                break;
            case "grants-empty":
                body["allowedGrantTypes"] = Grants();
                break;
            case "grants-password":
                body["allowedGrantTypes"] = Grants("password");
                break;
            case "grants-implicit-code":
                body["allowedGrantTypes"] = Grants("implicit", "authorization_code");
                break;
            case "grants-code-hybrid":
                body["allowedGrantTypes"] = Grants("authorization_code", "hybrid");
                break;
            case "environment-zero":
                body["systemPermissionEnvironmentId"] = 0;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(mutation), mutation, "unknown mutation");
        }
    }

    /// <summary>Keeps the run-owned id as the prefix so only the length rule is violated and the datasource probe still covers it.</summary>
    private static string Padded(string id, int length) => (id + "-" + new string('x', length))[..length];

    private static JsonArray Grants(params string[] grants) =>
        new(grants.Select(g => (JsonNode?)JsonValue.Create(g)).ToArray());

    private static void AssertStatus(HttpResponseMessage response, HttpStatusCode expected, string what) =>
        Assert.That((int)response.StatusCode, Is.EqualTo((int)expected), what);

    private static ProblemDetailsDto ReadProblem(string text, string what)
    {
        ProblemDetailsDto? problem;
        try
        {
            problem = JsonSerializer.Deserialize<ProblemDetailsDto>(text, ProductJson.Options);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            problem = null;
        }

        Assert.That(problem is not null, Is.True, $"{what}: body is not a ProblemDetails object; body: {DiagnosticText.Excerpt(text)}");
        return problem!;
    }

    private async Task AssertNotPersistedAsync(string what)
    {
        var runPrefix = _ctx.Namer.Prefix + "-" + _ctx.Namer.RunId8;
        var attempted = new HashSet<string>(_attemptedClientIds, StringComparer.Ordinal);
        var request = DataSourceRequest.FilteredBy(ClientIdMember, FilterOperators.StartsWith, runPrefix, ProbePageSize);
        var leaked = new List<ClientShortRead>();
        for (var page = 0; page < MaxProbePages; page++)
        {
            using var response = await _writer.QueryAsync(AdminRoutes.ClientDatasource, request);
            var envelope = await AdminApiClient.ReadAsync<DataEnvelope<ClientShortRead>>(response);
            var rows = envelope.CurrentPageData ?? Array.Empty<ClientShortRead>();
            leaked.AddRange(rows.Where(row => row.ClientId is not null && attempted.Contains(row.ClientId)));
            if (rows.Count == 0 || !request.HasMorePages(envelope.TotalItemCount))
            {
                break;
            }

            request = request.NextPage();
        }

        foreach (var row in leaked)
        {
            RegisterClientDelete(row.Id);
        }

        Assert.That(
            leaked.Select(row => row.ClientId).ToArray(),
            Is.Empty,
            $"{what}: rejected client id(s) are listed by {AdminRoutes.ClientDatasource}");
    }

    /// <summary>For a 2xx response, registers a Writer delete of the created client before any assertion runs.</summary>
    private async Task RegisterIfCreatedAsync(HttpResponseMessage response, string what)
    {
        if (!response.IsSuccessStatusCode)
        {
            return;
        }

        var text = await response.Content.ReadAsStringAsync();
        int? id = null;
        try
        {
            using var document = JsonDocument.Parse(text);
            var json = document.RootElement;
            if (json.ValueKind == JsonValueKind.Object
                && json.TryGetProperty("id", out var idElement)
                && idElement.ValueKind == JsonValueKind.Number
                && idElement.TryGetInt32(out var parsed))
            {
                id = parsed;
            }
        }
        catch (JsonException)
        {
            id = null;
        }

        if (id is int created)
        {
            RegisterClientDelete(created);
            return;
        }

        TestContext.Progress.WriteLine(
            $"{what}: unexpected HTTP {((int)response.StatusCode).ToString(CultureInfo.InvariantCulture)} without an integer id; cleanup by id is not possible");
    }

    private void RegisterClientDelete(int id)
    {
        var route = AdminRoutes.Client(id);
        _cleanup.Register(route, async ct =>
        {
            using var response = await _ctx.AdminAs(ApiSuiteContext.WriterRole).DeleteClientAsync(id, ct);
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
