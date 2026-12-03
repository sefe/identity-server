using System.Net;
using System.Text.Json;
using IdentityServer.Automation.Api.Infrastructure;
using IdentityServer.Automation.Shared;

namespace IdentityServer.Automation.Api.Deployed.Anonymous;

[TestFixture]
[Category(Categories.Deployed)]
[Category(Categories.Anonymous)]
public sealed class ErrorContractTests
{
    private const string ExternalChallengeRoute = "/ExternalLogin/Challenge";
    private const string DataPrefixSymbol = "AUTOMATION_DATA_PREFIX";
    private const string LocalReturnUrl = "~/";
    private const string ForeignReturnUrl = "https://attacker.invalid/";
    private const string PlaceholderScheme = "x";

    private ApiSuiteContext _ctx = null!;
    private string _prefix = string.Empty;

    [OneTimeSetUp]
    public void ResolveContext()
    {
        _ctx = ApiSuiteContext.For(Categories.Anonymous);
        PrerequisiteGuard.RequireClassInputs(_ctx.Settings, DataPrefixSymbol);
        _prefix = _ctx.Settings.RequireDataPrefix();
    }

    // RISK-OBS-02a: the one deliberate 500 per run; the prefixed scheme name identifies it to operators.
    [Test]
    public async Task Unknown_scheme_returns_internal_error_problem()
    {
        var scheme = _prefix + "-" + _ctx.RunId8;
        var route = ChallengeRoute(scheme, LocalReturnUrl);

        using var r = await _ctx.IdsAs(null).SendAsync(HttpMethod.Get, route);

        await ProblemDetailsAssert.AssertProblemAsync(
            r,
            HttpStatusCode.InternalServerError,
            ProblemDetailsAssert.Titles.InternalError,
            new ProblemOptions(RequireProblemJson: true, RequireInstance: true));
        await ProblemDetailsAssert.AssertNotHtmlAsync(r);
    }

    // RISK-OBS-02b: a rejected return URL yields the 400 problem shape with a correlatable instance.
    [Test]
    public async Task Invalid_return_url_returns_problem_with_instance()
    {
        var route = ChallengeRoute(PlaceholderScheme, Uri.EscapeDataString(ForeignReturnUrl));
        var where = "RISK-OBS-02b GET " + ExternalChallengeRoute;

        using var r = await _ctx.IdsAs(null).SendAsync(HttpMethod.Get, route);

        Assert.That(r.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), where);
        Assert.That(r.Content.Headers.ContentType?.MediaType, Is.EqualTo(ProblemDetailsAssert.ProblemJson), where + ": media type");

        var root = await ProblemDetailsAssert.ReadJsonAsync(r);
        Assert.That(root.ValueKind, Is.EqualTo(JsonValueKind.Object), where + ": problem body must be a JSON object");

        var hasInstance = root.TryGetProperty("instance", out var instance)
            && instance.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(instance.GetString());
        Assert.That(hasInstance, Is.True, where + ": problem 'instance' must be a non-empty string");

        int? status = root.TryGetProperty("status", out var statusElement)
            && statusElement.ValueKind == JsonValueKind.Number
            && statusElement.TryGetInt32(out var statusValue)
                ? statusValue
                : null;
        Assert.That(status, Is.EqualTo(400), where + ": problem 'status' member");

        ProblemDetailsAssert.AssertNoInternals(root);
    }

    private static string ChallengeRoute(string scheme, string escapedReturnUrl) =>
        ExternalChallengeRoute + "?scheme=" + Uri.EscapeDataString(scheme) + "&returnUrl=" + escapedReturnUrl;
}
