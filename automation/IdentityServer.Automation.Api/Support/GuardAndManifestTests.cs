using System.Reflection;
using System.Runtime.CompilerServices;
using IdentityServer.Automation.Shared;
using NUnit.Framework;

namespace IdentityServer.Automation.Api.Support;

[TestFixture]
[Category(Categories.EnvironmentFree)]
public sealed class GuardAndManifestTests
{
    private const string DeployedRoot = "IdentityServer.Automation.Api.Deployed";
    private const string SupportNamespace = "IdentityServer.Automation.Api.Support";
    private const string TierSymbol = "AUTOMATION_TARGET_TIER";
    private const string PropagationSymbol = "CONFIG_PROPAGATION_MAX_SECONDS";
    private const string ValiditySymbol = "ADMIN_SECRET_MAX_VALIDITY_YEARS";
    private const string TxClientSymbol = "IDS_TX_CLIENT_ID";

    private static readonly string[] ExpectedSuites =
    {
        Categories.Anonymous,
        Categories.M2M,
        Categories.TokenExchange,
        Categories.Introspection,
        Categories.UserToken,
        Categories.AdminRead,
        Categories.AdminWrite,
    };

    private static readonly Type[] TestMethodAttributes =
    {
        typeof(TestAttribute),
        typeof(TestCaseAttribute),
        typeof(TestCaseSourceAttribute),
        typeof(TheoryAttribute),
    };

    private static readonly Assembly AutomationAssembly = typeof(GuardAndManifestTests).Assembly;

    [Test]
    public void Missing_lists_the_m2m_client_inputs_for_an_empty_snapshot()
    {
        var manifest = SuiteManifest.Load();
        var suite = manifest.Get(Categories.M2M);

        var missing = PrerequisiteGuard.Missing(suite, manifest, EnvironmentSnapshot.From(new Dictionary<string, string?>()));

        Assert.Multiple(() =>
        {
            Assert.That(missing, Does.Contain("IDS_M2M_CLIENT_ID"));
            Assert.That(missing, Does.Contain("IDS_M2M_CLIENT_SECRET"));
            Assert.That(missing, Does.Contain("IDS_BASE_URL"));
            Assert.That(missing, Is.Unique);
        });
    }

    [Test]
    public void Missing_is_empty_when_every_m2m_input_is_present()
    {
        var manifest = SuiteManifest.Load();

        var missing = PrerequisiteGuard.Missing(manifest.Get(Categories.M2M), manifest, EnvironmentSnapshot.From(CompleteM2MValues("TEST")));

        Assert.That(missing, Is.Empty);
    }

    [TestCase("PROD")]
    [TestCase("prod")]
    public void Validate_rejects_a_forbidden_target_tier(string tier)
    {
        var manifest = SuiteManifest.Load();
        var suite = manifest.Get(Categories.M2M);
        var values = CompleteM2MValues(tier);
        var settings = AutomationSettings.Load(EnvironmentSnapshot.From(values), manifest, suite);

        var ex = Assert.Throws<PrerequisiteException>(() => PrerequisiteGuard.Validate(suite, manifest, settings))!;

        Assert.Multiple(() =>
        {
            Assert.That(ex.Code, Is.EqualTo(PrerequisiteCodes.ForbiddenTier));
            Assert.That(ex.Symbol, Is.EqualTo(TierSymbol));
            Assert.That(ex.Codes, Is.EqualTo(new[] { PrerequisiteCodes.ForbiddenTier + ":" + TierSymbol }));
        });
        AssertOutputOmitsValues(ex, values);
    }

    [Test]
    public void Validate_reports_codes_and_symbols_without_echoing_invalid_values()
    {
        var manifest = SuiteManifest.Load();
        var suite = manifest.Get(Categories.M2M);
        var values = CompleteM2MValues("TEST");
        values["IDS_BASE_URL"] = "http://ids-synthetic-5e9a.example.invalid/tenant";
        values.Remove("IDS_M2M_CLIENT_SECRET");
        var settings = AutomationSettings.Load(EnvironmentSnapshot.From(values), manifest, suite);

        var ex = Assert.Throws<PrerequisiteException>(() => PrerequisiteGuard.Validate(suite, manifest, settings))!;

        Assert.Multiple(() =>
        {
            Assert.That(ex.Code, Is.EqualTo(PrerequisiteCodes.Missing));
            Assert.That(ex.Codes, Does.Contain(PrerequisiteCodes.Missing + ":IDS_M2M_CLIENT_SECRET"));
            Assert.That(ex.Codes, Does.Contain(PrerequisiteCodes.Invalid + ":IDS_BASE_URL"));
            Assert.That(ex.Codes, Does.Not.Contain(PrerequisiteCodes.Missing + ":IDS_M2M_CLIENT_ID"));
        });
        AssertOutputOmitsValues(ex, values);
    }

    [Test]
    public void M2M_scoped_settings_reject_an_undeclared_token_exchange_symbol()
    {
        var manifest = SuiteManifest.Load();
        var values = CompleteM2MValues("TEST");
        values[TxClientSymbol] = "synthetic-tx-client-71fd";
        var settings = AutomationSettings.Load(EnvironmentSnapshot.From(values), manifest, manifest.Get(Categories.M2M));

        var require = Assert.Throws<PrerequisiteException>(() => settings.Require(TxClientSymbol))!;
        var optional = Assert.Throws<PrerequisiteException>(() => settings.Optional(TxClientSymbol))!;

        Assert.Multiple(() =>
        {
            Assert.That(settings.IsDeclared(TxClientSymbol), Is.False);
            Assert.That(require.Code, Is.EqualTo(PrerequisiteCodes.Undeclared));
            Assert.That(require.Symbol, Is.EqualTo(TxClientSymbol));
            Assert.That(optional.Code, Is.EqualTo(PrerequisiteCodes.Undeclared));
        });
        AssertOutputOmitsValues(require, values);
        AssertOutputOmitsValues(optional, values);
    }

    [TestCase(PropagationSymbol, "301", 1, 300)]
    [TestCase(PropagationSymbol, "-5", 1, 300)]
    [TestCase(ValiditySymbol, "100", 1, 99)]
    [TestCase(ValiditySymbol, "1234", 1, 99)]
    public void RequireClassInt_outside_its_range_fails_invalid(string symbol, string raw, int min, int max)
    {
        var settings = AdminWriteSettings(symbol, raw);

        var failure = Assert.Throws<AssertionException>(() => PrerequisiteGuard.RequireClassInt(settings, symbol, min, max))!;

        bool hasInvalidCode = failure.Message.Contains(PrerequisiteCodes.Invalid + ":" + symbol, StringComparison.Ordinal);
        bool echoesValue = failure.Message.Contains(raw, StringComparison.Ordinal);
        Assert.Multiple(() =>
        {
            Assert.That(hasInvalidCode, Is.True, "expected " + PrerequisiteCodes.Invalid + " for " + symbol);
            Assert.That(echoesValue, Is.False, "the class-scoped failure echoed the configured value of " + symbol);
        });
    }

    [Test]
    public void Class_scoped_wrappers_accept_their_upper_bound_and_reject_one_more()
    {
        Assert.Multiple(() =>
        {
            Assert.That(PrerequisiteGuard.ConfigPropagationMaxSeconds(AdminWriteSettings(PropagationSymbol, "300")), Is.EqualTo(300));
            Assert.That(PrerequisiteGuard.SecretMaxValidityYears(AdminWriteSettings(ValiditySymbol, "99")), Is.EqualTo(99));
        });

        var propagation = Assert.Throws<AssertionException>(() => PrerequisiteGuard.ConfigPropagationMaxSeconds(AdminWriteSettings(PropagationSymbol, "301")))!;
        var validity = Assert.Throws<AssertionException>(() => PrerequisiteGuard.SecretMaxValidityYears(AdminWriteSettings(ValiditySymbol, "100")))!;

        bool propagationInvalid = propagation.Message.Contains(PrerequisiteCodes.Invalid + ":" + PropagationSymbol, StringComparison.Ordinal);
        bool validityInvalid = validity.Message.Contains(PrerequisiteCodes.Invalid + ":" + ValiditySymbol, StringComparison.Ordinal);
        Assert.Multiple(() =>
        {
            Assert.That(propagationInvalid, Is.True, "expected " + PrerequisiteCodes.Invalid + " for " + PropagationSymbol);
            Assert.That(validityInvalid, Is.True, "expected " + PrerequisiteCodes.Invalid + " for " + ValiditySymbol);
        });
    }

    [Test]
    public void Manifest_declares_exactly_the_seven_api_suites()
    {
        var manifest = SuiteManifest.Load();
        var names = manifest.Suites.Select(s => s.Name).ToArray();
        var mutating = manifest.Suites.Where(s => s.Mutating).Select(s => s.Name).ToArray();

        Assert.Multiple(() =>
        {
            Assert.That(manifest.Suites, Has.Count.EqualTo(7));
            Assert.That(names, Is.EqualTo(ExpectedSuites));
            Assert.That(names, Does.Not.Contain(Categories.Journey));
            Assert.That(manifest.NamespaceRoot, Is.EqualTo(DeployedRoot));
            Assert.That(mutating, Is.EqualTo(new[] { Categories.AdminWrite }));
        });
    }

    [Test]
    public void Each_suite_namespace_is_the_deployed_root_plus_its_name()
    {
        var manifest = SuiteManifest.Load();

        Assert.Multiple(() =>
        {
            foreach (var suite in manifest.Suites)
            {
                Assert.That(suite.Namespace, Is.EqualTo(DeployedRoot + "." + suite.Name), suite.Name);
            }
        });
    }

    [Test]
    public void Get_rejects_a_suite_name_in_the_wrong_case()
    {
        var manifest = SuiteManifest.Load();

        Assert.Throws<ArgumentException>(() => manifest.Get("m2m"));
        Assert.That(manifest.Get(Categories.M2M).Name, Is.EqualTo(Categories.M2M));
    }

    [Test]
    public void Deployed_test_classes_carry_deployed_and_exactly_their_suite_category()
    {
        var violations = new List<string>();
        var checkedClasses = 0;
        foreach (var type in TestClasses())
        {
            var suite = DeployedSuiteOf(type.Namespace);
            if (suite is null)
            {
                continue;
            }

            checkedClasses++;
            var name = type.FullName ?? type.Name;
            var categories = CategoriesOf(type);
            if (!ExpectedSuites.Contains(suite, StringComparer.Ordinal))
            {
                violations.Add($"{name}: namespace segment '{suite}' is not an API suite");
            }

            if (!categories.Contains(Categories.Deployed))
            {
                violations.Add($"{name}: missing category {Categories.Deployed}");
            }

            if (!categories.Contains(suite))
            {
                violations.Add($"{name}: missing category {suite}");
            }

            foreach (var other in categories.Where(c => Categories.IsSuiteName(c) && !string.Equals(c, suite, StringComparison.Ordinal)))
            {
                violations.Add($"{name}: carries the category of another suite, {other}");
            }

            if (string.Equals(suite, Categories.AdminWrite, StringComparison.Ordinal) && !categories.Contains(Categories.Mutating))
            {
                violations.Add($"{name}: AdminWrite class without category {Categories.Mutating}");
            }

            if (categories.Contains(Categories.EnvironmentFree))
            {
                violations.Add($"{name}: deployed class carries {Categories.EnvironmentFree}");
            }
        }

        Assert.That(checkedClasses, Is.GreaterThan(0), "no deployed test classes were discovered");
        Assert.That(violations, Is.Empty);
    }

    [Test]
    public void Every_set_up_fixture_names_the_suite_of_its_namespace()
    {
        var property = typeof(SuiteSetUpFixtureBase).GetProperty("SuiteName", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.That(property, Is.Not.Null, "SuiteSetUpFixtureBase.SuiteName was not found");

        var violations = new List<string>();
        var fixturesBySuite = ExpectedSuites.ToDictionary(s => s, _ => 0, StringComparer.Ordinal);
        foreach (var fixture in ConcreteClasses().Where(t => t.IsDefined(typeof(SetUpFixtureAttribute), true)))
        {
            var name = fixture.FullName ?? fixture.Name;
            var suite = DeployedSuiteOf(fixture.Namespace);
            if (suite is null || !string.Equals(fixture.Namespace, DeployedRoot + "." + suite, StringComparison.Ordinal))
            {
                violations.Add($"{name}: not declared directly in a {DeployedRoot}.<Suite> namespace");
                continue;
            }

            if (!typeof(SuiteSetUpFixtureBase).IsAssignableFrom(fixture))
            {
                violations.Add($"{name}: does not derive from {nameof(SuiteSetUpFixtureBase)}");
                continue;
            }

            var instance = Activator.CreateInstance(fixture, nonPublic: true);
            var declared = property!.GetValue(instance) as string;
            if (!string.Equals(declared, suite, StringComparison.Ordinal))
            {
                violations.Add($"{name}: SuiteName '{declared}' does not match namespace suite '{suite}'");
            }

            if (fixturesBySuite.ContainsKey(suite))
            {
                fixturesBySuite[suite]++;
            }
            else
            {
                violations.Add($"{name}: '{suite}' is not an API suite");
            }
        }

        foreach (var pair in fixturesBySuite.Where(p => p.Value != 1))
        {
            violations.Add($"{pair.Key}: expected exactly one set-up fixture, found {pair.Value}");
        }

        Assert.That(violations, Is.Empty);
    }

    [Test]
    public void Support_test_classes_are_environment_free_and_never_deployed()
    {
        var violations = new List<string>();
        var checkedClasses = 0;
        foreach (var type in TestClasses().Where(t => IsSupport(t.Namespace)))
        {
            checkedClasses++;
            var name = type.FullName ?? type.Name;
            var categories = CategoriesOf(type);
            if (!categories.Contains(Categories.EnvironmentFree))
            {
                violations.Add($"{name}: missing category {Categories.EnvironmentFree}");
            }

            if (categories.Contains(Categories.Deployed))
            {
                violations.Add($"{name}: carries category {Categories.Deployed}");
            }

            if (categories.Contains(Categories.Mutating))
            {
                violations.Add($"{name}: carries category {Categories.Mutating}");
            }
        }

        Assert.That(checkedClasses, Is.GreaterThan(0), "no support test classes were discovered");
        Assert.That(violations, Is.Empty);
    }

    [Test]
    public void Every_test_class_lives_in_support_or_a_deployed_suite_namespace()
    {
        var misplaced = TestClasses()
            .Where(t => !IsSupport(t.Namespace) && DeployedSuiteOf(t.Namespace) is null)
            .Select(t => t.FullName ?? t.Name)
            .ToList();

        Assert.That(misplaced, Is.Empty);
    }

    private static Dictionary<string, string?> CompleteM2MValues(string tier) => new(StringComparer.Ordinal)
    {
        ["IDS_BASE_URL"] = "https://ids-synthetic-3b41.example.invalid/",
        ["ADMIN_BASE_URL"] = "https://admin-synthetic-8c07.example.invalid/",
        [TierSymbol] = tier,
        ["IDS_M2M_CLIENT_ID"] = "synthetic-m2m-client-4c1e",
        ["IDS_M2M_CLIENT_SECRET"] = "synthetic-m2m-value-9b27d1",
        ["IDS_LIMITED_CLIENT_ID"] = "synthetic-limited-client-52aa",
        ["IDS_LIMITED_CLIENT_SECRET"] = "synthetic-limited-value-e803",
    };

    private static AutomationSettings AdminWriteSettings(string symbol, string raw)
    {
        var manifest = SuiteManifest.Load();
        var values = new Dictionary<string, string?>(StringComparer.Ordinal) { [symbol] = raw };
        return AutomationSettings.Load(EnvironmentSnapshot.From(values), manifest, manifest.Get(Categories.AdminWrite));
    }

    private static void AssertOutputOmitsValues(PrerequisiteException ex, IReadOnlyDictionary<string, string?> values)
    {
        var leaked = new List<string>();
        foreach (var pair in values)
        {
            if (string.Equals(pair.Key, TierSymbol, StringComparison.Ordinal) || string.IsNullOrEmpty(pair.Value))
            {
                continue;
            }

            bool inMessage = ex.Message.Contains(pair.Value, StringComparison.Ordinal);
            bool inGuidance = ex.Guidance is not null && ex.Guidance.Contains(pair.Value, StringComparison.Ordinal);
            if (inMessage || inGuidance)
            {
                leaked.Add(pair.Key);
            }
        }

        Assert.That(leaked, Is.Empty, "symbols whose synthetic values appeared in prerequisite output");
    }

    private static IEnumerable<Type> ConcreteClasses() =>
        AutomationAssembly.GetTypes()
            .Where(t => t.IsClass && !t.IsAbstract && !t.IsDefined(typeof(CompilerGeneratedAttribute), false));

    private static IEnumerable<Type> TestClasses() => ConcreteClasses().Where(HasTestMethods);

    private static bool HasTestMethods(Type type) =>
        type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static)
            .Any(m => TestMethodAttributes.Any(a => m.IsDefined(a, true)));

    private static HashSet<string> CategoriesOf(Type type) =>
        type.GetCustomAttributes<CategoryAttribute>(true).Select(a => a.Name).ToHashSet(StringComparer.Ordinal);

    private static bool IsSupport(string? ns) =>
        ns is not null && (string.Equals(ns, SupportNamespace, StringComparison.Ordinal) || ns.StartsWith(SupportNamespace + ".", StringComparison.Ordinal));

    private static string? DeployedSuiteOf(string? ns)
    {
        if (ns is null || !ns.StartsWith(DeployedRoot + ".", StringComparison.Ordinal))
        {
            return null;
        }

        var segment = ns[(DeployedRoot.Length + 1)..].Split('.')[0];
        return segment.Length == 0 ? null : segment;
    }
}
