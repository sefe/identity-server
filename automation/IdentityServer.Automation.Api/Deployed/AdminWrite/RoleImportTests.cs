using System.Net;
using System.Text.Json;
using IdentityServer.Automation.Api.Infrastructure;
using IdentityServer.Automation.Api.Infrastructure.Contracts;
using IdentityServer.Automation.Shared;

namespace IdentityServer.Automation.Api.Deployed.AdminWrite;

/// <summary>
/// ADMW-007 client role import: validation, then apply. Roles are removed with the client, so only the client is registered for cleanup.
/// The valid import carries no mappings because the product resolves every SecurityGroup value against Entra ID
/// (RoleMappingValidationService); a random group id is therefore asserted as rejected.
/// </summary>
[TestFixture]
[Category(Categories.Deployed)]
[Category(Categories.AdminWrite)]
[Category(Categories.Mutating)]
public sealed class RoleImportTests
{
    private const string RolesErrorKey = "Roles";
    private const string DuplicateRoleNamesPrefix = "Duplicate role names found:";

    private ApiSuiteContext _ctx = null!;
    private AdminApiClient _writer = null!;
    private CleanupRegistry? _cleanup;

    private CleanupRegistry Cleanup => _cleanup ?? throw new InvalidOperationException("cleanup registry not initialised");

    [SetUp]
    public void SetUp()
    {
        _cleanup = null;
        _ctx = ApiSuiteContext.For(Categories.AdminWrite);
        _writer = _ctx.AdminAs(ApiSuiteContext.WriterRole);
        _cleanup = new CleanupRegistry(_ctx.Settings);
    }

    [TearDown]
    public async Task TearDown()
    {
        var cleanup = _cleanup;
        _cleanup = null;
        if (cleanup is null)
        {
            return;
        }

        var leftovers = await cleanup.RunAsync(CancellationToken.None);
        CleanupRegistry.AssertNoLeftovers(leftovers);
    }

    [Test]
    [Description("ADMW-007")]
    public async Task Role_import_validates_then_applies()
    {
        var client = await AdminWriteData.CreateClientAsync(_ctx, _writer, Cleanup);
        var role = _ctx.Namer.NextCompact("rl");
        var validation = "ADMW-007: POST " + AdminRoutes.RoleImportValidation(client.Id);
        var import = "ADMW-007: PUT " + AdminRoutes.RoleImport(client.Id);

        // (1) Empty roles fail model validation on both routes (source deviation accepted in TQ-11).
        var empty = new RoleImportBody(null, Array.Empty<RoleImportRole>(), RoleImportBody.ImportAdd);
        using (var response = await _writer.ValidateRoleImportAsync(client.Id, empty))
        {
            await AssertErrorKeyAsync(response, RolesErrorKey, validation + " (no roles)");
        }

        using (var response = await _writer.PutRoleImportAsync(client.Id, empty))
        {
            await AssertErrorKeyAsync(response, RolesErrorKey, import + " (no roles)");
        }

        // (2) Duplicate role names.
        var duplicate = new RoleImportBody(null, new[] { RoleWithoutMappings(role), RoleWithoutMappings(role) }, RoleImportBody.ImportAdd);
        var duplicateStatus = await ValidateAsync(client.Id, duplicate, validation + " (duplicate names)");
        Assert.That(duplicateStatus.IsCompleted, Is.False, validation + " (duplicate names): isCompleted");
        Assert.That(
            Errors(duplicateStatus).Any(e => e.StartsWith(DuplicateRoleNamesPrefix, StringComparison.Ordinal)),
            Is.True,
            validation + " (duplicate names): no duplicate-name error");

        using (var response = await _writer.PutRoleImportAsync(client.Id, duplicate))
        {
            await ProblemDetailsAssert.AssertProblemAsync(response, HttpStatusCode.BadRequest, ProblemDetailsAssert.Titles.ImportInvalid);
        }

        // (3a) A SecurityGroup mapping to a non-existent Entra group is rejected.
        var unknownGroup = Guid.NewGuid().ToString();
        var unknownGroupError = "Group with ObjectId '" + unknownGroup + "' does not exist in Entra ID.";
        var unknown = new RoleImportBody(
            null,
            new[] { new RoleImportRole(role, new[] { new RoleImportMapping(RoleMapTypes.SecurityGroup, unknownGroup, null) }) },
            RoleImportBody.ImportAdd);
        var unknownStatus = await ValidateAsync(client.Id, unknown, validation + " (unknown group)");
        Assert.That(unknownStatus.IsCompleted, Is.False, validation + " (unknown group): isCompleted");
        Assert.That(
            Errors(unknownStatus).Any(e => string.Equals(e, unknownGroupError, StringComparison.Ordinal)),
            Is.True,
            validation + " (unknown group): no unknown-group error");

        using (var response = await _writer.PutRoleImportAsync(client.Id, unknown))
        {
            await ProblemDetailsAssert.AssertProblemAsync(response, HttpStatusCode.BadRequest, ProblemDetailsAssert.Titles.ImportInvalid);
        }

        // (3) Valid import: validation does not apply anything; the PUT does.
        var valid = new RoleImportBody(null, new[] { RoleWithoutMappings(role) }, RoleImportBody.ImportAdd);
        var validStatus = await ValidateAsync(client.Id, valid, validation + " (valid)");
        Assert.That(Errors(validStatus).Count, Is.EqualTo(0), validation + " (valid): error count");
        Assert.That(validStatus.IsCompleted, Is.False, validation + " (valid): isCompleted");
        Assert.That(
            CountRole(await RoleNamesAsync(client.Id), role),
            Is.EqualTo(0),
            "ADMW-007: GET " + AdminRoutes.Client(client.Id) + " lists the role before the import");

        using (var response = await _writer.PutRoleImportAsync(client.Id, valid))
        {
            Assert.That((int)response.StatusCode, Is.EqualTo(200), import + " (valid)");
            var applied = await AdminApiClient.ReadAsync<OperationStatus>(response);
            Assert.That(applied.IsCompleted, Is.True, import + " (valid): isCompleted");
            Assert.That(Errors(applied).Count, Is.EqualTo(0), import + " (valid): error count");
        }

        Assert.That(
            CountRole(await RoleNamesAsync(client.Id), role),
            Is.EqualTo(1),
            "ADMW-007: GET " + AdminRoutes.Client(client.Id) + " role count after the import");
    }

    private static RoleImportRole RoleWithoutMappings(string name) => new(name, Array.Empty<RoleImportMapping>());

    private static IReadOnlyList<string> Errors(OperationStatus status) => status.Errors ?? Array.Empty<string>();

    private static int CountRole(IReadOnlyList<string> names, string role) =>
        names.Count(name => string.Equals(name, role, StringComparison.Ordinal));

    private async Task<OperationStatus> ValidateAsync(int clientId, RoleImportBody body, string operation)
    {
        using var response = await _writer.ValidateRoleImportAsync(clientId, body);
        Assert.That((int)response.StatusCode, Is.EqualTo(200), operation);
        return await AdminApiClient.ReadAsync<OperationStatus>(response);
    }

    private async Task<IReadOnlyList<string>> RoleNamesAsync(int clientId)
    {
        using var response = await _writer.GetClientAsync(clientId);
        Assert.That((int)response.StatusCode, Is.EqualTo(200), "ADMW-007: GET " + AdminRoutes.Client(clientId));
        var read = await AdminApiClient.ReadAsync<ClientRead>(response);
        return read.Roles?.Select(r => r.RoleName).ToList() ?? new List<string>();
    }

    /// <summary>Asserts exactly 400 and an 'errors' key equal to <paramref name="key"/> (OrdinalIgnoreCase). Messages never carry the body.</summary>
    private static async Task AssertErrorKeyAsync(HttpResponseMessage response, string key, string operation)
    {
        Assert.That((int)response.StatusCode, Is.EqualTo(400), operation);
        var text = await response.Content.ReadAsStringAsync();
        ProblemDetailsDto? problem;
        try
        {
            problem = JsonSerializer.Deserialize<ProblemDetailsDto>(text, ProductJson.Options);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            problem = null;
        }

        Assert.That(problem is not null, Is.True, operation + ": body is not a problem object");
        Assert.That(problem!.HasErrorKey(key), Is.True, operation + ": 'errors' has no '" + key + "' key");
    }
}
