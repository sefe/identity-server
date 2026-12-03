using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using NUnit.Framework;

namespace IdentityServer.Automation.Shared;

/// <summary>
/// Single naming contract for automation-created data: {Prefix}-{RunId8}-{kind}-{n}, plus a compact form for role names.
/// Api- and Ui-created names share the format matched by <see cref="SweepPattern"/>.
/// Non-mutating suites derive unique non-existent ids from <see cref="ComputeRunId8"/> and never create a namer.
/// </summary>
public sealed class TestDataNamer
{
    public const int MaxNameLength = 50;

    public static readonly TimeSpan SweepMinimumAge = TimeSpan.FromHours(24);

    private static readonly Regex PrefixPattern = new("^(?=[a-z0-9]{6,12}$)[a-z0-9]*auto[a-z0-9]*$", RegexOptions.CultureInvariant);
    private static readonly Regex KindPattern = new("^[a-z]{2,4}$", RegexOptions.CultureInvariant);
    private static readonly Regex ProductNamePattern = new("^[a-z0-9-]*$", RegexOptions.CultureInvariant);
    private static readonly Regex CompactNamePattern = new("^[a-z0-9]+$", RegexOptions.CultureInvariant);
    private static readonly ConcurrentDictionary<string, Regex> SweepPatterns = new(StringComparer.Ordinal);
    private readonly Regex _ownedPattern;
    private readonly Regex _ownedCompactPattern;
    private long _counter;

    public TestDataNamer(string prefix, string runId)
    {
        RequirePrefix(prefix);
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        Prefix = prefix;
        RunId8 = ComputeRunId8(runId);
        var escaped = Regex.Escape(prefix);
        _ownedPattern = new Regex("^" + escaped + "-" + RunId8 + "-[a-z]{2,4}-\\d+$", RegexOptions.CultureInvariant);
        _ownedCompactPattern = new Regex("^" + escaped + RunId8 + "[a-z]{2,4}\\d+$", RegexOptions.CultureInvariant);
    }

    public string Prefix { get; }

    public string RunId8 { get; }

    public static TestDataNamer FromSettings(AutomationSettings s)
    {
        ArgumentNullException.ThrowIfNull(s);
        return new TestDataNamer(s.RequireDataPrefix(), s.RunId);
    }

    /// <summary>First 8 lowercase hex characters of SHA-256 over the UTF-8 bytes of the run id.</summary>
    public static string ComputeRunId8(string runId)
    {
        ArgumentNullException.ThrowIfNull(runId);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(runId));
        return Convert.ToHexStringLower(hash, 0, 4);
    }

    /// <summary>Returns {Prefix}-{RunId8}-{kind}-{n} for entities whose product Name pattern is ^[a-z0-9-]*$.</summary>
    public string Next(string kind)
    {
        RequireKind(kind);
        var name = Prefix + "-" + RunId8 + "-" + kind + "-" + NextNumber();
        if (name.Length > MaxNameLength || !ProductNamePattern.IsMatch(name))
        {
            throw new InvalidOperationException("generated name violates the product name contract (^[a-z0-9-]*$, at most 50 characters)");
        }

        return name;
    }

    /// <summary>Returns {Prefix}{RunId8}{kind}{n} for role names, whose product pattern is ^[a-zA-Z0-9 ]+$.</summary>
    public string NextCompact(string kind)
    {
        RequireKind(kind);
        var name = Prefix + RunId8 + kind + NextNumber();
        if (name.Length > MaxNameLength || !CompactNamePattern.IsMatch(name))
        {
            throw new InvalidOperationException("generated compact name violates the role name contract (alphanumeric, at most 50 characters)");
        }

        return name;
    }

    public bool Owns(string? name) => name is not null && _ownedPattern.IsMatch(name);

    public bool OwnsCompact(string? name) => name is not null && _ownedCompactPattern.IsMatch(name);

    /// <summary>Matches names created by any run with the given prefix, from either automation project.</summary>
    public static Regex SweepPattern(string prefix)
    {
        RequirePrefix(prefix);
        return SweepPatterns.GetOrAdd(
            prefix,
            p => new Regex("^" + Regex.Escape(p) + "-[0-9a-f]{8}-[a-z]{2,4}-\\d+$", RegexOptions.CultureInvariant));
    }

    public static bool IsSweepCandidate(string? name, DateTimeOffset createdUtc, DateTimeOffset nowUtc, string prefix) =>
        name is not null && SweepPattern(prefix).IsMatch(name) && nowUtc - createdUtc > SweepMinimumAge;

    public static bool IsSweepCandidate(string? name, DateTime createdUtc, DateTime nowUtc, string prefix) =>
        IsSweepCandidate(name, AsUtc(createdUtc), AsUtc(nowUtc), prefix);

    public override string ToString() => $"TestDataNamer({Prefix}-{RunId8})";

    private string NextNumber() => Interlocked.Increment(ref _counter).ToString(CultureInfo.InvariantCulture);

    private static void RequirePrefix(string prefix)
    {
        if (prefix is null || !PrefixPattern.IsMatch(prefix))
        {
            throw new ArgumentException("data prefix must be 6-12 lowercase alphanumeric characters containing 'auto'", nameof(prefix));
        }
    }

    private static void RequireKind(string kind)
    {
        if (kind is null || !KindPattern.IsMatch(kind))
        {
            throw new ArgumentException("kind must match ^[a-z]{2,4}$, for example cl, app, api, sp, env, sec or sc", nameof(kind));
        }
    }

    private static DateTimeOffset AsUtc(DateTime value)
    {
        var utc = value.Kind switch
        {
            DateTimeKind.Local => value.ToUniversalTime(),
            DateTimeKind.Unspecified => DateTime.SpecifyKind(value, DateTimeKind.Utc),
            _ => value,
        };
        return new DateTimeOffset(utc, TimeSpan.Zero);
    }
}

/// <summary>
/// Thread-safe LIFO cleanup for data a test created. Prefer one registry per test; a suite registry is for suite-scoped data only.
/// Routes are non-secret descriptions such as /api/client/123 or ui:/applications/123. In the Ui project, actions drive the
/// Admin Portal UI only and use ui: routes.
/// Parallel work (Task.WhenAll) must collect its results first and register every created id sequentially on the test thread
/// before asserting, so that nothing created is lost when an assertion fails.
/// </summary>
public sealed class CleanupRegistry : IAsyncDisposable
{
    public const string LeftoverCode = "CLEANUP_LEFTOVER";
    public const string LeftoverFileName = "cleanup-leftovers.txt";

    public static readonly TimeSpan ActionTimeout = TimeSpan.FromSeconds(30);

    private readonly object _gate = new();
    private readonly List<CleanupEntry> _entries = new();
    private readonly List<string> _reported = new();
    private readonly AutomationSettings? _settings;
    private bool _disposed;

    public CleanupRegistry(AutomationSettings? settings = null) => _settings = settings;

    public int PendingCount
    {
        get
        {
            lock (_gate)
            {
                return _entries.Count;
            }
        }
    }

    public void Register(string route, Func<CancellationToken, Task> action)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(route);
        ArgumentNullException.ThrowIfNull(action);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _entries.Add(new CleanupEntry(route, action));
        }
    }

    /// <summary>
    /// Runs every registered action in reverse registration order, each with its own 30 second timeout.
    /// A failing action does not stop the rest; each failure yields CLEANUP_LEFTOVER:route in the result and in cleanup-leftovers.txt.
    /// </summary>
    public async Task<IReadOnlyList<string>> RunAsync(CancellationToken ct = default)
    {
        CleanupEntry[] snapshot;
        lock (_gate)
        {
            snapshot = _entries.ToArray();
            _entries.Clear();
        }

        var leftovers = new List<string>();
        var lines = new List<string>();
        for (var i = snapshot.Length - 1; i >= 0; i--)
        {
            var entry = snapshot[i];
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(ActionTimeout);
            try
            {
                await entry.Action(timeout.Token);
            }
            catch (Exception ex)
            {
                var code = LeftoverCode + ":" + Redactor.RedactText(entry.Route);
                leftovers.Add(code);
                lines.Add(code + " " + ex.GetType().Name + ": " + Redactor.RedactText(ex.Message));
            }
        }

        if (leftovers.Count > 0)
        {
            Report(leftovers, lines);
        }

        return leftovers;
    }

    public static void AssertNoLeftovers(IReadOnlyList<string> leftovers)
    {
        ArgumentNullException.ThrowIfNull(leftovers);
        if (leftovers.Count > 0)
        {
            Assert.Fail(string.Join("; ", leftovers));
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        await RunAsync(CancellationToken.None);
    }

    private void Report(List<string> leftovers, List<string> lines)
    {
        string content;
        lock (_gate)
        {
            _reported.AddRange(lines);
            content = string.Join("\n", _reported) + "\n";
        }

        DiagnosticsSink.ForCurrentTest(_settings).WriteFile(LeftoverFileName, content);
        TestContext.Progress.WriteLine("cleanup leftovers: " + string.Join("; ", leftovers));
    }

    private sealed record CleanupEntry(string Route, Func<CancellationToken, Task> Action);
}
