using System.Reflection;
using IdentityServer.Automation.Shared;
using IdentityServer.Automation.Ui.Infrastructure;
using NUnit.Framework;

namespace IdentityServer.Automation.Ui.Support;

/// <summary>
/// UI-SUP-004..007: prerequisite guard, redaction, category wiring, the source lint and the environment binding predicate.
/// Inputs are synthetic snapshots and bodies only; nothing here reads the process environment or opens a browser.
/// </summary>
[TestFixture]
[Category(Categories.EnvironmentFree)]
public sealed class HarnessGuardTests
{
    private const string ProjectFileName = "IdentityServer.Automation.Ui.csproj";
    private const string JourneysNamespacePrefix = "IdentityServer.Automation.Ui.Journeys.";
    private const string SecretListPath = "Adapters/SecretList.cs";
    private const string BindingDisplayName = "qa-perm (Development)";
    private const string AdminBase = "https://admin.automation.invalid/";
    private const string IdsBase = "https://ids.automation.invalid/";
    private const string TierSymbol = "AUTOMATION_TARGET_TIER";
    private const string ReadOnlyAppSymbol = "UI_READONLY_APPLICATION_ID";

    private static readonly string[] AdminSecretSymbols =
    {
        "ADMIN_READER_USERNAME",
        "ADMIN_READER_PASSWORD",
        "ADMIN_WRITER_USERNAME",
        "ADMIN_WRITER_PASSWORD",
        "ADMIN_ADMIN_USERNAME",
        "ADMIN_ADMIN_PASSWORD",
    };

    private static readonly string[] MutatingJourneyClasses =
    {
        "ApplicationLifecycleTests",
        "ApiResourceLifecycleTests",
        "SecretAndExpiryBannerTests",
        "HistoryUndoTests",
        "RoleExportImportTests",
        "SystemPermissionRoleTests",
    };

    private static readonly string[] ScopedPrefixes = { "Adapters/", "Journeys/" };

    // Tokens are concatenated so this file never matches its own lint.
    private static readonly LintToken[] ScopedTokens =
    {
        new("LocatorCall", "." + "Locator("),
        new("XPathSelector", "xpath" + "="),
        new("CssSelector", "css" + "="),
        new("LocatorOr", "." + "Or("),
        new("LoadStateWait", "WaitFor" + "LoadStateAsync"),
        new("NetworkIdleWait", "Network" + "Idle"),
    };

    private static readonly LintToken[] ProjectTokens =
    {
        new("ThreadSleep", "Thread" + ".Sleep"),
        new("TaskDelay", "Task" + ".Delay"),
        new("FixedTimeoutWait", "WaitFor" + "TimeoutAsync"),
        new("AssertIgnore", "Assert" + ".Ignore"),
        new("Incon" + "clusive", "Incon" + "clusive"),
        new("IgnoreAttribute", "[" + "Ignore"),
        new("IgnoreHttpsErrorsTrue", "IgnoreHTTPSErrors" + " = true"),
    };

    private static readonly LintToken[] SecretListTokens =
    {
        new("InputValueRead", "Input" + "ValueAsync"),
    };

    [Test]
    public void Journey_suite_reports_the_six_admin_secrets_missing_for_an_empty_snapshot()
    {
        var manifest = SuiteManifest.Load();
        var suite = manifest.Get(Categories.Journey);

        var missing = PrerequisiteGuard.Missing(suite, manifest, Snapshot());

        Assert.That(suite.Secrets, Is.EquivalentTo(AdminSecretSymbols), "Journey secret symbols");
        Assert.That(missing, Is.SupersetOf(AdminSecretSymbols), "missing symbols");
        Assert.That(missing, Is.Unique, "missing symbols are listed once");
    }

    [TestCase("PROD")]
    [TestCase("prod")]
    public void Prod_target_tier_fails_with_forbidden_tier(string tier)
    {
        var manifest = SuiteManifest.Load();
        var suite = manifest.Get(Categories.Anonymous);
        var settings = AutomationSettings.Load(AnonymousSnapshot(tier), manifest, suite);

        var failure = Assert.Throws<PrerequisiteException>(() => PrerequisiteGuard.Validate(suite, manifest, settings));

        Assert.That(failure!.Codes, Does.Contain(PrerequisiteCodes.ForbiddenTier + ":" + TierSymbol));
    }

    [Test]
    public void Non_forbidden_target_tier_passes_the_same_validation()
    {
        var manifest = SuiteManifest.Load();
        var suite = manifest.Get(Categories.Anonymous);
        var settings = AutomationSettings.Load(AnonymousSnapshot("QA"), manifest, suite);

        Assert.DoesNotThrow(() => PrerequisiteGuard.Validate(suite, manifest, settings));
    }

    [Test]
    public void Anonymous_settings_reject_an_undeclared_journey_symbol()
    {
        var manifest = SuiteManifest.Load();
        var suite = manifest.Get(Categories.Anonymous);
        var settings = AutomationSettings.Load(Snapshot((ReadOnlyAppSymbol, "42")), manifest, suite);

        var failure = Assert.Throws<PrerequisiteException>(() => settings.Require(ReadOnlyAppSymbol));

        Assert.That(failure!.Code, Is.EqualTo(PrerequisiteCodes.Undeclared));
        Assert.That(failure.Message, Is.EqualTo(PrerequisiteCodes.Undeclared + ":" + ReadOnlyAppSymbol));
    }

    [Test]
    public void Redaction_masks_registered_values()
    {
        var secret = SyntheticSecret();
        SecretRegistry.Register(secret);

        var redacted = Redactor.RedactText("before " + secret + " after " + Uri.EscapeDataString(secret));

        Assert.That(redacted.Contains(secret, StringComparison.Ordinal), Is.False, "raw value survived redaction");
        Assert.That(redacted.Contains(Uri.EscapeDataString(secret), StringComparison.Ordinal), Is.False, "escaped value survived redaction");
        Assert.That(redacted, Is.EqualTo("before " + Redactor.Mask + " after " + Redactor.Mask));
    }

    [Test]
    public void SecretAssert_failure_messages_omit_the_secret()
    {
        var secret = SyntheticSecret();
        SecretRegistry.Register(secret);
        var text = "payload " + secret;

        var exposed = Assert.Throws<AssertionException>(() => SecretAssert.NotExposed(text, secret, "where " + secret));
        var exposedAny = Assert.Throws<AssertionException>(() => SecretAssert.NotExposedAny(text, "where " + secret));

        Assert.That(exposed!.Message.Contains(secret, StringComparison.Ordinal), Is.False, "NotExposed message carried the secret");
        Assert.That(exposed.Message, Does.Contain("registered secret re-exposed"));
        Assert.That(exposedAny!.Message.Contains(secret, StringComparison.Ordinal), Is.False, "NotExposedAny message carried the secret");
        Assert.That(exposedAny.Message, Does.Contain("registered secret value(s) re-exposed"));
        Assert.DoesNotThrow(() => SecretAssert.NotExposed("clean text", secret, "clean"));
    }

    [Test]
    public void Journey_test_classes_carry_deployed_and_their_suite_category()
    {
        var classes = JourneyTypes().Where(HasTests).ToList();
        Assert.That(classes, Is.Not.Empty, "no journey test classes found");

        var failures = new List<string>();
        foreach (var type in classes)
        {
            var categories = CategoryNames(type);
            var suite = SuiteSegment(type);
            if (!Categories.IsSuiteName(suite))
            {
                failures.Add(type.Name + ": namespace is not a suite");
                continue;
            }

            if (!categories.Contains(Categories.Deployed))
            {
                failures.Add(type.Name + ": missing " + Categories.Deployed);
            }

            if (!categories.Contains(suite))
            {
                failures.Add(type.Name + ": missing " + suite);
            }
        }

        Assert.That(failures, Is.Empty, string.Join("; ", failures));
    }

    [Test]
    public void Mutating_journey_classes_carry_the_mutating_category()
    {
        var assembly = typeof(HarnessGuardTests).Assembly;
        var failures = new List<string>();
        foreach (var name in MutatingJourneyClasses)
        {
            var type = assembly.GetType(JourneysNamespacePrefix + Categories.Journey + "." + name, throwOnError: false);
            if (type is null || !HasTests(type))
            {
                failures.Add(name + ": test class not found");
            }
            else if (!CategoryNames(type).Contains(Categories.Mutating))
            {
                failures.Add(name + ": missing " + Categories.Mutating);
            }
        }

        Assert.That(failures, Is.Empty, string.Join("; ", failures));
    }

    [Test]
    public void Suite_setup_fixtures_name_the_suite_of_their_namespace()
    {
        var fixtures = JourneyTypes().Where(t => t.IsDefined(typeof(SetUpFixtureAttribute), inherit: false)).ToList();
        Assert.That(fixtures.Select(SuiteSegment), Is.EquivalentTo(new[] { Categories.Anonymous, Categories.Journey }), "set-up fixture namespaces");

        var failures = new List<string>();
        foreach (var fixture in fixtures)
        {
            if (!typeof(SuiteSetUpFixtureBase).IsAssignableFrom(fixture))
            {
                failures.Add(fixture.Name + ": not a SuiteSetUpFixtureBase");
                continue;
            }

            var property = fixture.GetProperty("SuiteName", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            var instance = Activator.CreateInstance(fixture);
            var suiteName = property?.GetValue(instance) as string;
            if (!string.Equals(suiteName, SuiteSegment(fixture), StringComparison.Ordinal))
            {
                failures.Add(fixture.Name + ": SuiteName does not match its namespace");
            }
        }

        Assert.That(failures, Is.Empty, string.Join("; ", failures));
    }

    [Test]
    public void Source_lint_bans_brittle_locators_unobservable_waits_and_skips()
    {
        var projectDir = FindProjectDirectory();
        var failures = new List<string>();
        var scanned = 0;
        var scopedScanned = 0;
        var files = Directory.EnumerateFiles(projectDir, "*.cs", SearchOption.AllDirectories)
            .Where(f => string.Equals(Path.GetExtension(f), ".cs", StringComparison.OrdinalIgnoreCase))
            .OrderBy(f => f, StringComparer.Ordinal);
        foreach (var file in files)
        {
            var relative = Path.GetRelativePath(projectDir, file).Replace(Path.DirectorySeparatorChar, '/');
            if (IsBuildOutput(relative))
            {
                continue;
            }

            scanned++;
            var scoped = ScopedPrefixes.Any(p => relative.StartsWith(p, StringComparison.Ordinal));
            if (scoped)
            {
                scopedScanned++;
            }

            var secretList = string.Equals(relative, SecretListPath, StringComparison.Ordinal);
            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
            {
                if (IsCommentLine(lines[i].Trim()))
                {
                    continue;
                }

                MatchTokens(failures, relative, i + 1, lines[i], ProjectTokens);
                if (scoped)
                {
                    MatchTokens(failures, relative, i + 1, lines[i], ScopedTokens);
                }

                if (secretList)
                {
                    MatchTokens(failures, relative, i + 1, lines[i], SecretListTokens);
                }
            }
        }

        Assert.That(scanned, Is.GreaterThan(0), "no source files scanned");
        Assert.That(scopedScanned, Is.GreaterThan(0), "no adapter or journey files scanned");
        Assert.That(failures, Is.Empty, "banned tokens: " + string.Join("; ", failures));
    }

    [TestCase(0, null, false)]
    [TestCase(1, "", false)]
    [TestCase(2, "not json", false)]
    [TestCase(3, "{\"page\":1,\"pageSize\":1}", false)]
    [TestCase(4, "{\"page\":1,\"pageSize\":20,\"filters\":[]}", false)]
    [TestCase(5, "{\"page\":1,\"pageSize\":20,\"filters\":[{\"member\":\"DisplayName\",\"operator\":\"contains\",\"value\":\"qa-perm (Development)\"}]}", true)]
    [TestCase(6, "{\"page\":1,\"pageSize\":20,\"filters\":[{\"member\":\"DisplayName\",\"operator\":\"contains\",\"value\":\"qa-perm (Development) 2\"}]}", false)]
    [TestCase(7, "{\"page\":1,\"pageSize\":20,\"filters\":[{\"member\":\"DisplayName\",\"operator\":\"contains\",\"value\":\"qa-perm\"}]}", false)]
    [TestCase(8, "{\"page\":1,\"pageSize\":20,\"filters\":[{\"member\":\"DisplayName\",\"operator\":\"contains\",\"value\":\"QA-PERM (Development)\"}]}", false)]
    [TestCase(9, "{\"page\":1,\"pageSize\":20,\"filters\":[{\"member\":\"DisplayName\",\"operator\":\"contains\",\"value\":\"qa-perm \\u0028Development\\u0029\"}]}", true)]
    [TestCase(10, "{\"filters\":[{\"logic\":\"and\",\"filters\":[{\"value\":\"qa-perm (Development)\"}]}]}", true)]
    public void Binding_waiter_matches_only_filtered_environment_request(int index, string? body, bool expected)
    {
        var matched = BrowserSessionFixture.IsFilteredRequest(body, BindingDisplayName);

        Assert.That(matched, Is.EqualTo(expected), "case " + index);
    }

    private static EnvironmentSnapshot Snapshot(params (string Name, string Value)[] values)
    {
        var map = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var (name, value) in values)
        {
            map[name] = value;
        }

        return EnvironmentSnapshot.From(map);
    }

    private static EnvironmentSnapshot AnonymousSnapshot(string tier) =>
        Snapshot(
            ("IDS_BASE_URL", IdsBase),
            ("ADMIN_BASE_URL", AdminBase),
            (TierSymbol, tier),
            ("ADMIN_OIDC_REDIRECT_URI", AdminBase + "signin-oidc"));

    private static string SyntheticSecret() => "hg/" + Guid.NewGuid().ToString("N") + "+q";

    private static IEnumerable<Type> JourneyTypes() =>
        typeof(HarnessGuardTests).Assembly.GetTypes()
            .Where(t => t is { IsClass: true, IsAbstract: false, IsNested: false }
                && t.Namespace is not null
                && t.Namespace.StartsWith(JourneysNamespacePrefix, StringComparison.Ordinal))
            .OrderBy(t => t.FullName, StringComparer.Ordinal);

    private static string SuiteSegment(Type type) => type.Namespace![JourneysNamespacePrefix.Length..];

    private static bool HasTests(Type type) =>
        type.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public)
            .Any(m => m.IsDefined(typeof(TestAttribute), true)
                || m.IsDefined(typeof(TestCaseAttribute), true)
                || m.IsDefined(typeof(TestCaseSourceAttribute), true));

    private static HashSet<string> CategoryNames(Type type) =>
        type.GetCustomAttributes<CategoryAttribute>(inherit: true)
            .Select(a => a.Name)
            .ToHashSet(StringComparer.Ordinal);

    private static string FindProjectDirectory()
    {
        for (var directory = new DirectoryInfo(TestContext.CurrentContext.TestDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, ProjectFileName)))
            {
                return directory.FullName;
            }
        }

        Assert.Fail("PROJECT_DIR_NOT_FOUND:" + ProjectFileName);
        throw new InvalidOperationException("PROJECT_DIR_NOT_FOUND:" + ProjectFileName);
    }

    private static bool IsBuildOutput(string relative)
    {
        var segments = relative.Split('/');
        for (var i = 0; i < segments.Length - 1; i++)
        {
            if (string.Equals(segments[i], "bin", StringComparison.OrdinalIgnoreCase)
                || string.Equals(segments[i], "obj", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsCommentLine(string trimmed) =>
        trimmed.StartsWith("//", StringComparison.Ordinal)
        || trimmed.StartsWith("/*", StringComparison.Ordinal)
        || trimmed.StartsWith('*');

    private static void MatchTokens(List<string> failures, string relative, int lineNumber, string line, LintToken[] tokens)
    {
        foreach (var token in tokens)
        {
            if (line.Contains(token.Text, StringComparison.Ordinal))
            {
                failures.Add(relative + ":" + lineNumber + ": " + token.Name);
            }
        }
    }

    private sealed record LintToken(string Name, string Text);
}
