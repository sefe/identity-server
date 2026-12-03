using System.Text.Json;
using System.Text.RegularExpressions;
using IdentityServer.Automation.Shared;
using NUnit.Framework;

namespace IdentityServer.Automation.Api.Support;

[TestFixture]
[Category(Categories.EnvironmentFree)]
public sealed class SourceGuardTests
{
    private const string ProjectFileName = "IdentityServer.Automation.Api.csproj";
    private const string AppSettingsFile = "appsettings.automation.json";
    private const string SuitesFile = "suites.json";
    private const string TestDataFolder = "TestData";
    private const string SettingsReaderFile = "Shared/AutomationSettings.cs";
    private const string DeployedFolder = "Deployed/";
    private const string AnonymousRouteFile = "Deployed/Anonymous/AdminAnonymousTests.cs";
    private const RegexOptions Invariant = RegexOptions.CultureInvariant;

    private static readonly Regex SensitiveKey = new("(?i)secret|password|token|api[-_]?key", Invariant);
    private static readonly Regex UrlPattern = new("(?i)https?://", Invariant);
    private static readonly Regex Placeholder = new(@"^(\s*|\$\{[A-Za-z0-9_]+\}|\{\{\s*[A-Za-z0-9_.]+\s*\}\}|<[A-Za-z0-9_ .-]+>|__[A-Z0-9_]+__)$", Invariant);
    private static readonly Regex NamePattern = new("^[A-Za-z][A-Za-z0-9_.]*$", Invariant);
    private static readonly Regex SymbolPattern = new("^[A-Z][A-Z0-9_]*$", Invariant);

    private static readonly JsonDocumentOptions JsonOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private static readonly SourceRule[] ForbiddenEverywhere =
    {
        Literal("fixed-sleep", "Task." + "Delay"),
        Literal("fixed-sleep", "Thread." + "Sleep"),
        Literal("fixed-sleep", "WaitFor" + "TimeoutAsync"),
        Literal("skip-outcome", "Assert." + "Ignore"),
        Literal("skip-outcome", "Assert." + "Inconclusive"),
        Literal("skip-outcome", "Assume." + "That"),
        Literal("skip-outcome", "Assert." + "Warn"),
        Literal("skip-outcome", "[" + "Ignore"),
        new("skip-outcome", new Regex(@",\s*" + "Ign" + @"ore\s*[(\]]", Invariant)),
        Literal("tls-bypass", "ServerCertificate" + "CustomValidationCallback"),
        Literal("tls-bypass", "DangerousAcceptAny" + "ServerCertificateValidator"),
        new("tls-bypass", new Regex("Ignore" + @"HTTPSErrors\s*=\s*true", Invariant)),
    };

    private static readonly SourceRule ProcessEnvironmentRule = Literal("process-environment", "GetEnvironment" + "Variable");

    private static readonly SourceRule[] ForbiddenInDeployed =
    {
        Literal("settings-bypass", "." + "Env" + "."),
        Literal("console-output", "Console." + "Write"),
        new("console-output", new Regex(@"TestContext\s*\.\s*" + @"Out\b", Invariant)),
    };

    private static readonly SourceRule LiteralRouteRule = Literal("literal-route", "\"" + "/api/");

    [Test]
    public void Automation_settings_hold_no_credentials_or_urls()
    {
        var projectDir = FindProjectDirectory();
        var violations = new List<string>();

        CollectCredentialViolations(projectDir, AppSettingsFile, violations);

        Assert.That(violations, Is.Empty);
    }

    [Test]
    public void Test_data_templates_hold_no_credentials_or_urls()
    {
        var projectDir = FindProjectDirectory();
        var folder = Path.Combine(projectDir, TestDataFolder);
        Assert.That(Directory.Exists(folder), Is.True, TestDataFolder + " folder is missing");

        var files = Directory.EnumerateFiles(folder, "*.json", SearchOption.AllDirectories)
            .Select(f => Relative(projectDir, f))
            .Where(r => !IsBuildOutput(r))
            .OrderBy(r => r, StringComparer.Ordinal)
            .ToList();
        Assert.That(files, Is.Not.Empty, "no TestData JSON files were found");

        var violations = new List<string>();
        foreach (var file in files)
        {
            CollectCredentialViolations(projectDir, file, violations);
        }

        Assert.That(violations, Is.Empty);
    }

    [Test]
    public void Suite_manifest_holds_names_only()
    {
        var projectDir = FindProjectDirectory();
        using var document = ParseJson(projectDir, SuitesFile);
        var root = document.RootElement;

        var hasSuites = root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("suites", out var suites)
            && suites.ValueKind == JsonValueKind.Array
            && suites.GetArrayLength() > 0;
        Assert.That(hasSuites, Is.True, SuitesFile + " declares no suites");

        var violations = new List<string>();
        WalkNames(root, "$", false, violations);

        Assert.That(violations, Is.Empty);
    }

    [Test]
    public void Sources_have_no_fixed_sleeps_skip_outcomes_or_tls_bypass()
    {
        var files = LoadSources(FindProjectDirectory());

        Assert.That(Scan(files, ForbiddenEverywhere), Is.Empty);
    }

    [Test]
    public void Process_environment_is_read_only_in_automation_settings()
    {
        var files = LoadSources(FindProjectDirectory());
        Assert.That(files.Select(f => f.RelativePath), Does.Contain(SettingsReaderFile));

        var others = files.Where(f => !string.Equals(f.RelativePath, SettingsReaderFile, StringComparison.Ordinal));

        Assert.That(Scan(others, new[] { ProcessEnvironmentRule }), Is.Empty);
    }

    [Test]
    public void Deployed_tests_neither_bypass_declared_settings_nor_write_to_the_console()
    {
        var deployed = DeployedSources(FindProjectDirectory());

        Assert.That(Scan(deployed, ForbiddenInDeployed), Is.Empty);
    }

    [Test]
    public void Deployed_tests_use_named_routes_instead_of_api_literals()
    {
        var deployed = DeployedSources(FindProjectDirectory())
            .Where(f => !string.Equals(f.RelativePath, AnonymousRouteFile, StringComparison.Ordinal));

        Assert.That(Scan(deployed, new[] { LiteralRouteRule }), Is.Empty);
    }

    [TestCase("// plain comment", true)]
    [TestCase("    /// <summary>doc comment</summary>", true)]
    [TestCase("/* block comment start", true)]
    [TestCase("     * block comment continuation", true)]
    [TestCase("     */", true)]
    [TestCase("var answer = 42; // trailing comment", false)]
    [TestCase("await RunAsync();", false)]
    [TestCase("", false)]
    public void Comment_lines_are_recognised_by_their_trimmed_prefix(string line, bool expected)
    {
        Assert.That(IsCommentLine(line), Is.EqualTo(expected));
    }

    [Test]
    public void Scan_skips_comment_lines_and_reports_only_path_and_line()
    {
        var token = "Task." + "Delay";
        var file = new SourceFile("Synthetic/Sample.cs", new[]
        {
            "/// <summary>" + token + " is described here.</summary>",
            "    // " + token,
            "     * " + token,
            "await " + token + "(5);",
        });

        var violations = Scan(new[] { file }, ForbiddenEverywhere);

        Assert.Multiple(() =>
        {
            Assert.That(violations, Is.EqualTo(new[] { "fixed-sleep: Synthetic/Sample.cs:4" }));
            Assert.That(violations.Any(v => v.Contains("await", StringComparison.Ordinal)), Is.False);
        });
    }

    private sealed record SourceRule(string Id, Regex Pattern);

    private sealed record SourceFile(string RelativePath, string[] Lines);

    private static SourceRule Literal(string id, string token) => new(id, new Regex(Regex.Escape(token), Invariant));

    private static string FindProjectDirectory()
    {
        for (var dir = new DirectoryInfo(TestContext.CurrentContext.TestDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, ProjectFileName)))
            {
                return dir.FullName;
            }
        }

        Assert.Fail(ProjectFileName + " was not found above the test directory");
        return string.Empty;
    }

    private static string Relative(string projectDir, string fullPath) =>
        Path.GetRelativePath(projectDir, fullPath).Replace('\\', '/');

    private static bool IsBuildOutput(string relativePath) =>
        relativePath.Split('/').Any(s => s.Equals("bin", StringComparison.OrdinalIgnoreCase) || s.Equals("obj", StringComparison.OrdinalIgnoreCase));

    private static List<SourceFile> LoadSources(string projectDir)
    {
        var files = Directory.EnumerateFiles(projectDir, "*.cs", SearchOption.AllDirectories)
            .Select(f => (Full: f, Rel: Relative(projectDir, f)))
            .Where(f => !IsBuildOutput(f.Rel))
            .OrderBy(f => f.Rel, StringComparer.Ordinal)
            .Select(f => new SourceFile(f.Rel, File.ReadAllLines(f.Full)))
            .ToList();
        Assert.That(files, Is.Not.Empty, "no C# sources were found under the project directory");
        return files;
    }

    private static List<SourceFile> DeployedSources(string projectDir)
    {
        var deployed = LoadSources(projectDir)
            .Where(f => f.RelativePath.StartsWith(DeployedFolder, StringComparison.Ordinal))
            .ToList();
        Assert.That(deployed, Is.Not.Empty, "no sources were found under " + DeployedFolder);
        return deployed;
    }

    private static bool IsCommentLine(string line)
    {
        var trimmed = line.Trim();
        return trimmed.StartsWith("//", StringComparison.Ordinal)
            || trimmed.StartsWith("/*", StringComparison.Ordinal)
            || trimmed.StartsWith('*');
    }

    private static List<string> Scan(IEnumerable<SourceFile> files, IEnumerable<SourceRule> rules)
    {
        var ruleList = rules.ToList();
        var violations = new List<string>();
        foreach (var file in files)
        {
            for (var i = 0; i < file.Lines.Length; i++)
            {
                var line = file.Lines[i];
                if (IsCommentLine(line))
                {
                    continue;
                }

                foreach (var rule in ruleList)
                {
                    if (rule.Pattern.IsMatch(line))
                    {
                        violations.Add($"{rule.Id}: {file.RelativePath}:{i + 1}");
                    }
                }
            }
        }

        return violations;
    }

    private static JsonDocument ParseJson(string projectDir, string relative)
    {
        var full = Path.Combine(projectDir, relative);
        Assert.That(File.Exists(full), Is.True, relative + " is missing");
        try
        {
            return JsonDocument.Parse(File.ReadAllText(full), JsonOptions);
        }
        catch (JsonException)
        {
            Assert.Fail(relative + " is not valid JSON");
            throw;
        }
    }

    private static void CollectCredentialViolations(string projectDir, string relative, List<string> violations)
    {
        using var document = ParseJson(projectDir, relative);
        WalkCredentials(document.RootElement, "$", false, relative, violations);
    }

    private static void WalkCredentials(JsonElement element, string path, bool sensitive, string file, List<string> violations)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
            {
                foreach (var property in element.EnumerateObject())
                {
                    if (UrlPattern.IsMatch(property.Name))
                    {
                        violations.Add($"url-key: {file} at {path}");
                    }

                    WalkCredentials(property.Value, path + "." + property.Name, sensitive || SensitiveKey.IsMatch(property.Name), file, violations);
                }

                break;
            }

            case JsonValueKind.Array:
            {
                var index = 0;
                foreach (var item in element.EnumerateArray())
                {
                    WalkCredentials(item, $"{path}[{index++}]", sensitive, file, violations);
                }

                break;
            }

            case JsonValueKind.String:
            {
                var value = element.GetString() ?? string.Empty;
                if (UrlPattern.IsMatch(value))
                {
                    violations.Add($"url: {file} at {path}");
                }

                if (sensitive && !Placeholder.IsMatch(value))
                {
                    violations.Add($"credential-value: {file} at {path}");
                }

                break;
            }
        }
    }

    private static void WalkNames(JsonElement element, string path, bool inArray, List<string> violations)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
            {
                foreach (var property in element.EnumerateObject())
                {
                    if (!NamePattern.IsMatch(property.Name))
                    {
                        violations.Add($"key-not-a-name: {SuitesFile} at {path}");
                        continue;
                    }

                    WalkNames(property.Value, path + "." + property.Name, false, violations);
                }

                break;
            }

            case JsonValueKind.Array:
            {
                var index = 0;
                foreach (var item in element.EnumerateArray())
                {
                    WalkNames(item, $"{path}[{index++}]", true, violations);
                }

                break;
            }

            case JsonValueKind.String:
            {
                var value = element.GetString() ?? string.Empty;
                var pattern = inArray ? SymbolPattern : NamePattern;
                if (!pattern.IsMatch(value))
                {
                    violations.Add($"not-a-name: {SuitesFile} at {path}");
                }

                break;
            }

            case JsonValueKind.True:
            case JsonValueKind.False:
                break;

            default:
                violations.Add($"unexpected-value: {SuitesFile} at {path}");
                break;
        }
    }
}
