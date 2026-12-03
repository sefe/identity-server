using System.Globalization;
using System.Net;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using IdentityServer.Automation.Api.Infrastructure;
using IdentityServer.Automation.Api.Infrastructure.Contracts;
using IdentityServer.Automation.Shared;

namespace IdentityServer.Automation.Api.Deployed.AdminWrite;

/// <summary>
/// RISK-DI-02a/b/c and RISK-DI-03a/c: concurrent duplicate creates and history ordering through the Admin API as the Writer role.
/// RISK-DI-03b (concurrent conflicting updates) awaits an owner decision and is intentionally not covered.
/// </summary>
[TestFixture]
[Category(Categories.Deployed)]
[Category(Categories.AdminWrite)]
[Category(Categories.Mutating)]
public sealed class ConcurrencyIntegrityTests
{
    private const int FanOut = 5;
    private const int SequentialUpdates = 5;
    private const string ClientCredentials = "client_credentials";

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
    [Description("RISK-DI-02a")]
    public async Task Concurrent_duplicate_client_ids()
    {
        var clientId = ctx.Namer.Next("cl");
        var body = new ClientCreate(
            clientId,
            clientId + " name",
            new[] { ClientCredentials },
            ctx.SystemPermissionEnvironmentId,
            ClientAccessTokenTypes.Jwt);

        var (responses, untracked) = await FanOutAsync(
            () => w.CreateClientAsync(body),
            async response =>
            {
                if (TryReadId(await response.Content.ReadAsStringAsync()) is not int id)
                {
                    return false;
                }

                RegisterDelete(AdminRoutes.Client(id), (api, ct) => api.DeleteClientAsync(id, ct));
                return true;
            });

        try
        {
            AssertSingleWinner(responses, untracked, "concurrent create client");
            foreach (var loser in responses.Where(r => !r.IsSuccessStatusCode))
            {
                await ProblemDetailsAssert.AssertProblemAsync(
                    loser, HttpStatusCode.BadRequest, ProblemDetailsAssert.Titles.AlreadyExists);
            }
        }
        finally
        {
            DisposeAll(responses);
        }

        var total = await CountAsync(AdminRoutes.ClientDatasource, "ClientId", clientId);
        Assert.That(total, Is.EqualTo(1), $"query {AdminRoutes.ClientDatasource}: clients with the duplicated clientId");
    }

    [Test]
    [Description("RISK-DI-02b")]
    public async Task Concurrent_duplicate_api_resource_names()
    {
        var name = ctx.Namer.Next("api");
        var body = new ApiResourceCreate(name, name + " api", null, ctx.SystemPermissionEnvironmentId, true);

        var (responses, untracked) = await FanOutAsync(
            () => w.CreateApiResourceAsync(body),
            async response =>
            {
                if (TryReadId(await response.Content.ReadAsStringAsync()) is not int id)
                {
                    return false;
                }

                RegisterDelete(AdminRoutes.ApiResource(id), (api, ct) => api.DeleteApiResourceAsync(id, ct));
                return true;
            });

        try
        {
            AssertSingleWinner(responses, untracked, "concurrent create api resource");
            foreach (var loser in responses.Where(r => !r.IsSuccessStatusCode))
            {
                await ProblemDetailsAssert.AssertProblemAsync(
                    loser, HttpStatusCode.BadRequest, ProblemDetailsAssert.Titles.AlreadyExists);
            }
        }
        finally
        {
            DisposeAll(responses);
        }

        var total = await CountAsync(AdminRoutes.ApiResourceDatasource, "Name", name);
        Assert.That(total, Is.EqualTo(1), $"query {AdminRoutes.ApiResourceDatasource}: api resources with the duplicated name");
    }

    [Test]
    [Description("RISK-DI-02c")]
    public async Task Concurrent_duplicate_secret_descriptions()
    {
        var client = await AdminWriteData.CreateClientAsync(ctx, w, c);
        var description = "dup-" + ctx.RunId8;
        var body = new ClientSecretCreate(client.Id, description, 1);

        var (responses, untracked) = await FanOutAsync(
            () => w.AddPropertyAsync(AdminRoutes.ClientSecret, body),
            async response =>
            {
                var json = await response.Content.ReadAsStringAsync();
                if (TryReadString(json, "value") is string value)
                {
                    SecretRegistry.Register(value);
                }

                if (TryReadId(json) is not int id)
                {
                    return false;
                }

                RegisterDelete(
                    AdminRoutes.PropertyById(AdminRoutes.ClientSecret, id),
                    (api, ct) => api.DeletePropertyAsync(AdminRoutes.ClientSecret, id, ct));
                return true;
            });

        try
        {
            AssertSingleWinner(responses, untracked, "concurrent add client secret");
            var loserStatuses = responses.Where(r => !r.IsSuccessStatusCode).Select(r => (int)r.StatusCode).ToArray();
            Assert.That(loserStatuses, Has.Length.EqualTo(FanOut - 1), "concurrent add client secret: non-2xx responses");
            Assert.That(loserStatuses, Is.All.EqualTo(400), "concurrent add client secret: non-2xx statuses");
        }
        finally
        {
            DisposeAll(responses);
        }

        var read = await ReadClientAsync(client.Id);
        var matching = (read.ClientSecrets ?? []).Count(
            s => string.Equals(s.Description, description, StringComparison.OrdinalIgnoreCase));
        Assert.That(matching, Is.EqualTo(1), $"GET {AdminRoutes.Client(client.Id)}: secrets with the duplicated description");
    }

    [Test]
    [Description("RISK-DI-03a")]
    public async Task Sequential_updates_are_ordered_in_history()
    {
        var client = await AdminWriteData.CreateClientAsync(ctx, w, c);
        var current = await ReadClientAsync(client.Id);
        var expected = Enumerable.Range(1, SequentialUpdates)
            .Select(i => "d" + i.ToString(CultureInfo.InvariantCulture))
            .ToArray();

        foreach (var description in expected)
        {
            using var put = await w.UpdateClientAsync(UpdateBody(current, description));
            Assert.That(put.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"update client ({description}): HTTP status");
        }

        var final = await ReadClientAsync(client.Id);
        Assert.That(final.Description, Is.EqualTo(expected[^1]), $"GET {AdminRoutes.Client(client.Id)}: description after updates");

        var updates = (await ReadHistoryAsync(client.Id))
            .Where(e => string.Equals(e.EntityType, HistoryEntityTypes.Client, StringComparison.Ordinal)
                && string.Equals(e.EventType, HistoryEventTypes.Updated, StringComparison.Ordinal))
            .OrderBy(e => e.Timestamp)
            .ToList();

        Assert.That(updates, Has.Count.GreaterThanOrEqualTo(SequentialUpdates), "client history: Updated ClientExt entries");
        for (var i = 1; i < updates.Count; i++)
        {
            Assert.That(
                updates[i].Timestamp,
                Is.GreaterThan(updates[i - 1].Timestamp),
                $"client history: Updated entry {i.ToString(CultureInfo.InvariantCulture)} timestamp is not strictly after its predecessor");
        }

        var recorded = updates
            .Select(e => FirstNewValueIn(e, expected))
            .Where(v => v is not null)
            .ToArray();
        Assert.That(recorded, Is.EqualTo(expected), "client history: description values in timestamp order");
    }

    [Test]
    [Description("RISK-DI-03c")]
    public async Task Property_recreate_history_order()
    {
        var client = await AdminWriteData.CreateClientAsync(ctx, w, c);
        var uri = "https://" + client.ClientId + ".example.test/cb";

        var firstId = await AddRedirectAsync(client.Id, uri, "first add");
        var firstRoute = AdminRoutes.PropertyById(AdminRoutes.ClientRedirect, firstId);
        using (var del = await w.DeletePropertyAsync(AdminRoutes.ClientRedirect, firstId))
        {
            Assert.That(del.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"DELETE {firstRoute}: HTTP status");
        }

        _ = await AddRedirectAsync(client.Id, uri, "second add");

        var events = (await ReadHistoryAsync(client.Id))
            .Where(e => string.Equals(e.EntityType, HistoryEntityTypes.ClientRedirectUri, StringComparison.Ordinal)
                && string.Equals(e.EntityIdentifier, uri, StringComparison.Ordinal))
            .OrderBy(e => e.Timestamp)
            .Select(e => e.EventType)
            .ToArray();

        Assert.That(
            events,
            Is.EqualTo(new[] { HistoryEventTypes.Created, HistoryEventTypes.Deleted, HistoryEventTypes.Created }),
            "client history: redirect URI event sequence");
    }

    private static async Task<(HttpResponseMessage[] Responses, int Untracked)> FanOutAsync(
        Func<Task<HttpResponseMessage>> send,
        Func<HttpResponseMessage, Task<bool>> registerCreated)
    {
        var tasks = Enumerable.Range(0, FanOut).Select(_ => send()).ToArray();
        ExceptionDispatchInfo? failure = null;
        try
        {
            await Task.WhenAll(tasks);
        }
        catch (Exception ex)
        {
            failure = ExceptionDispatchInfo.Capture(ex);
        }

        // Register cleanup for every winner on the test thread before any assertion can fail.
        var untracked = 0;
        foreach (var task in tasks.Where(t => t.IsCompletedSuccessfully && t.Result.IsSuccessStatusCode))
        {
            if (!await registerCreated(task.Result))
            {
                untracked++;
            }
        }

        if (failure is not null)
        {
            DisposeAll(tasks.Where(t => t.IsCompletedSuccessfully).Select(t => t.Result));
            failure.Throw();
        }

        return (tasks.Select(t => t.Result).ToArray(), untracked);
    }

    private static void AssertSingleWinner(IReadOnlyList<HttpResponseMessage> responses, int untracked, string step)
    {
        var statuses = responses.Select(r => (int)r.StatusCode).ToArray();
        Assert.That(untracked, Is.EqualTo(0), $"{step}: 2xx response without an integer id");
        Assert.That(statuses, Has.None.EqualTo(500), $"{step}: HTTP 500 returned");
        Assert.That(statuses.Count(s => s >= 200 && s < 300), Is.EqualTo(1), $"{step}: number of 2xx responses");
    }

    private async Task<long> CountAsync(string route, string member, string value)
    {
        using var response = await w.QueryAsync(route, DataSourceRequest.FilteredBy(member, FilterOperators.IsEqualTo, value));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"query {route}: HTTP status");
        var envelope = await AdminApiClient.ReadAsync<DataEnvelope<JsonElement>>(response);
        return envelope.TotalItemCount;
    }

    private async Task<int> AddRedirectAsync(int clientId, string uri, string step)
    {
        using var response = await w.AddPropertyAsync(AdminRoutes.ClientRedirect, new RedirectCreate(clientId, uri));
        var id = response.IsSuccessStatusCode ? TryReadId(await response.Content.ReadAsStringAsync()) : null;
        if (id is int created)
        {
            RegisterDelete(
                AdminRoutes.PropertyById(AdminRoutes.ClientRedirect, created),
                (api, ct) => api.DeletePropertyAsync(AdminRoutes.ClientRedirect, created, ct));
        }

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"add {AdminRoutes.ClientRedirect} ({step}): HTTP status");
        Assert.That(id, Is.Not.Null, $"add {AdminRoutes.ClientRedirect} ({step}): response has no integer id");
        return id!.Value;
    }

    private async Task<ClientRead> ReadClientAsync(int id)
    {
        using var response = await w.GetClientAsync(id);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"GET {AdminRoutes.Client(id)}: HTTP status");
        return await AdminApiClient.ReadAsync<ClientRead>(response);
    }

    private async Task<IReadOnlyList<HistoryEntryDto>> ReadHistoryAsync(int clientId)
    {
        using var response = await w.GetHistoryAsync(HistoryEntity.Application, clientId);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), "GET client history: HTTP status");
        var history = await AdminApiClient.ReadAsync<HistoryResponseDto>(response);
        return history.History;
    }

    private void RegisterDelete(string route, Func<AdminApiClient, CancellationToken, Task<HttpResponseMessage>> delete)
    {
        var context = ctx;
        c.Register(route, async ct =>
        {
            using var response = await delete(context.AdminAs(ApiSuiteContext.WriterRole), ct);
            if (response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.NotFound)
            {
                return;
            }

            throw new InvalidOperationException(
                $"cleanup DELETE {route} returned HTTP {((int)response.StatusCode).ToString(CultureInfo.InvariantCulture)}");
        });
    }

    private static object UpdateBody(ClientRead current, string description) => new
    {
        id = current.Id,
        clientName = current.ClientName,
        description,
        enabled = current.Enabled,
        requirePkce = current.RequirePkce,
        requireClientSecret = current.RequireClientSecret,
        allowOfflineAccess = current.AllowOfflineAccess,
        accessTokenType = current.AccessTokenType,
    };

    private static string? FirstNewValueIn(HistoryEntryDto entry, IReadOnlyCollection<string> candidates)
    {
        if (entry.Changes is not { ValueKind: JsonValueKind.Array } changes)
        {
            return null;
        }

        foreach (var change in changes.EnumerateArray())
        {
            if (change.ValueKind == JsonValueKind.Object
                && change.TryGetProperty("newValue", out var value)
                && value.ValueKind == JsonValueKind.String
                && value.GetString() is string text
                && candidates.Contains(text, StringComparer.Ordinal))
            {
                return text;
            }
        }

        return null;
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

    private static string? TryReadString(string json, string property)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty(property, out var value)
                && value.ValueKind == JsonValueKind.String
                    ? value.GetString()
                    : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static void DisposeAll(IEnumerable<HttpResponseMessage> responses)
    {
        foreach (var response in responses)
        {
            response.Dispose();
        }
    }
}
