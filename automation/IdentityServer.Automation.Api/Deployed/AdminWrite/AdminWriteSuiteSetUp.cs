using System.Globalization;
using System.Text.Json;
using Duende.IdentityModel.Client;
using IdentityServer.Automation.Api.Infrastructure;
using IdentityServer.Automation.Api.Infrastructure.Contracts;
using IdentityServer.Automation.Shared;

namespace IdentityServer.Automation.Api.Deployed.AdminWrite;

/// <summary>AdminWrite suite fixture. The base class runs the role, environment and sweep preflights.</summary>
[SetUpFixture]
public sealed class AdminWriteSuiteSetUp : ApiSuiteFixtureBase
{
    protected override string SuiteName => Categories.AdminWrite;
}

/// <summary>
/// Shared creation helpers for the AdminWrite suite. Every helper asserts a 2xx status and registers its cleanup
/// before returning. Cleanup deletes run as the Writer role and tolerate 404, because tests may delete the entity themselves.
/// </summary>
internal static class AdminWriteData
{
    private const string DefaultGrantType = "client_credentials";

    public static async Task<ClientRead> CreateClientAsync(
        ApiSuiteContext ctx,
        AdminApiClient @as,
        CleanupRegistry c,
        string? clientId = null,
        string[]? grants = null)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        ArgumentNullException.ThrowIfNull(@as);
        ArgumentNullException.ThrowIfNull(c);

        var id = clientId ?? ctx.Namer.Next("cl");
        var body = new ClientCreate(
            id,
            id + " name",
            grants ?? new[] { DefaultGrantType },
            ctx.SystemPermissionEnvironmentId,
            ClientAccessTokenTypes.Jwt);

        using var response = await @as.CreateClientAsync(body);
        var json = await ReadSuccessJsonAsync(response, "client create");
        var dbId = RequireId(json, "client create");
        RegisterWriterDelete(ctx, c, AdminRoutes.Client(dbId), (writer, ct) => writer.DeleteClientAsync(dbId, ct));

        ClientRead? read = null;
        var readable = true;
        try
        {
            read = JsonSerializer.Deserialize<ClientRead>(json, ProductJson.Options);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            readable = false;
        }

        Assert.That(readable && read is not null, Is.True, "client create: body could not be read as ClientRead");
        Assert.That(read!.Id, Is.EqualTo(dbId), "client create: typed id differs from the JSON id");
        return read;
    }

    public static async Task<(int Id, string Value)> CreateClientSecretAsync(
        ApiSuiteContext ctx,
        ClientRead client,
        CleanupRegistry c,
        string desc,
        int years)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(c);

        using var response = await Writer(ctx).AddPropertyAsync(
            AdminRoutes.ClientSecret,
            new ClientSecretCreate(client.Id, desc, years));
        var json = await ReadSuccessJsonAsync(response, "client secret create");
        var hasId = TryGetId(json, out var secretId);
        var value = TryGetString(json, "value");
        if (!string.IsNullOrEmpty(value))
        {
            SecretRegistry.Register(value);
        }

        if (hasId)
        {
            RegisterPropertyDelete(ctx, c, AdminRoutes.ClientSecret, secretId);
        }

        Assert.That(hasId, Is.True, "client secret create: response has no integer id");
        Assert.That(string.IsNullOrEmpty(value), Is.False, "client secret create: response has no secret value");
        return (secretId, value!);
    }

    public static async Task<(int Id, string Name)> CreateApiResourceAsync(
        ApiSuiteContext ctx,
        CleanupRegistry c,
        string? name = null)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        ArgumentNullException.ThrowIfNull(c);

        var apiName = name ?? ctx.Namer.Next("api");
        using var response = await Writer(ctx).CreateApiResourceAsync(
            new ApiResourceCreate(apiName, apiName + " api", null, ctx.SystemPermissionEnvironmentId, true));
        var json = await ReadSuccessJsonAsync(response, "api resource create");
        var id = RequireId(json, "api resource create");
        RegisterWriterDelete(ctx, c, AdminRoutes.ApiResource(id), (writer, ct) => writer.DeleteApiResourceAsync(id, ct));
        return (id, apiName);
    }

    /// <summary>Adds an API scope. Its delete goes into <paramref name="c"/>, or the suite registry when none is given.</summary>
    public static async Task<int> AddApiScopeAsync(
        ApiSuiteContext ctx,
        int apiId,
        string name,
        CleanupRegistry? c = null)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        ArgumentException.ThrowIfNullOrEmpty(name);

        using var response = await Writer(ctx).AddPropertyAsync(
            AdminRoutes.ApiResourceScope,
            new ApiResourceScopeCreate(apiId, name, name, null));
        var json = await ReadSuccessJsonAsync(response, "api scope create");
        var id = RequireId(json, "api scope create");
        RegisterPropertyDelete(ctx, c ?? ctx.SuiteCleanup, AdminRoutes.ApiResourceScope, id);
        return id;
    }

    /// <summary>Adds a client scope. Its delete goes into <paramref name="c"/>, or the suite registry when none is given.</summary>
    public static async Task<int> AddClientScopeAsync(
        ApiSuiteContext ctx,
        int clientId,
        string scope,
        CleanupRegistry? c = null)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        ArgumentException.ThrowIfNullOrEmpty(scope);

        using var response = await Writer(ctx).AddPropertyAsync(
            AdminRoutes.ClientScope,
            new ClientScopeCreate(clientId, scope));
        var json = await ReadSuccessJsonAsync(response, "client scope create");
        var id = RequireId(json, "client scope create");
        RegisterPropertyDelete(ctx, c ?? ctx.SuiteCleanup, AdminRoutes.ClientScope, id);
        return id;
    }

    /// <summary>One client-credentials attempt. Callers poll on the returned response; this helper never asserts.</summary>
    public static Task<TokenResponse> TokenStatusAsync(
        ApiSuiteContext ctx,
        string clientId,
        string secret,
        string? scope = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        return ctx.Factory.ClientCredentialsAsync(clientId, secret, scope, ct: ct);
    }

    private static AdminApiClient Writer(ApiSuiteContext ctx) => ctx.AdminAs(ApiSuiteContext.WriterRole);

    private static void RegisterPropertyDelete(ApiSuiteContext ctx, CleanupRegistry c, string root, int id) =>
        RegisterWriterDelete(ctx, c, AdminRoutes.PropertyById(root, id), (writer, ct) => writer.DeletePropertyAsync(root, id, ct));

    private static void RegisterWriterDelete(
        ApiSuiteContext ctx,
        CleanupRegistry c,
        string route,
        Func<AdminApiClient, CancellationToken, Task<HttpResponseMessage>> delete)
    {
        c.Register(route, async ct =>
        {
            using var response = await delete(Writer(ctx), ct);
            var status = (int)response.StatusCode;
            if (response.IsSuccessStatusCode || status == 404)
            {
                return;
            }

            throw new InvalidOperationException(
                $"cleanup DELETE {route} returned HTTP {status.ToString(CultureInfo.InvariantCulture)}");
        });
    }

    private static async Task<JsonElement> ReadSuccessJsonAsync(HttpResponseMessage response, string operation)
    {
        var status = ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture);
        Assert.That(response.IsSuccessStatusCode, Is.True, $"{operation}: expected a 2xx status, received HTTP {status}");

        var text = await response.Content.ReadAsStringAsync();
        JsonElement root = default;
        var parsed = true;
        try
        {
            using var document = JsonDocument.Parse(text);
            root = document.RootElement.Clone();
        }
        catch (JsonException)
        {
            parsed = false;
        }

        Assert.That(parsed, Is.True, $"{operation}: HTTP {status} body is not JSON");
        return root;
    }

    private static int RequireId(JsonElement json, string operation)
    {
        var found = TryGetId(json, out var id);
        Assert.That(found, Is.True, $"{operation}: response has no integer id");
        return id;
    }

    private static bool TryGetId(JsonElement json, out int id)
    {
        id = 0;
        return json.ValueKind == JsonValueKind.Object
            && json.TryGetProperty("id", out var property)
            && property.ValueKind == JsonValueKind.Number
            && property.TryGetInt32(out id);
    }

    private static string? TryGetString(JsonElement json, string name) =>
        json.ValueKind == JsonValueKind.Object
            && json.TryGetProperty(name, out var property)
            && property.ValueKind == JsonValueKind.String
                ? property.GetString()
                : null;
}
