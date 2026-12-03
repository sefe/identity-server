using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using IdentityServer.Automation.Api.Infrastructure;
using IdentityServer.Automation.Shared;
using NUnit.Framework;

namespace IdentityServer.Automation.Api.Support;

/// <summary>
/// API-SUP-002: redaction, SecretAssert and secret-create response bodies.
/// API-SUP-003: test-data naming, sweep rules, the cleanup registry and polling bounds.
/// Every value is synthetic, and assertions about secret values use boolean projections or SecretAssert only.
/// </summary>
[TestFixture]
[Category(Categories.EnvironmentFree)]
public sealed class RedactionAndNamingTests
{
    private const string Prefix = "qaauto1";
    private const string RunOne = "run-1";
    private const string JsonMediaType = "application/json";
    private const string SuppressedBody = "[secret-route body suppressed]";
    private static readonly string AuthorizationHeader = nameof(HttpRequestHeaders.Authorization);
    private static readonly string[] SensitiveFormFields =
        { "client_secret", "subject_token", "actor_token", "code", "code_verifier", "access_token" };
    private static readonly string[] UiKinds = { "app", "api", "sp", "env", "sec", "sc" };

    [Test]
    public void RedactHeaders_MasksAuthorizationValue()
    {
        var credential = Synthetic();
        var headers = new List<KeyValuePair<string, IEnumerable<string>>>
        {
            new(AuthorizationHeader, new[] { AuthHeaders.BearerScheme + " " + credential }),
            new("Accept", new[] { JsonMediaType }),
        };

        var output = Redactor.RedactHeaders(headers);

        bool masked = output.Contains(AuthorizationHeader + ": " + Redactor.Mask, StringComparison.Ordinal);
        bool acceptKept = output.Contains("Accept: " + JsonMediaType, StringComparison.Ordinal);
        Assert.That(masked, Is.True, "the Authorization header value is not masked");
        Assert.That(acceptKept, Is.True, "a non-sensitive header was altered");
        SecretAssert.NotExposed(output, credential, "RedactHeaders");
    }

    [Test]
    public void RedactForm_MasksCredentialFields()
    {
        var values = SensitiveFormFields.ToDictionary(field => field, _ => Synthetic(), StringComparer.Ordinal);
        const string plainFields = "grant_type=client_credentials&client_id=synthetic-client";
        var form = plainFields + "&" + string.Join("&", SensitiveFormFields.Select(field => field + "=" + values[field]));

        var output = Redactor.RedactForm(form);

        bool plainKept = output.StartsWith(plainFields + "&", StringComparison.Ordinal);
        Assert.That(plainKept, Is.True, "non-sensitive form fields were altered");
        foreach (var field in SensitiveFormFields)
        {
            bool masked = output.Contains("&" + field + "=" + Redactor.Mask, StringComparison.Ordinal);
            Assert.That(masked, Is.True, $"form field {field} is not masked");
            SecretAssert.NotExposed(output, values[field], "RedactForm " + field);
        }
    }

    [Test]
    public void RedactJson_MasksValueInsideSecretObjects()
    {
        var direct = Synthetic();
        var nested = Synthetic();
        var secretObject = new JsonObject
        {
            ["id"] = 5,
            ["type"] = "SharedSecret",
            ["value"] = direct,
            ["description"] = "synthetic description",
        }.ToJsonString();
        var nestedSecrets = new JsonObject
        {
            ["id"] = 9,
            ["clientSecrets"] = new JsonArray(new JsonObject { ["id"] = 6, ["value"] = nested }),
        }.ToJsonString();
        var plainObject = new JsonObject { ["name"] = "synthetic-setting", ["value"] = "plain-value" }.ToJsonString();

        var secretOut = Redactor.RedactJson(secretObject);
        var nestedOut = Redactor.RedactJson(nestedSecrets);
        var plainOut = Redactor.RedactJson(plainObject);

        SecretAssert.NotExposed(secretOut, direct, "RedactJson secret object");
        SecretAssert.NotExposed(nestedOut, nested, "RedactJson nested secret");
        bool directMasked = JsonNode.Parse(secretOut)?["value"]?.GetValue<string>() == Redactor.Mask;
        bool nestedMasked = JsonNode.Parse(nestedOut)?["clientSecrets"]?[0]?["value"]?.GetValue<string>() == Redactor.Mask;
        Assert.That(directMasked, Is.True, "value inside a secret object is not masked");
        Assert.That(nestedMasked, Is.True, "value inside a secrets collection is not masked");
        Assert.That(JsonNode.Parse(secretOut)?["description"]?.GetValue<string>(), Is.EqualTo("synthetic description"));
        Assert.That(JsonNode.Parse(plainOut)?["value"]?.GetValue<string>(), Is.EqualTo("plain-value"));
    }

    [Test]
    public void RedactText_MasksRegisteredValuesAndJwtShapedStrings()
    {
        var registered = Synthetic();
        SecretRegistry.Register(registered);
        var jwt = JwtInspector.BuildUnsigned(new Dictionary<string, object>
        {
            ["sub"] = "synthetic-subject",
            ["jti"] = Guid.NewGuid().ToString("N"),
        });
        var text = "before " + registered + " middle " + jwt + " after";

        var output = Redactor.RedactText(text);

        bool jwtShapedInput = Redactor.JwtPattern.IsMatch(jwt);
        bool surroundingKept = output.StartsWith("before ", StringComparison.Ordinal) && output.EndsWith(" after", StringComparison.Ordinal);
        Assert.That(jwtShapedInput, Is.True, "the synthetic token is not JWT-shaped");
        Assert.That(surroundingKept, Is.True, "non-secret text was altered");
        SecretAssert.NotExposed(output, registered, "RedactText registered value");
        SecretAssert.NotExposed(output, jwt, "RedactText JWT-shaped value");
        SecretAssert.NotContainsJwt(output, "RedactText");
    }

    [Test]
    public void SecretAssert_NotExposed_FailsWithoutEchoingTheSecret()
    {
        var secret = Synthetic();
        var exposedText = "before " + secret + " after";

        SecretAssert.NotExposed("nothing sensitive here", secret, "SUP-002 clean text");
        var failure = Assert.Throws<AssertionException>(() => SecretAssert.NotExposed(exposedText, secret, "SUP-002 probe"));

        var message = failure?.Message ?? string.Empty;
        bool failed = failure is not null;
        bool leaked = message.Contains(secret, StringComparison.Ordinal);
        bool located = message.Contains("SUP-002 probe", StringComparison.Ordinal);
        Assert.That(failed, Is.True, "NotExposed did not fail for exposed text");
        Assert.That(!leaked, Is.True, "the NotExposed failure message contains the secret");
        Assert.That(located, Is.True, "the NotExposed failure message does not name its location");
    }

    [Test]
    public void RedactResponseBody_MasksAndRegistersSecretCreateValues()
    {
        var v1 = Synthetic();
        bool knownBefore1 = SecretRegistry.Snapshot().Contains(v1);
        Assert.That(knownBefore1, Is.False, "synthetic value was registered before the response was redacted");

        var out1 = RedactingLoggingHandler.RedactResponseBody(HttpMethod.Post, AdminRoutes.ClientSecret, JsonMediaType, "{\"id\":7,\"value\":\"" + v1 + "\"}");

        SecretAssert.NotExposed(out1, v1, "ClientSecret");
        bool registered1 = SecretRegistry.Snapshot().Contains(v1);
        Assert.That(registered1, Is.True, "ClientSecret create value was not registered");
        var node1 = JsonNode.Parse(out1);
        bool masked1 = node1?["value"]?.GetValue<string>() == Redactor.Mask;
        Assert.That(masked1, Is.True, "ClientSecret create value is not masked");
        Assert.That(node1?["id"]?.GetValue<int>(), Is.EqualTo(7));

        var v2 = Synthetic();
        var route2 = AdminRoutes.ApiResourceSecret.ToUpperInvariant() + "/";
        var out2 = RedactingLoggingHandler.RedactResponseBody(HttpMethod.Put, route2, JsonMediaType, "{\"id\":8,\"value\":\"" + v2 + "\"}");

        SecretAssert.NotExposed(out2, v2, "ApiResourceSecret");
        bool registered2 = SecretRegistry.Snapshot().Contains(v2);
        Assert.That(registered2, Is.True, "ApiResourceSecret create value was not registered");
        bool masked2 = JsonNode.Parse(out2)?["value"]?.GetValue<string>() == Redactor.Mask;
        Assert.That(masked2, Is.True, "ApiResourceSecret create value is not masked");
    }

    [Test]
    public void RedactResponseBody_SuppressesUnparseableSecretRouteBodies()
    {
        var notJson = RedactingLoggingHandler.RedactResponseBody(HttpMethod.Post, AdminRoutes.ClientSecret, "text/plain", "not json");
        var empty = RedactingLoggingHandler.RedactResponseBody(HttpMethod.Post, AdminRoutes.ClientSecret, JsonMediaType, string.Empty);
        var deleteById = RedactingLoggingHandler.RedactResponseBody(HttpMethod.Delete, AdminRoutes.ClientSecretById(7), "text/plain", "not json");

        Assert.That(notJson, Is.EqualTo(SuppressedBody));
        Assert.That(empty, Is.EqualTo(SuppressedBody));
        Assert.That(deleteById, Is.EqualTo("not json"));
    }

    [Test]
    public void Next_FollowsTheProductNameContract()
    {
        var namer = new TestDataNamer(Prefix, RunOne);

        var name = namer.Next("cl");

        Assert.That(name, Does.Match("^qaauto1-[0-9a-f]{8}-cl-1$"));
        Assert.That(name.Length, Is.LessThanOrEqualTo(50));
        Assert.That(name, Does.Match("^[a-z0-9-]*$"));
        Assert.That(name, Does.StartWith(Prefix + "-" + TestDataNamer.ComputeRunId8(RunOne) + "-"));
    }

    [Test]
    public void NextCompact_IsAlphanumeric()
    {
        var namer = new TestDataNamer(Prefix, RunOne);

        var compact = namer.NextCompact("rl");

        Assert.That(compact, Does.Match("^[a-zA-Z0-9]+$"));
        Assert.That(compact, Does.Match("^qaauto1[0-9a-f]{8}rl[0-9]+$"));
        Assert.That(compact.Length, Is.LessThanOrEqualTo(50));
    }

    [Test]
    public void Owns_RecognisesOnlyNamesFromTheSameRun()
    {
        var namer = new TestDataNamer(Prefix, RunOne);
        var sameRun = new TestDataNamer(Prefix, RunOne);
        var otherRun = new TestDataNamer(Prefix, "run-2");
        var name = namer.Next("cl");
        var compact = namer.NextCompact("rl");
        var foreign = otherRun.Next("cl");
        var foreignCompact = otherRun.NextCompact("rl");

        Assert.That(namer.Owns(name), Is.True);
        Assert.That(namer.OwnsCompact(compact), Is.True);
        Assert.That(sameRun.Owns(name), Is.True);
        Assert.That(sameRun.OwnsCompact(compact), Is.True);
        Assert.That(namer.Owns(foreign), Is.False);
        Assert.That(namer.OwnsCompact(foreignCompact), Is.False);
        Assert.That(otherRun.Owns(name), Is.False);
        Assert.That(otherRun.OwnsCompact(compact), Is.False);
        Assert.That(namer.Owns(compact), Is.False);
        Assert.That(namer.OwnsCompact(name), Is.False);
        Assert.That(namer.Owns(null), Is.False);
    }

    [Test]
    public void SweepPattern_MatchesApiAndUiNames()
    {
        var pattern = TestDataNamer.SweepPattern(Prefix);
        var apiName = new TestDataNamer(Prefix, RunOne).Next("cl");
        var uiRun8 = TestDataNamer.ComputeRunId8("ui-run-7");

        Assert.That(pattern.IsMatch(apiName), Is.True, "Api-created name is not matched");
        foreach (var kind in UiKinds)
        {
            var uiName = Prefix + "-" + uiRun8 + "-" + kind + "-12";
            Assert.That(pattern.IsMatch(uiName), Is.True, $"Ui-created {kind} name is not matched");
        }

        Assert.That(pattern.IsMatch(new TestDataNamer(Prefix, RunOne).NextCompact("rl")), Is.False);
        Assert.That(pattern.IsMatch("qaauto2-" + uiRun8 + "-cl-1"), Is.False);
        Assert.That(pattern.IsMatch(Prefix + "-notahash-cl-1"), Is.False);
        Assert.That(pattern.IsMatch("production-client"), Is.False);
    }

    [Test]
    public void IsSweepCandidate_RequiresMoreThanTwentyFourHours()
    {
        var name = new TestDataNamer(Prefix, RunOne).Next("cl");
        var now = new DateTimeOffset(2026, 1, 15, 12, 0, 0, TimeSpan.Zero);

        Assert.That(TestDataNamer.IsSweepCandidate(name, now.AddHours(-25), now, Prefix), Is.True);
        Assert.That(TestDataNamer.IsSweepCandidate(name, now.AddHours(-24).AddSeconds(-1), now, Prefix), Is.True);
        Assert.That(TestDataNamer.IsSweepCandidate(name, now.AddHours(-24), now, Prefix), Is.False);
        Assert.That(TestDataNamer.IsSweepCandidate(name, now.AddHours(-1), now, Prefix), Is.False);
        Assert.That(TestDataNamer.IsSweepCandidate("production-client", now.AddDays(-30), now, Prefix), Is.False);
        Assert.That(TestDataNamer.IsSweepCandidate(null, now.AddDays(-30), now, Prefix), Is.False);
        Assert.That(TestDataNamer.IsSweepCandidate(name, now.UtcDateTime.AddHours(-25), now.UtcDateTime, Prefix), Is.True);
        Assert.That(TestDataNamer.IsSweepCandidate(name, now.UtcDateTime.AddHours(-23), now.UtcDateTime, Prefix), Is.False);
    }

    [TestCase("BAD")]
    [TestCase("abc")]
    [TestCase("qa-auto")]
    public void InvalidPrefix_IsRejected(string prefix)
    {
        Assert.Throws<ArgumentException>(() => _ = new TestDataNamer(prefix, RunOne));
        Assert.Throws<ArgumentException>(() => TestDataNamer.SweepPattern(prefix));
    }

    [Test]
    public void InvalidKind_IsRejected()
    {
        var namer = new TestDataNamer(Prefix, RunOne);

        Assert.Throws<ArgumentException>(() => namer.Next("x1"));
        Assert.Throws<ArgumentException>(() => namer.NextCompact("x1"));
    }

    [Test]
    public async Task CleanupRegistry_RunsActionsInReverseOrder()
    {
        var order = new List<string>();
        await using var registry = new CleanupRegistry();
        var routes = new[] { AdminRoutes.Client(101), AdminRoutes.Client(102), AdminRoutes.Client(103) };
        foreach (var route in routes)
        {
            registry.Register(route, Recorder(order, route));
        }

        var leftovers = await registry.RunAsync();

        Assert.That(leftovers, Is.Empty);
        Assert.That(order, Is.EqualTo(new[] { routes[2], routes[1], routes[0] }));
        Assert.That(registry.PendingCount, Is.Zero);
    }

    [Test]
    public async Task CleanupRegistry_RunsEveryActionRegisteredInParallel()
    {
        var ran = new ConcurrentBag<int>();
        await using var registry = new CleanupRegistry();

        await Task.WhenAll(Enumerable.Range(0, 50).Select(i => Task.Run(() =>
            registry.Register(AdminRoutes.Client(1000 + i), _ =>
            {
                ran.Add(i);
                return Task.CompletedTask;
            }))));

        Assert.That(registry.PendingCount, Is.EqualTo(50));
        var leftovers = await registry.RunAsync();

        Assert.That(leftovers, Is.Empty);
        Assert.That(ran.Count, Is.EqualTo(50));
        Assert.That(ran.Distinct().Count(), Is.EqualTo(50));
        Assert.That(registry.PendingCount, Is.Zero);
    }

    [Test]
    public async Task CleanupRegistry_FailingActionYieldsLeftoverCode()
    {
        var ran = new List<string>();
        await using var registry = new CleanupRegistry();
        var first = AdminRoutes.Client(201);
        var failing = AdminRoutes.Client(202);
        var last = AdminRoutes.Client(203);
        registry.Register(first, Recorder(ran, first));
        registry.Register(failing, _ => throw new InvalidOperationException("synthetic cleanup failure"));
        registry.Register(last, Recorder(ran, last));

        var leftovers = await registry.RunAsync();

        Assert.That(leftovers, Is.EqualTo(new[] { "CLEANUP_LEFTOVER:" + failing }));
        Assert.That(ran, Is.EqualTo(new[] { last, first }));
        Assert.Throws<AssertionException>(() => CleanupRegistry.AssertNoLeftovers(leftovers));
    }

    [Test]
    public void Poll_RejectsWindowsLongerThanThreeHundredSeconds()
    {
        var probes = 0;
        Func<CancellationToken, Task<int>> probe = _ =>
        {
            Interlocked.Increment(ref probes);
            return Task.FromResult(1);
        };
        var tooLong = TimeSpan.FromSeconds(301);

        Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Poll.AssertEventuallyAsync("synthetic eventually", probe, _ => true, tooLong));
        Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Poll.AssertStaysAsync("synthetic stays", probe, _ => true, tooLong));
        Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Poll.UntilAsync(probe, _ => true, tooLong));
        Assert.That(probes, Is.Zero, "a probe ran although the window was rejected");
    }

    private static string Synthetic() => "synthetic-" + Guid.NewGuid().ToString("N");

    private static Func<CancellationToken, Task> Recorder(List<string> sink, string route) => _ =>
    {
        lock (sink)
        {
            sink.Add(route);
        }

        return Task.CompletedTask;
    };
}
