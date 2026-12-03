using System.Globalization;
using System.Net;
using System.Text.Json;
using IdentityServer.Automation.Api.Infrastructure;
using IdentityServer.Automation.Api.Infrastructure.Contracts;
using IdentityServer.Automation.Shared;

namespace IdentityServer.Automation.Api.Deployed.AdminWrite;

/// <summary>ADMW-001, ADMW-004, ADMW-006: client CRUD, clone and change history through the Admin API as the Writer role.</summary>
[TestFixture]
[Category(Categories.Deployed)]
[Category(Categories.AdminWrite)]
[Category(Categories.Mutating)]
public sealed class ClientLifecycleTests
{
    private const string ClientCredentials = "client_credentials";
    private const string WriterLevel = "Writer";

    // SystemPermissionRoleType ordinals; the Admin API serializes enums as numbers.
    private static readonly string[] AccessLevelNames = ["None", "Reader", "Writer"];

    private ApiSuiteContext ctx = null!;
    private AdminApiClient w = null!;
    private CleanupRegistry c = null!;

    [SetUp]
    public void SetUp()
    {
        ctx = ApiSuiteContext.For(Categories.AdminWrite);
        w = ctx.AdminAs(ApiSuiteContext.WriterRole);
        c = new CleanupRegistry(ctx.Settings);
    }

    [TearDown]
    public async Task TearDown()
    {
        var left = await c.RunAsync();
        CleanupRegistry.AssertNoLeftovers(left);
    }

    [Test]
    public async Task Client_create_read_update_delete()
    {
        var clientId = ctx.Namer.Next("cl");
        var created = await AdminWriteData.CreateClientAsync(ctx, w, c, clientId);
        var route = AdminRoutes.Client(created.Id);
        var expectedName = clientId + " name";

        Assert.Multiple(() =>
        {
            Assert.That(created.Id, Is.GreaterThan(0), "client create: id");
            AssertClientValues(created, clientId, expectedName, "client create");
        });

        var read = await ReadClientAsync(created.Id);
        Assert.Multiple(() =>
        {
            Assert.That(read.Id, Is.EqualTo(created.Id), $"GET {route}: id");
            AssertClientValues(read, clientId, expectedName, $"GET {route}");
            Assert.That(read.Enabled, Is.True, $"GET {route}: enabled before update");
        });

        var newName = created.ClientName + " upd";
        using (var put = await w.UpdateClientAsync(UpdateBody(read, newName, enabled: false)))
        {
            Assert.That(put.StatusCode, Is.EqualTo(HttpStatusCode.OK), "client update: HTTP status");
        }

        var updated = await ReadClientAsync(created.Id);
        Assert.Multiple(() =>
        {
            Assert.That(updated.ClientName, Is.EqualTo(newName), $"GET {route}: clientName after update");
            Assert.That(updated.Enabled, Is.False, $"GET {route}: enabled after update");
        });

        using (var del = await w.DeleteClientAsync(created.Id))
        {
            Assert.That(del.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"DELETE {route}: HTTP status");
            var deletedId = (await del.Content.ReadAsStringAsync()).Trim();
            Assert.That(
                deletedId,
                Is.EqualTo(created.Id.ToString(CultureInfo.InvariantCulture)),
                $"DELETE {route}: body is not the deleted id");
        }

        using var gone = await w.GetClientAsync(created.Id);
        Assert.That(gone.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), $"GET {route} after delete: HTTP status");
    }

    [Test]
    public async Task Clone_creates_new_client()
    {
        var src = await AdminWriteData.CreateClientAsync(ctx, w, c);
        _ = await AdminWriteData.CreateClientSecretAsync(ctx, src, c, "clone source", 1);

        var srcRead = await ReadClientAsync(src.Id);
        Assert.That(srcRead.ClientSecrets ?? [], Has.Count.EqualTo(1), "source client: secret count before clone");

        var cloneClientId = ctx.Namer.Next("cl");
        using var cloneResponse = await w.CloneClientAsync(
            new CloneRequest(src.Id, cloneClientId, "clone", ctx.SystemPermissionEnvironmentId));
        var cloneJson = await cloneResponse.Content.ReadAsStringAsync();
        var cloneId = cloneResponse.IsSuccessStatusCode ? TryReadId(cloneJson) : null;
        if (cloneId is int registeredId)
        {
            RegisterClientDelete(registeredId);
        }

        Assert.That(cloneResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), "client clone: HTTP status");
        Assert.That(cloneId, Is.Not.Null, "client clone: response has no integer id");

        var clone = DeserializeClient(cloneJson);
        Assert.That(clone, Is.Not.Null, "client clone: body could not be read as ClientRead");
        Assert.Multiple(() =>
        {
            Assert.That(clone!.Id, Is.Not.EqualTo(src.Id), "client clone: id must differ from the source");
            Assert.That(clone.ClientId, Is.EqualTo(cloneClientId), "client clone: clientId");
            Assert.That(clone.GrantTypeNames, Is.EqualTo(src.GrantTypeNames), "client clone: grant types");
        });

        // REC-07: secrets are never copied to a clone.
        var cloneRead = await ReadClientAsync(clone!.Id);
        Assert.That(cloneRead.ClientSecrets ?? [], Is.Empty, $"GET {AdminRoutes.Client(clone.Id)}: clone secrets");
    }

    [Test]
    public async Task History_records_create_and_rename()
    {
        var created = await AdminWriteData.CreateClientAsync(ctx, w, c);
        var read = await ReadClientAsync(created.Id);
        var newName = created.ClientName + " upd";

        using (var put = await w.UpdateClientAsync(UpdateBody(read, newName, read.Enabled)))
        {
            Assert.That(put.StatusCode, Is.EqualTo(HttpStatusCode.OK), "client rename: HTTP status");
        }

        using var response = await w.GetHistoryAsync(HistoryEntity.Application, created.Id);
        var history = await AdminApiClient.ReadAsync<HistoryResponseDto>(response);
        var clientEntries = history.History
            .Where(e => e.EntityType == HistoryEntityTypes.Client)
            .ToList();

        Assert.Multiple(() =>
        {
            Assert.That(
                clientEntries.Count(e => e.EventType == HistoryEventTypes.Created),
                Is.EqualTo(1),
                "client history: Created entries for ClientExt");
            Assert.That(
                clientEntries.Count(e => e.EventType == HistoryEventTypes.Updated && HasFieldChange(e, "ClientName", newName)),
                Is.EqualTo(1),
                "client history: Updated entries recording the ClientName change");
        });
    }

    private async Task<ClientRead> ReadClientAsync(int id)
    {
        using var response = await w.GetClientAsync(id);
        return await AdminApiClient.ReadAsync<ClientRead>(response);
    }

    private void RegisterClientDelete(int id)
    {
        var context = ctx;
        var route = AdminRoutes.Client(id);
        c.Register(route, async ct =>
        {
            using var response = await context.AdminAs(ApiSuiteContext.WriterRole).DeleteClientAsync(id, ct);
            if (response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.NotFound)
            {
                return;
            }

            throw new InvalidOperationException(
                $"cleanup DELETE {route} returned HTTP {((int)response.StatusCode).ToString(CultureInfo.InvariantCulture)}");
        });
    }

    private static void AssertClientValues(ClientRead client, string clientId, string clientName, string step)
    {
        Assert.That(client.ClientId, Is.EqualTo(clientId), $"{step}: clientId");
        Assert.That(client.ClientName, Is.EqualTo(clientName), $"{step}: clientName");
        Assert.That(client.GrantTypeNames, Is.EqualTo(new[] { ClientCredentials }), $"{step}: grant types");
        Assert.That(AccessLevelOf(client), Is.EqualTo(WriterLevel), $"{step}: accessLevel");
    }

    private static object UpdateBody(ClientRead current, string clientName, bool enabled) => new
    {
        id = current.Id,
        clientName,
        description = current.Description,
        enabled,
        requirePkce = current.RequirePkce,
        requireClientSecret = current.RequireClientSecret,
        allowOfflineAccess = current.AllowOfflineAccess,
        accessTokenType = current.AccessTokenType,
    };

    private static string? AccessLevelOf(ClientRead client)
    {
        if (client.Extra is null || !client.Extra.TryGetValue("accessLevel", out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number when value.TryGetInt32(out var ordinal) =>
                ordinal >= 0 && ordinal < AccessLevelNames.Length
                    ? AccessLevelNames[ordinal]
                    : ordinal.ToString(CultureInfo.InvariantCulture),
            _ => null,
        };
    }

    private static bool HasFieldChange(HistoryEntryDto entry, string fieldName, string newValue)
    {
        if (entry.Changes is not { ValueKind: JsonValueKind.Array } changes)
        {
            return false;
        }

        foreach (var change in changes.EnumerateArray())
        {
            if (change.ValueKind == JsonValueKind.Object
                && change.TryGetProperty("fieldName", out var name)
                && name.ValueKind == JsonValueKind.String
                && string.Equals(name.GetString(), fieldName, StringComparison.Ordinal)
                && change.TryGetProperty("newValue", out var value)
                && value.ValueKind == JsonValueKind.String
                && string.Equals(value.GetString(), newValue, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static int? TryReadId(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("id", out var id)
                && id.ValueKind == JsonValueKind.Number
                && id.TryGetInt32(out var value)
                    ? value
                    : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static ClientRead? DeserializeClient(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<ClientRead>(json, ProductJson.Options);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
