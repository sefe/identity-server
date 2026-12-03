using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using IdentityServer.Automation.Shared;

namespace IdentityServer.Automation.Ui.Support;

/// <summary>
/// Environment-free integrity checks of the framework-owned UI coverage map against the compiled journey test classes.
/// The map is read from the output directory and never modified.
/// </summary>
[TestFixture]
[Category(Categories.EnvironmentFree)]
public sealed class CoverageMapIntegrityTests
{
    private const string JourneysNamespace = "IdentityServer.Automation.Ui.Journeys";
    private const int ExpectedJourneyCount = 10;

    private static readonly string[] TopLevelKeys =
        { "sourceRepository", "sourceRevision", "owner", "updateRule", "measuredCoverage", "journeys" };

    private static readonly string[] JourneyKeys =
    {
        "journeyId", "intent", "suite", "requirementIds", "productSourcePaths", "routes", "roles",
        "stateInputs", "findingIds", "automationFiles", "assertions", "status",
    };

    private static readonly string[] JourneyStringKeys = { "journeyId", "intent", "suite" };

    private static readonly string[] NonEmptyArrayKeys =
        { "requirementIds", "productSourcePaths", "routes", "roles", "stateInputs", "automationFiles", "assertions" };

    private static readonly string[] StatusKeys = { "discovered", "implemented", "skipped", "executed" };

    private static readonly Regex AutomationFilePattern = new(
        @"^automation/IdentityServer\.Automation\.Ui/Journeys/(?<folder>[A-Z][A-Za-z0-9]*)/(?<stem>[A-Z][A-Za-z0-9_]*)\.cs$",
        RegexOptions.CultureInvariant);

    private static readonly Regex SymbolPattern = new("^[A-Z0-9_]+$", RegexOptions.CultureInvariant);
    private static readonly Regex RevisionPattern = new("^[0-9a-f]{40}$", RegexOptions.CultureInvariant);

    [Test]
    [Property("ScenarioId", "UI-SUP-001")]
    public void Map_declares_schema_keys_unavailable_coverage_and_ten_journeys()
    {
        using var map = LoadMap();
        var root = map.RootElement;
        Assert.That(root.ValueKind, Is.EqualTo(JsonValueKind.Object), "coverage map root must be a JSON object");

        Assert.Multiple(() =>
        {
            foreach (var key in TopLevelKeys)
            {
                Assert.That(root.TryGetProperty(key, out _), Is.True, $"missing top-level key '{key}'");
            }

            Assert.That(StringOrNull(root, "sourceRepository"), Is.Not.Null.And.Not.Empty, "sourceRepository must be a non-empty string");
            Assert.That(RevisionPattern.IsMatch(StringOrNull(root, "sourceRevision") ?? string.Empty), Is.True, "sourceRevision must be a 40-character lowercase commit SHA");
            Assert.That(StringOrNull(root, "owner"), Is.Not.Null.And.Not.Empty, "owner must be a non-empty string");
            Assert.That(StringOrNull(root, "updateRule"), Is.Not.Null.And.Not.Empty, "updateRule must be a non-empty string");
            Assert.That(StringOrNull(root, "measuredCoverage"), Is.EqualTo("unavailable"), "measuredCoverage must stay 'unavailable' until measured evidence exists");
            Assert.That(Member(root, "journeys").ValueKind, Is.EqualTo(JsonValueKind.Array), "journeys must be a JSON array");
        });

        var journeys = Journeys(root);
        Assert.That(journeys, Has.Count.EqualTo(ExpectedJourneyCount), $"the map must list exactly {ExpectedJourneyCount} journeys");

        Assert.Multiple(() =>
        {
            foreach (var journey in journeys)
            {
                var label = Label(journey);
                Assert.That(journey.ValueKind, Is.EqualTo(JsonValueKind.Object), $"{label}: journey must be a JSON object");

                foreach (var key in JourneyKeys)
                {
                    Assert.That(journey.ValueKind == JsonValueKind.Object && journey.TryGetProperty(key, out _), Is.True, $"{label}: missing key '{key}'");
                }

                foreach (var key in JourneyStringKeys)
                {
                    Assert.That(StringOrNull(journey, key), Is.Not.Null.And.Not.Empty, $"{label}: '{key}' must be a non-empty string");
                }

                foreach (var key in NonEmptyArrayKeys)
                {
                    Assert.That(StringArray(journey, key), Is.Not.Null.And.Not.Empty, $"{label}: '{key}' must be a non-empty array of strings");
                }

                Assert.That(StringArray(journey, "findingIds"), Is.Not.Null, $"{label}: 'findingIds' must be an array of strings");

                var status = Member(journey, "status");
                Assert.That(status.ValueKind, Is.EqualTo(JsonValueKind.Object), $"{label}: 'status' must be a JSON object");
                foreach (var key in StatusKeys)
                {
                    Assert.That(status.ValueKind == JsonValueKind.Object && status.TryGetProperty(key, out _), Is.True, $"{label}: missing status key '{key}'");
                }
            }
        });
    }

    [Test]
    [Property("ScenarioId", "UI-SUP-002")]
    public void Journey_ids_are_unique_and_equal_UI_J01_to_UI_J10()
    {
        using var map = LoadMap();
        var ids = Journeys(map.RootElement).Select(j => StringOrNull(j, "journeyId")).ToList();
        var expected = Enumerable.Range(1, ExpectedJourneyCount).Select(i => $"UI-J{i:D2}").ToList();

        Assert.Multiple(() =>
        {
            Assert.That(ids, Is.All.Not.Null, "every journey needs a string journeyId");
            Assert.That(ids, Is.Unique, "journey IDs must be unique");
            Assert.That(ids, Is.EquivalentTo(expected), "journey IDs must be exactly UI-J01..UI-J10");
        });
    }

    [Test]
    [Property("ScenarioId", "UI-SUP-002")]
    public void Each_journey_automation_file_maps_to_exactly_one_journey_class()
    {
        using var map = LoadMap();
        var journeys = Journeys(map.RootElement);
        var types = JourneyTypes();
        Assert.That(journeys, Is.Not.Empty, "the coverage map lists no journeys");

        Assert.Multiple(() =>
        {
            foreach (var journey in journeys)
            {
                var label = Label(journey);
                var files = StringArray(journey, "automationFiles");
                if (files is not { Count: 1 })
                {
                    Assert.That(files?.Count ?? 0, Is.EqualTo(1), $"{label}: automationFiles must contain exactly one path");
                    continue;
                }

                var match = AutomationFilePattern.Match(files[0]);
                Assert.That(match.Success, Is.True, $"{label}: automation file '{files[0]}' must be automation/IdentityServer.Automation.Ui/Journeys/<Suite>/<Class>.cs");
                if (!match.Success)
                {
                    continue;
                }

                var folder = match.Groups["folder"].Value;
                var stem = match.Groups["stem"].Value;
                Assert.That(folder, Is.EqualTo(StringOrNull(journey, "suite")), $"{label}: automation file folder must equal the journey suite");

                var expectedNamespace = JourneysNamespace + "." + folder;
                var candidates = types
                    .Where(t => string.Equals(t.Namespace, expectedNamespace, StringComparison.Ordinal)
                        && string.Equals(t.Name, stem, StringComparison.Ordinal))
                    .ToList();
                Assert.That(candidates, Has.Count.EqualTo(1), $"{label}: expected exactly one class {expectedNamespace}.{stem}");

                var implemented = Member(Member(journey, "status"), "implemented").ValueKind == JsonValueKind.True;
                if (candidates.Count == 1 && implemented)
                {
                    Assert.That(HasTests(candidates[0]), Is.True, $"{label}: implemented journey class {candidates[0].FullName} declares no test methods");
                }
            }
        });
    }

    [Test]
    [Property("ScenarioId", "UI-SUP-002")]
    public void Every_journey_test_class_is_listed_once_in_the_map()
    {
        using var map = LoadMap();
        var mapped = new List<string>();
        foreach (var journey in Journeys(map.RootElement))
        {
            foreach (var file in StringArray(journey, "automationFiles") ?? Array.Empty<string>())
            {
                var match = AutomationFilePattern.Match(file);
                if (match.Success)
                {
                    mapped.Add($"{JourneysNamespace}.{match.Groups["folder"].Value}.{match.Groups["stem"].Value}");
                }
            }
        }

        var testClasses = JourneyTypes()
            .Where(HasTests)
            .Select(t => t.FullName ?? t.Name)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToList();
        var unmapped = testClasses.Where(n => !mapped.Contains(n, StringComparer.Ordinal)).ToList();

        Assert.Multiple(() =>
        {
            Assert.That(testClasses, Is.Not.Empty, $"no test classes found under {JourneysNamespace}");
            Assert.That(unmapped, Is.Empty, "journey test classes missing from the coverage map: " + string.Join(", ", unmapped));
            Assert.That(mapped, Is.Unique, "a journey class is mapped by more than one journey");
        });
    }

    [Test]
    [Property("ScenarioId", "UI-SUP-003")]
    public void Status_flags_are_independent_booleans_and_executed_requires_implemented()
    {
        using var map = LoadMap();
        var journeys = Journeys(map.RootElement);
        Assert.That(journeys, Is.Not.Empty, "the coverage map lists no journeys");

        var violations = journeys.SelectMany(j => StatusViolations(Member(j, "status"), Label(j))).ToList();
        Assert.That(violations, Is.Empty, string.Join("; ", violations));
    }

    [TestCase("""{"discovered":true,"implemented":true,"skipped":false,"executed":false}""", true)]
    [TestCase("""{"discovered":true,"implemented":true,"skipped":false,"executed":true}""", true)]
    [TestCase("""{"discovered":true,"implemented":false,"skipped":false,"executed":false}""", true)]
    [TestCase("""{"discovered":true,"implemented":false,"skipped":false,"executed":true}""", false)]
    [TestCase("""{"discovered":true,"implemented":"yes","skipped":false,"executed":false}""", false)]
    [TestCase("""{"discovered":true,"implemented":true,"executed":false}""", false)]
    [TestCase("""{"discovered":true,"implemented":true,"skipped":false,"executed":false,"state":"implemented"}""", false)]
    [Property("ScenarioId", "UI-SUP-003")]
    public void Status_rule_accepts_and_rejects_flag_combinations(string statusJson, bool valid)
    {
        using var document = JsonDocument.Parse(statusJson);
        var violations = StatusViolations(document.RootElement, "sample");
        Assert.That(violations.Count == 0, Is.EqualTo(valid), string.Join("; ", violations));
    }

    [Test]
    [Property("ScenarioId", "UI-SUP-003")]
    public void State_inputs_are_symbol_names_declared_for_the_journey_suite()
    {
        using var map = LoadMap();
        var manifest = SuiteManifest.Load();
        var journeys = Journeys(map.RootElement);
        Assert.That(journeys, Is.Not.Empty, "the coverage map lists no journeys");

        Assert.Multiple(() =>
        {
            foreach (var journey in journeys)
            {
                var label = Label(journey);
                var inputs = StringArray(journey, "stateInputs");
                Assert.That(inputs, Is.Not.Null, $"{label}: 'stateInputs' must be an array of strings");
                if (inputs is null)
                {
                    continue;
                }

                Assert.That(inputs, Is.Unique, $"{label}: stateInputs must not repeat a symbol");

                var suiteName = StringOrNull(journey, "suite");
                IReadOnlySet<string>? declared = manifest.TryGet(suiteName, out var suite) ? DeclaredFor(manifest, suite) : null;
                Assert.That(declared, Is.Not.Null, $"{label}: suite '{suiteName}' is not defined in suites.json");

                for (var i = 0; i < inputs.Count; i++)
                {
                    var input = inputs[i];
                    if (!SymbolPattern.IsMatch(input))
                    {
                        Assert.That(SymbolPattern.IsMatch(input), Is.True, $"{label}: stateInputs[{i}] is not a symbol name (^[A-Z0-9_]+$)");
                    }
                    else if (declared is not null)
                    {
                        Assert.That(declared.Contains(input), Is.True, $"{label}: {input} is not declared for suite {suiteName} in suites.json");
                    }
                }
            }
        });
    }

    private static JsonDocument LoadMap()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "coverage", "ui-coverage-map.json");
        Assert.That(File.Exists(path), Is.True, "coverage/ui-coverage-map.json was not copied to the output directory");
        return JsonDocument.Parse(File.ReadAllText(path));
    }

    private static List<JsonElement> Journeys(JsonElement root)
    {
        var journeys = Member(root, "journeys");
        return journeys.ValueKind == JsonValueKind.Array ? journeys.EnumerateArray().ToList() : new List<JsonElement>();
    }

    private static JsonElement Member(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : default;

    private static string? StringOrNull(JsonElement element, string name)
    {
        var value = Member(element, name);
        return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    private static IReadOnlyList<string>? StringArray(JsonElement element, string name)
    {
        var value = Member(element, name);
        if (value.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var items = new List<string>();
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            items.Add(item.GetString() ?? string.Empty);
        }

        return items;
    }

    private static string Label(JsonElement journey) => StringOrNull(journey, "journeyId") ?? "<journey without id>";

    private static List<string> StatusViolations(JsonElement status, string label)
    {
        var violations = new List<string>();
        if (status.ValueKind != JsonValueKind.Object)
        {
            violations.Add($"{label}: status must be a JSON object");
            return violations;
        }

        foreach (var key in StatusKeys)
        {
            var kind = Member(status, key).ValueKind;
            if (kind is not (JsonValueKind.True or JsonValueKind.False))
            {
                violations.Add($"{label}: status.{key} must be a JSON boolean");
            }
        }

        foreach (var property in status.EnumerateObject())
        {
            if (!StatusKeys.Contains(property.Name, StringComparer.Ordinal))
            {
                violations.Add($"{label}: status has unexpected member '{property.Name}'");
            }
        }

        if (Member(status, "executed").ValueKind == JsonValueKind.True
            && Member(status, "implemented").ValueKind != JsonValueKind.True)
        {
            violations.Add($"{label}: status.executed is true but status.implemented is not");
        }

        return violations;
    }

    private static IReadOnlySet<string> DeclaredFor(SuiteManifest manifest, SuiteDefinition suite)
    {
        var declared = new HashSet<string>(StringComparer.Ordinal);
        declared.UnionWith(manifest.CommonRequired);
        declared.UnionWith(manifest.CommonOptional);
        if (suite.RequiresBrowser)
        {
            declared.UnionWith(manifest.BrowserOptional);
        }

        declared.UnionWith(suite.Required);
        declared.UnionWith(suite.Secrets);
        declared.UnionWith(suite.Optional);
        declared.UnionWith(suite.ClassScoped);
        return declared;
    }

    private static List<Type> JourneyTypes() =>
        typeof(CoverageMapIntegrityTests).Assembly.GetTypes()
            .Where(t => t.IsClass
                && !t.IsNested
                && !t.IsAbstract
                && t.Namespace is not null
                && t.Namespace.StartsWith(JourneysNamespace + ".", StringComparison.Ordinal))
            .ToList();

    private static bool HasTests(Type type) =>
        type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static)
            .Any(m => m.IsDefined(typeof(TestAttribute), true)
                || m.IsDefined(typeof(TestCaseAttribute), true)
                || m.IsDefined(typeof(TestCaseSourceAttribute), true));
}
