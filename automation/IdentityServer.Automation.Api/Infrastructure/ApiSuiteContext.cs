using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using IdentityServer.Automation.Api.Infrastructure.Contracts;
using IdentityServer.Automation.Shared;

namespace IdentityServer.Automation.Api.Infrastructure;

/// <summary>
/// Composition root for one deployed suite, keyed by its Categories name. Token values never appear in messages or ToString.
/// </summary>
public sealed class ApiSuiteContext : IAsyncDisposable
{
    public const string ReaderRole = EntraCredentials.ReaderRole;
    public const string WriterRole = EntraCredentials.WriterRole;
    public const string AdminRole = EntraCredentials.AdminRole;
    public const string M2MCaller = "m2m";
    public const string LimitedCaller = "limited";
    public const string AdminClientId = "identityserver.admin";
    public const string AdminScope = "identityserver.admin";
    public const string AdminRedirectSymbol = "ADMIN_OIDC_REDIRECT_URI";
    public const string SystemPermissionEnvironmentSymbol = "TEST_SYSTEM_PERMISSION_ENV_ID";
    public const string NamerUnavailableCode = "NAMER_UNAVAILABLE";
    public const string EnvironmentUnavailableCode = "SYSTEM_PERMISSION_ENV_UNAVAILABLE";

    private const string M2MClientIdSymbol = "IDS_M2M_CLIENT_ID";
    private const string M2MClientSecretSymbol = "IDS_M2M_CLIENT_SECRET";
    private const string LimitedClientIdSymbol = "IDS_LIMITED_CLIENT_ID";
    private const string LimitedClientSecretSymbol = "IDS_LIMITED_CLIENT_SECRET";
    private const string TxSubjectClientIdSymbol = "IDS_TX_SUBJECT_CLIENT_ID";
    private const string TxSubjectRedirectSymbol = "IDS_TX_SUBJECT_REDIRECT_URI";
    private const string TxSubjectScopeSymbol = "IDS_TX_SUBJECT_SCOPE";

    private static readonly ConcurrentDictionary<string, ApiSuiteContext> Contexts = new(StringComparer.Ordinal);
    private static readonly string[] KnownRoles = { ReaderRole, WriterRole, AdminRole };
    private static readonly Func<CancellationToken, Task<string?>> NoCredential = _ => Task.FromResult<string?>(null);

    private readonly Lazy<EntraTokenClient> _entra;
    private readonly Lazy<PkceUserTokenProvider> _userTokens;
    private readonly Lazy<TestDataNamer>? _namer;
    private readonly ConcurrentDictionary<string, CachedClientToken> _clientTokens = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _clientTokenGate = new(1, 1);
    private int _systemPermissionEnvironmentId;
    private int _disposed;

    private ApiSuiteContext(AutomationSettings settings, SuiteDefinition suite)
    {
        Settings = settings;
        Suite = suite;
        Factory = new ProtocolClientFactory(settings);
        SuiteCleanup = new CleanupRegistry(settings);
        _entra = new Lazy<EntraTokenClient>(() => new EntraTokenClient(Settings, Factory), LazyThreadSafetyMode.ExecutionAndPublication);
        _userTokens = new Lazy<PkceUserTokenProvider>(() => new PkceUserTokenProvider(Settings, Factory), LazyThreadSafetyMode.ExecutionAndPublication);
        if (suite.Mutating)
        {
            _namer = new Lazy<TestDataNamer>(() => TestDataNamer.FromSettings(Settings), LazyThreadSafetyMode.ExecutionAndPublication);
        }
    }

    public AutomationSettings Settings { get; }

    public SuiteDefinition Suite { get; }

    public ProtocolClientFactory Factory { get; }

    /// <summary>App-only Entra subject credentials for token exchange. This is not a login adapter.</summary>
    public EntraTokenClient Entra => _entra.Value;

    public PkceUserTokenProvider UserTokens => _userTokens.Value;

    public CleanupRegistry SuiteCleanup { get; }

    /// <summary>Available only in mutating suites (AdminWrite); elsewhere it throws NAMER_UNAVAILABLE:suite.</summary>
    public TestDataNamer Namer => _namer is not null
        ? _namer.Value
        : throw new InvalidOperationException(NamerUnavailableCode + ":" + Suite.Name);

    /// <summary>Run hash for unique non-existent ids; available to every suite.</summary>
    public string RunId8 => TestDataNamer.ComputeRunId8(Settings.RunId);

    public bool HasSystemPermissionEnvironmentId => Volatile.Read(ref _systemPermissionEnvironmentId) > 0;

    /// <summary>AdminWrite only. Set by the Writer preflight from TEST_SYSTEM_PERMISSION_ENV_ID; never looked up by name.</summary>
    public int SystemPermissionEnvironmentId
    {
        get
        {
            var id = Volatile.Read(ref _systemPermissionEnvironmentId);
            return id > 0 ? id : throw new InvalidOperationException(EnvironmentUnavailableCode + ":" + Suite.Name);
        }
    }

    private TimeSpan RefreshSkew => TimeSpan.FromSeconds(Math.Max(0, Settings.Automation.TokenCacheRefreshSkewSeconds));

    public static ApiSuiteContext For(string suiteName)
    {
        if (suiteName is not null && Contexts.TryGetValue(suiteName, out var context))
        {
            return context;
        }

        Assert.Fail($"suite context not initialised: {suiteName}");
        throw new InvalidOperationException($"suite context not initialised: {suiteName}");
    }

    public Task<string> GetM2MTokenAsync(string? scope = null, CancellationToken ct = default) =>
        GetClientTokenAsync(M2MCaller, M2MClientIdSymbol, M2MClientSecretSymbol, scope, ct);

    public Task<string> GetLimitedTokenAsync(string? scope = null, CancellationToken ct = default) =>
        GetClientTokenAsync(LimitedCaller, LimitedClientIdSymbol, LimitedClientSecretSymbol, scope, ct);

    public UserTokenRequest AdminPortalTokenRequest() =>
        new(AdminClientId, Settings.RequireUriUnder(AdminRedirectSymbol, Settings.AdminBaseUrl), AdminScope);

    public UserTokenRequest TokenExchangeSubjectRequest() =>
        new(
            Settings.Require(TxSubjectClientIdSymbol),
            Settings.RequireRedirectHost(TxSubjectRedirectSymbol),
            Settings.Require(TxSubjectScopeSymbol));

    public Task<string> GetTokenExchangeSubjectTokenAsync(CancellationToken ct = default) =>
        GetUserAccessTokenAsync(ReaderRole, TokenExchangeSubjectRequest(), ct);

    /// <summary>User access token for Reader, Writer or Admin, cached per role and client id. The default request targets the Admin Portal client.</summary>
    public async Task<string> GetUserAccessTokenAsync(string role, UserTokenRequest? request = null, CancellationToken ct = default)
    {
        var persona = CanonicalRole(role) ?? throw new ArgumentException($"unknown role: {role}", nameof(role));
        var req = request ?? AdminPortalTokenRequest();
        var tokens = await RoleTokenCache.GetAsync(
            persona,
            req.ClientId,
            () => UserTokens.AcquireAsync(req, EntraCredentials.FromSettings(Settings, persona), ct),
            RefreshSkew,
            ct);
        return tokens.AccessToken;
    }

    /// <summary>null is anonymous; Reader, Writer and Admin are user personas; m2m uses the client-credentials token.</summary>
    public AdminApiClient AdminAs(string? who)
    {
        if (who is null)
        {
            return new AdminApiClient(Factory.AdminHttp, NoCredential);
        }

        if (string.Equals(who.Trim(), M2MCaller, StringComparison.OrdinalIgnoreCase))
        {
            return new AdminApiClient(Factory.AdminHttp, async ct => await GetM2MTokenAsync(null, ct));
        }

        var persona = CanonicalRole(who) ?? throw new ArgumentException($"unknown admin caller: {who}", nameof(who));
        return new AdminApiClient(Factory.AdminHttp, async ct => await GetUserAccessTokenAsync(persona, null, ct));
    }

    /// <summary>null is anonymous; m2m and limited use their client-credentials tokens. Anything else throws ArgumentException.</summary>
    public IdsManagementApiClient IdsAs(string? who)
    {
        if (who is null)
        {
            return new IdsManagementApiClient(Factory.Http, NoCredential);
        }

        var caller = who.Trim();
        if (string.Equals(caller, M2MCaller, StringComparison.OrdinalIgnoreCase))
        {
            return new IdsManagementApiClient(Factory.Http, async ct => await GetM2MTokenAsync(null, ct));
        }

        if (string.Equals(caller, LimitedCaller, StringComparison.OrdinalIgnoreCase))
        {
            return new IdsManagementApiClient(Factory.Http, async ct => await GetLimitedTokenAsync(null, ct));
        }

        throw new ArgumentException($"unknown ids caller: {who}", nameof(who));
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Contexts.TryRemove(new KeyValuePair<string, ApiSuiteContext>(Suite.Name, this));
        try
        {
            await SuiteCleanup.DisposeAsync();
        }
        finally
        {
            Factory.Dispose();
            _clientTokenGate.Dispose();
        }
    }

    public override string ToString() => $"ApiSuiteContext({Suite.Name})";

    internal static async Task<ApiSuiteContext> CreateAsync(AutomationSettings settings, SuiteDefinition suite)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(suite);
        if (Contexts.TryRemove(suite.Name, out var previous))
        {
            await previous.DisposeAsync();
        }

        var context = new ApiSuiteContext(settings, suite);
        Contexts[suite.Name] = context;
        return context;
    }

    internal static bool TryGet(string? suiteName, [NotNullWhen(true)] out ApiSuiteContext? context)
    {
        if (suiteName is null)
        {
            context = null;
            return false;
        }

        return Contexts.TryGetValue(suiteName, out context);
    }

    internal void SetSystemPermissionEnvironmentId(int id)
    {
        if (!string.Equals(Suite.Name, Categories.AdminWrite, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(EnvironmentUnavailableCode + ":" + Suite.Name);
        }

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(id);
        Volatile.Write(ref _systemPermissionEnvironmentId, id);
    }

    internal static string? CanonicalRole(string? role)
    {
        var requested = role?.Trim();
        foreach (var known in KnownRoles)
        {
            if (string.Equals(known, requested, StringComparison.OrdinalIgnoreCase))
            {
                return known;
            }
        }

        return null;
    }

    private async Task<string> GetClientTokenAsync(string label, string idSymbol, string secretSymbol, string? scope, CancellationToken ct)
    {
        var key = idSymbol + "|" + (scope ?? string.Empty);
        var skew = RefreshSkew;
        if (_clientTokens.TryGetValue(key, out var cached) && cached.IsFresh(skew))
        {
            return cached.AccessToken;
        }

        await _clientTokenGate.WaitAsync(ct);
        try
        {
            if (_clientTokens.TryGetValue(key, out cached) && cached.IsFresh(skew))
            {
                return cached.AccessToken;
            }

            var clientId = Settings.Require(idSymbol);
            var secret = Settings.Require(secretSymbol);
            var response = await Factory.ClientCredentialsAsync(clientId, secret, scope, ct);
            var accessToken = response.AccessToken;
            if (response.IsError || string.IsNullOrEmpty(accessToken))
            {
                throw new AssertionException(
                    $"{label} client credentials failed ({response.ErrorType}, HTTP {(int)response.HttpStatusCode})");
            }

            var lifetime = Math.Max(0, response.ExpiresIn);
            _clientTokens[key] = new CachedClientToken(accessToken, DateTimeOffset.UtcNow.AddSeconds(lifetime));
            return accessToken;
        }
        finally
        {
            _clientTokenGate.Release();
        }
    }

    private sealed record CachedClientToken(string AccessToken, DateTimeOffset ExpiresAt)
    {
        public bool IsFresh(TimeSpan skew) => ExpiresAt - skew > DateTimeOffset.UtcNow;

        public override string ToString() => "CachedClientToken";
    }
}

/// <summary>
/// Base for the Api suite set-up fixtures. After the prerequisite guard passes it builds the context, runs the role and
/// AdminWrite environment preflights and calls OnContextReadyAsync, the only hook fixtures override. Teardown sweeps aged
/// AdminWrite data when allowed, runs the suite cleanup and disposes the context last.
/// </summary>
public abstract class ApiSuiteFixtureBase : SuiteSetUpFixtureBase
{
    public const string RoleMappingCode = "PREREQ_ROLE_MAPPING";
    public const string SweepFlagSymbol = "AUTOMATION_ALLOW_SWEEP";
    public const string SweepFileName = "sweep.txt";
    public const int DatasourcePageSize = 100;
    public const int SweepMaxDeletes = 50;
    private const int MaxPages = 500;
    private static readonly TimeSpan SweepDeleteTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan SweepDeadline = TimeSpan.FromMinutes(10);

    public static IReadOnlyDictionary<string, string> ExpectedRoleClaims { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [ApiSuiteContext.ReaderRole] = "Reader",
        [ApiSuiteContext.WriterRole] = "User",
        [ApiSuiteContext.AdminRole] = "Admin",
    };

    public static IReadOnlyList<string> RolesToVerify(SuiteDefinition suite)
    {
        ArgumentNullException.ThrowIfNull(suite);
        if (!suite.RequiresBrowser)
        {
            return Array.Empty<string>();
        }

        return suite.Name switch
        {
            Categories.AdminWrite => new[] { ApiSuiteContext.ReaderRole, ApiSuiteContext.WriterRole, ApiSuiteContext.AdminRole },
            Categories.TokenExchange or Categories.UserToken or Categories.AdminRead => new[] { ApiSuiteContext.ReaderRole },
            _ => Array.Empty<string>(),
        };
    }

    public sealed override async Task SuiteTearDownAsync()
    {
        if (!ApiSuiteContext.TryGet(SuiteName, out var ctx))
        {
            await base.SuiteTearDownAsync();
            return;
        }

        try
        {
            try
            {
                await SweepAsync(ctx);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                TestContext.Progress.WriteLine("sweep failed: " + ex.GetType().Name);
            }

            var leftovers = await ctx.SuiteCleanup.RunAsync(CancellationToken.None);
            if (leftovers.Count > 0)
            {
                DiagnosticsSink.WriteSuiteFile(
                    ctx.Suite.Name,
                    CleanupRegistry.LeftoverFileName,
                    string.Join("\n", leftovers) + "\n",
                    ctx.Settings.Automation.Diagnostics);
            }
        }
        finally
        {
            await ctx.DisposeAsync();
            await base.SuiteTearDownAsync();
        }
    }

    protected sealed override async Task OnPrerequisitesVerifiedAsync(AutomationSettings settings, SuiteDefinition suite)
    {
        var ctx = await ApiSuiteContext.CreateAsync(settings, suite);
        try
        {
            await VerifyRoleMappingAsync(ctx);
            if (string.Equals(suite.Name, Categories.AdminWrite, StringComparison.Ordinal))
            {
                await VerifyWriteEnvironmentAsync(ctx);
            }
        }
        catch (PrerequisiteException ex)
        {
            Assert.Fail(string.Join("; ", ex.Codes));
            return;
        }
        catch (EntraLoginFailedException ex)
        {
            Assert.Fail(ex.Code);
            return;
        }

        await OnContextReadyAsync(ctx);
    }

    protected virtual Task OnContextReadyAsync(ApiSuiteContext ctx) => Task.CompletedTask;

    private static async Task VerifyRoleMappingAsync(ApiSuiteContext ctx)
    {
        var failures = new List<string>();
        foreach (var role in RolesToVerify(ctx.Suite))
        {
            var token = await ctx.GetUserAccessTokenAsync(role);
            var roles = JwtInspector.Parse(token).Roles;
            if (!roles.Contains(ExpectedRoleClaims[role], StringComparer.Ordinal))
            {
                failures.Add(RoleMappingCode + ":" + role.ToUpperInvariant());
            }
        }

        if (failures.Count > 0)
        {
            Assert.Fail(string.Join("; ", failures));
        }
    }

    private static async Task VerifyWriteEnvironmentAsync(ApiSuiteContext ctx)
    {
        var expectedId = ctx.Settings.RequirePositiveInt(ApiSuiteContext.SystemPermissionEnvironmentSymbol);
        var writer = ctx.AdminAs(ApiSuiteContext.WriterRole);
        var request = DataSourceRequest.FirstPage(DatasourcePageSize);
        for (var page = 0; page < MaxPages; page++)
        {
            using var response = await writer.QueryAsync(AdminRoutes.SystemPermissionEnvironmentDatasource, request);
            var envelope = await AdminApiClient.ReadAsync<DataEnvelope<SystemPermissionEnvironmentRead>>(response);
            var rows = envelope.CurrentPageData ?? Array.Empty<SystemPermissionEnvironmentRead>();
            if (rows.Any(row => row.Id == expectedId))
            {
                ctx.SetSystemPermissionEnvironmentId(expectedId);
                return;
            }

            if (rows.Count == 0 || !request.HasMorePages(envelope.TotalItemCount))
            {
                break;
            }

            request = request.NextPage();
        }

        Assert.Fail(PrerequisiteCodes.Invalid + ":" + ApiSuiteContext.SystemPermissionEnvironmentSymbol);
    }

    private static async Task SweepAsync(ApiSuiteContext ctx)
    {
        var settings = ctx.Settings;
        if (!string.Equals(ctx.Suite.Name, Categories.AdminWrite, StringComparison.Ordinal)
            || !settings.IsDeclared(SweepFlagSymbol)
            || !settings.Flag(SweepFlagSymbol))
        {
            return;
        }

        var log = new List<string>();
        using var deadline = new CancellationTokenSource(SweepDeadline);
        try
        {
            if (!ctx.HasSystemPermissionEnvironmentId)
            {
                log.Add("sweep not run: environment preflight did not complete");
                return;
            }

            var prefix = settings.RequireDataPrefix();
            var scope = new SweepScope(
                ctx.AdminAs(ApiSuiteContext.AdminRole),
                TestDataNamer.SweepPattern(prefix),
                prefix,
                "-" + ctx.RunId8 + "-",
                log);
            var environmentId = ctx.SystemPermissionEnvironmentId;
            var ct = deadline.Token;

            await SweepKindAsync(
                scope,
                "clients",
                async token => (await CollectAsync<ClientShortRead>(scope.Admin, AdminRoutes.ClientDatasource, token))
                    .Where(c => c.SystemPermissionEnvironmentId == environmentId)
                    .Select(c => new SweepCandidate(HistoryEntity.Application, c.Id, c.ClientId, AdminRoutes.Client(c.Id)))
                    .ToList(),
                ct);

            await SweepKindAsync(
                scope,
                "api resources",
                async token => (await CollectAsync<JsonElement>(scope.Admin, AdminRoutes.ApiResourceDatasource, token))
                    .Where(row => IntProperty(row, "systemPermissionEnvironmentId") == environmentId)
                    .Select(row => ToCandidate(HistoryEntity.ApiResource, row, AdminRoutes.ApiResource))
                    .OfType<SweepCandidate>()
                    .ToList(),
                ct);

            await SweepKindAsync(
                scope,
                "system permissions",
                async token => (await CollectAsync<JsonElement>(scope.Admin, AdminRoutes.SystemPermissionDatasource, token))
                    .Select(row => ToCandidate(HistoryEntity.SystemPermission, row, AdminRoutes.SystemPermission))
                    .OfType<SweepCandidate>()
                    .ToList(),
                ct);

            log.Add($"sweep finished: {SweepMaxDeletes - scope.Remaining} delete attempt(s)");
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            log.Add("sweep stopped: deadline reached");
        }
        catch (PrerequisiteException ex)
        {
            log.Add("sweep not run: " + string.Join("; ", ex.Codes));
        }
        finally
        {
            DiagnosticsSink.WriteSuiteFile(ctx.Suite.Name, SweepFileName, string.Join("\n", log) + "\n", settings.Automation.Diagnostics);
        }
    }

    private static async Task SweepKindAsync(
        SweepScope scope,
        string label,
        Func<CancellationToken, Task<List<SweepCandidate>>> collect,
        CancellationToken ct)
    {
        List<SweepCandidate> candidates;
        try
        {
            candidates = await collect(ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or NotSupportedException or InvalidOperationException
            || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            scope.Log.Add(label + " listing failed: " + ex.GetType().Name + " " + Redactor.RedactText(ex.Message));
            return;
        }

        var eligible = candidates.Where(c => IsEligible(scope, c.Name)).ToList();
        scope.Log.Add($"{label}: {eligible.Count} name match(es) outside the current run");
        foreach (var candidate in eligible)
        {
            if (scope.Remaining <= 0)
            {
                scope.Log.Add($"{label}: delete budget of {SweepMaxDeletes} exhausted");
                return;
            }

            await DeleteAgedAsync(scope, candidate, ct);
        }
    }

    private static async Task DeleteAgedAsync(SweepScope scope, SweepCandidate candidate, CancellationToken ct)
    {
        var created = await EarliestHistoryAsync(scope.Admin, candidate, ct);
        if (created is null)
        {
            scope.Log.Add("skipped (no age evidence) " + candidate.Route);
            return;
        }

        if (!TestDataNamer.IsSweepCandidate(candidate.Name, created.Value, DateTimeOffset.UtcNow, scope.Prefix))
        {
            return;
        }

        scope.Remaining--;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(SweepDeleteTimeout);
        try
        {
            using var response = await scope.Admin.DeleteAsync(candidate.Route, timeout.Token);
            scope.Log.Add((response.IsSuccessStatusCode ? "deleted " : "delete returned HTTP " + Status(response) + " ") + candidate.Route);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            scope.Log.Add("delete timed out " + candidate.Route);
        }
        catch (HttpRequestException ex)
        {
            scope.Log.Add("delete failed (" + ex.GetType().Name + ") " + candidate.Route);
        }
    }

    private static async Task<DateTimeOffset?> EarliestHistoryAsync(AdminApiClient admin, SweepCandidate candidate, CancellationToken ct)
    {
        try
        {
            using var response = await admin.GetHistoryAsync(candidate.Kind, candidate.Id, ct);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            var history = await response.Content.ReadFromJsonAsync<HistoryResponseDto>(ProductJson.Options, ct);
            if (history?.History is not { Count: > 0 } entries)
            {
                return null;
            }

            return entries.Min(entry => entry.Timestamp);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or NotSupportedException
            || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return null;
        }
    }

    private static async Task<List<T>> CollectAsync<T>(AdminApiClient admin, string route, CancellationToken ct)
    {
        var items = new List<T>();
        var request = DataSourceRequest.FirstPage(DatasourcePageSize);
        for (var page = 0; page < MaxPages; page++)
        {
            using var response = await admin.QueryAsync(route, request, ct);
            if (!response.IsSuccessStatusCode)
            {
                throw new InvalidOperationException($"datasource {route} returned HTTP {Status(response)}");
            }

            var envelope = await response.Content.ReadFromJsonAsync<DataEnvelope<T>>(ProductJson.Options, ct);
            var rows = envelope?.CurrentPageData;
            if (envelope is null || rows is null || rows.Count == 0)
            {
                break;
            }

            items.AddRange(rows);
            if (!request.HasMorePages(envelope.TotalItemCount))
            {
                break;
            }

            request = request.NextPage();
        }

        return items;
    }

    private static bool IsEligible(SweepScope scope, string? name) =>
        name is not null && scope.Pattern.IsMatch(name) && !name.Contains(scope.CurrentRunMarker, StringComparison.Ordinal);

    private static SweepCandidate? ToCandidate(HistoryEntity kind, JsonElement row, Func<int, string> route)
    {
        var id = IntProperty(row, "id");
        return id is > 0 ? new SweepCandidate(kind, id.Value, StringProperty(row, "name"), route(id.Value)) : null;
    }

    private static int? IntProperty(JsonElement row, string name) =>
        row.ValueKind == JsonValueKind.Object
        && row.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.Number
        && value.TryGetInt32(out var number)
            ? number
            : null;

    private static string? StringProperty(JsonElement row, string name) =>
        row.ValueKind == JsonValueKind.Object
        && row.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static string Status(HttpResponseMessage response) =>
        ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture);

    private sealed record SweepCandidate(HistoryEntity Kind, int Id, string? Name, string Route);

    private sealed class SweepScope(AdminApiClient admin, Regex pattern, string prefix, string currentRunMarker, List<string> log)
    {
        public AdminApiClient Admin { get; } = admin;

        public Regex Pattern { get; } = pattern;

        public string Prefix { get; } = prefix;

        public string CurrentRunMarker { get; } = currentRunMarker;

        public List<string> Log { get; } = log;

        public int Remaining { get; set; } = SweepMaxDeletes;
    }
}
