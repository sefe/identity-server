using System.Text.Json;
using IdentityServer.Automation.Shared;
using NUnit.Framework;

namespace IdentityServer.Automation.Ui.Journeys.Journey;

[SetUpFixture]
public sealed class JourneySuiteSetUp : SuiteSetUpFixtureBase
{
    private static readonly string[] PositiveIntSymbols =
    {
        "TEST_SYSTEM_PERMISSION_ENV_ID",
        "UI_SEED_EXPIRED_SECRET_APP_ID",
        "UI_SEED_EXPIRING_SECRET_APP_ID",
        "UI_SEED_NOEXPIRY_SECRET_APP_ID",
        "UI_READONLY_APPLICATION_ID",
    };

    private static readonly JsonSerializerOptions IndentedJson = new() { WriteIndented = true };

    protected override string SuiteName => Categories.Journey;

    protected override Task OnPrerequisitesVerifiedAsync(AutomationSettings settings, SuiteDefinition suite)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var codes = new List<string>();
        foreach (var symbol in PositiveIntSymbols)
        {
            Collect(codes, () => settings.RequirePositiveInt(symbol));
        }

        Collect(codes, () => settings.RequireDataPrefix());

        if (codes.Count > 0)
        {
            var payload = JsonSerializer.Serialize(new { suite = SuiteName, codes }, IndentedJson);
            DiagnosticsSink.WriteSuiteFile(SuiteName, "invalid-prerequisites.json", payload, settings.Automation.Diagnostics);
            Assert.Fail(string.Join("; ", codes));
        }

        _ = PrerequisiteGuard.SecretMaxValidityYears(settings);
        return Task.CompletedTask;
    }

    private static void Collect(List<string> codes, Action check)
    {
        try
        {
            check();
        }
        catch (PrerequisiteException ex)
        {
            foreach (var code in ex.Codes)
            {
                if (!codes.Contains(code, StringComparer.Ordinal))
                {
                    codes.Add(code);
                }
            }
        }
    }
}
