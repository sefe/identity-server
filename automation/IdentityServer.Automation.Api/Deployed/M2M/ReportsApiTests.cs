using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using IdentityServer.Automation.Api.Infrastructure;
using IdentityServer.Automation.Api.Infrastructure.Contracts;
using IdentityServer.Automation.Shared;

namespace IdentityServer.Automation.Api.Deployed.M2M;

[TestFixture]
[Category(Categories.Deployed)]
[Category(Categories.M2M)]
public sealed class ReportsApiTests
{
    private const string ReportApiResourceName = "identityserver";

    private static ApiSuiteContext Ctx => ApiSuiteContext.For(Categories.M2M);

    [TestCase(null)]
    [TestCase("ClientId")]
    [Description("M2M-008: the API-roles report returns the resource name and an assignments object whose values are arrays.")]
    public async Task Api_roles_report_returns_assignments(string? mapType)
    {
        var ids = Ctx.IdsAs(ApiSuiteContext.M2MCaller);
        var label = $"POST {IdsRoutes.ApiRolesReport} (roleMapType {mapType ?? "none"})";

        using var response = await ids.GetApiRolesReportAsync(new ApiRolesReportRequest(ReportApiResourceName, RoleMapType: mapType));

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), label);
        await response.Content.LoadIntoBufferAsync();
        var dto = await AdminApiClient.ReadAsync<ApiRolesAssignmentsDto>(response);
        Assert.That(dto.ApiResourceName, Is.EqualTo(ReportApiResourceName), label + ": apiResourceName");
        Assert.That(dto.Assignments, Is.Not.Null, label + ": assignments");

        var raw = await response.Content.ReadAsStringAsync();
        using var document = ParseJson(raw, label);
        var root = document.RootElement;
        Assert.That(root.ValueKind, Is.EqualTo(JsonValueKind.Object), label + ": body is not a JSON object");
        Assert.That(root.TryGetProperty("assignments", out var assignments), Is.True, label + ": body has no 'assignments' member");
        Assert.That(assignments.ValueKind, Is.EqualTo(JsonValueKind.Object), label + ": 'assignments' is not an object");

        var nonArrayRoles = assignments.EnumerateObject()
            .Where(p => p.Value.ValueKind != JsonValueKind.Array)
            .Select(p => p.Name)
            .ToArray();
        Assert.That(nonArrayRoles, Is.Empty, label + ": assignments members whose value is not an array");
    }

    [TestCase("{\"apiResourceName\":\"\"}", "ApiResourceName")]
    [TestCase("{\"apiResourceName\":\"identityserver\",\"roleMapType\":\"Bogus\"}", "RoleMapType")]
    [Description("M2M-009: an invalid API-roles report request is rejected with 400 and a validation error keyed by the offending member.")]
    public async Task Api_roles_report_validation(string body, string expectedKey)
    {
        var ids = Ctx.IdsAs(ApiSuiteContext.M2MCaller);
        var label = $"POST {IdsRoutes.ApiRolesReport} (expected key {expectedKey})";
        var json = JsonNode.Parse(body)?.AsObject() ?? throw new InvalidOperationException("test case body is not a JSON object");

        using var response = await ids.SendAsync(HttpMethod.Post, IdsRoutes.ApiRolesReport, json);

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), label);
        var raw = await response.Content.ReadAsStringAsync();
        using var document = ParseJson(raw, label);
        var root = document.RootElement;
        var hasErrors = root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("errors", out var errorsProbe)
            && errorsProbe.ValueKind == JsonValueKind.Object;
        Assert.That(hasErrors, Is.True, label + ": body has no 'errors' object");

        var errors = root.GetProperty("errors");
        var hasKey = errors.EnumerateObject()
            .Select(p => p.Name)
            .Any(name => string.Equals(name, expectedKey, StringComparison.OrdinalIgnoreCase));
        Assert.That(hasKey, Is.True, $"errors has no '{expectedKey}' key");
    }

    private static JsonDocument ParseJson(string raw, string label)
    {
        try
        {
            return JsonDocument.Parse(raw);
        }
        catch (JsonException)
        {
            Assert.Fail(label + ": body is not JSON");
            throw;
        }
    }
}
