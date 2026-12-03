using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace IdentityServer.Automation.Api.Infrastructure.Contracts;

// Black-box copies of the product wire contracts; no product assembly is referenced.
// Members are written camelCase through JsonSerializerDefaults.Web. Admin API enums travel as numbers.
public static class ProductJson
{
    public static JsonSerializerOptions Options { get; } = new(JsonSerializerDefaults.Web);
}

// Telerik.DataSource FilterOperator ordinals.
public static class FilterOperators
{
    public const int IsLessThan = 0;
    public const int IsLessThanOrEqualTo = 1;
    public const int IsEqualTo = 2;
    public const int IsNotEqualTo = 3;
    public const int IsGreaterThanOrEqualTo = 4;
    public const int IsGreaterThan = 5;
    public const int StartsWith = 6;
    public const int EndsWith = 7;
    public const int Contains = 8;
    public const int IsContainedIn = 9;
    public const int DoesNotContain = 10;
}

public static class ClientAccessTokenTypes
{
    public const int Jwt = 0;
    public const int Reference = 1;
}

public static class RoleMapTypes
{
    public const string SecurityGroup = "SecurityGroup";
    public const string UserObjectId = "UserObjectId";
    public const string ClientId = "ClientId";
}

public static class HistoryEventTypes
{
    public const string Created = "Created";
    public const string Updated = "Updated";
    public const string Deleted = "Deleted";
}

public static class HistoryEntityTypes
{
    public const string Client = "ClientExt";
    public const string ClientSecret = "ClientSecretExt";
    public const string ClientScope = "ClientScopeExt";
    public const string ClientRedirectUri = "ClientRedirectUriExt";
    public const string ClientCorsOrigin = "ClientCorsOriginExt";
    public const string ClientRole = "ClientRole";
    public const string ApiResource = "ApiResourceExt";
    public const string ApiResourceSecret = "ApiResourceSecretExt";
    public const string ApiScope = "ApiScopeExt";
    public const string SystemPermission = "SystemPermission";
    public const string SystemPermissionEnvironment = "SystemPermissionEnvironment";
    public const string SystemPermissionRole = "SystemPermissionRole";
}

public sealed record SortDescriptor(string Member, int SortDirection = 0)
{
    public const int Ascending = 0;
    public const int Descending = 1;
}

public sealed record FilterDescriptor(string Member, int Operator, object? Value);

// Mirrors the product Swagger example: skip, page, pageSize, sorts, filters, groups, aggregates, groupPaging.
public sealed record DataSourceRequest(int Page, int PageSize)
{
    public int Skip => Page > 1 ? (Page - 1) * PageSize : 0;
    public IReadOnlyList<SortDescriptor> Sorts { get; init; } = [];
    public IReadOnlyList<FilterDescriptor> Filters { get; init; } = [];
    public IReadOnlyList<JsonElement> Groups { get; init; } = [];
    public IReadOnlyList<JsonElement> Aggregates { get; init; } = [];
    public bool GroupPaging { get; init; }

    public static DataSourceRequest FirstPage(int pageSize)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);
        return new DataSourceRequest(1, pageSize);
    }

    public static DataSourceRequest FilteredBy(string member, int filterOperator, object? value, int pageSize = 100)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(member);
        return FirstPage(pageSize) with { Filters = [new FilterDescriptor(member, filterOperator, value)] };
    }

    public DataSourceRequest NextPage() => this with { Page = Page + 1 };

    public bool HasMorePages(int totalItemCount) => (long)Page * PageSize < totalItemCount;
}

public sealed record DataEnvelope<T>(IReadOnlyList<T>? CurrentPageData, int TotalItemCount, IReadOnlyList<JsonElement>? GroupedData)
{
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; init; }
}

public sealed record ClientCreate(
    string ClientId,
    string ClientName,
    IReadOnlyList<string> AllowedGrantTypes,
    int SystemPermissionEnvironmentId,
    int AccessTokenType = ClientAccessTokenTypes.Jwt,
    string? Description = null,
    bool Enabled = true,
    bool RequirePkce = true,
    bool RequireClientSecret = true);

public sealed record ClientSecretCreate(int ClientId, string Description, int ValidityPeriodYears);

public sealed record CloneRequest(int Id, string ClientId, string ClientName, int SystemPermissionEnvironmentId);

public sealed record ClientScopeCreate(int ClientId, string Scope);

public sealed record RedirectCreate(int ClientId, string RedirectUri);

public sealed record CorsCreate(int ClientId, string Origin);

public sealed record ClientRoleCreate(int ClientId, string RoleName);

public sealed record ClientRead(
    int Id,
    string ClientId,
    string ClientName,
    string? Description,
    bool Enabled,
    bool RequirePkce,
    bool RequireClientSecret,
    int AccessTokenType,
    bool AllowOfflineAccess,
    int SystemPermissionId,
    string? SystemPermissionName,
    int SystemPermissionEnvironmentId,
    string? SystemPermissionEnvironmentName,
    IReadOnlyList<ClientGrantRead>? AllowedGrantTypes,
    IReadOnlyList<ClientRedirectRead>? RedirectUris,
    IReadOnlyList<ClientCorsRead>? AllowedCorsOrigins,
    IReadOnlyList<SecretRead>? ClientSecrets,
    IReadOnlyList<ClientScopeRead>? AllowedScopes,
    IReadOnlyList<ClientRoleRead>? Roles)
{
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; init; }

    [JsonIgnore]
    public IReadOnlyList<string> GrantTypeNames => AllowedGrantTypes?.Select(g => g.GrantType).ToArray() ?? [];
}

public sealed record ClientGrantRead(int Id, int ClientId, string GrantType)
{
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; init; }
}

public sealed record ClientRedirectRead(int Id, int ClientId, string RedirectUri)
{
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; init; }
}

public sealed record ClientCorsRead(int Id, int ClientId, string Origin)
{
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; init; }
}

public sealed record ClientScopeRead(int Id, int ClientId, string Scope, bool ApiResourceEnabled)
{
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; init; }
}

public sealed record ClientRoleRead(int Id, int ClientId, string RoleName, IReadOnlyList<JsonElement>? Mappings)
{
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; init; }
}

public sealed record SecretRead(
    int Id,
    string? Description,
    [property: JsonConverter(typeof(NullableUtcDateTimeOffsetConverter))] DateTimeOffset? Expiration,
    string? Type,
    string? Preview,
    [property: JsonConverter(typeof(NullableUtcDateTimeOffsetConverter))] DateTimeOffset? Created)
{
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; init; }
}

public sealed record ClientShortRead(
    int Id,
    string ClientId,
    string ClientName,
    int SystemPermissionId,
    string? SystemPermissionName,
    int SystemPermissionEnvironmentId,
    string? SystemPermissionEnvironmentName,
    IReadOnlyList<string>? SystemPermissionEnvironmentOwnersList,
    [property: JsonConverter(typeof(NullableUtcDateTimeOffsetConverter))] DateTimeOffset? Created,
    string? CreatedBy,
    [property: JsonConverter(typeof(NullableUtcDateTimeOffsetConverter))] DateTimeOffset? Updated,
    string? UpdatedBy)
{
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; init; }
}

public sealed record ApiResourceCreate(string Name, string DisplayName, string? Description, int SystemPermissionEnvironmentId, bool Enabled = true);

public sealed record ApiResourceSecretCreate(int ApiResourceId, string Description, int ValidityPeriodYears);

public sealed record ApiResourceScopeCreate(int ApiResourceId, string Name, string DisplayName, string? Description, bool Enabled = true, bool Required = false);

public sealed record ApiResourceRead(
    int Id,
    string Name,
    string DisplayName,
    string? Description,
    bool Enabled,
    int SystemPermissionId,
    string? SystemPermissionName,
    int SystemPermissionEnvironmentId,
    string? SystemPermissionEnvironmentName,
    IReadOnlyList<ApiResourceScopeRead>? Scopes,
    IReadOnlyList<SecretRead>? Secrets,
    IReadOnlyList<JsonElement>? Roles)
{
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; init; }
}

public sealed record ApiResourceScopeRead(int Id, int ApiResourceId, string Scope, ApiScopeRead? ApiScope)
{
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; init; }
}

public sealed record ApiScopeRead(int Id, bool Enabled, string Name, string DisplayName, string? Description, bool Required)
{
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; init; }
}

public sealed record SystemPermissionCreate(string Name, string? Description);

public sealed record SystemPermissionEnvironmentCreate(string Environment, int SystemPermissionId);

public sealed record SystemPermissionRead(int Id, string Name, string? Description, IReadOnlyList<SystemPermissionEnvironmentRead>? Environments)
{
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; init; }
}

public sealed record SystemPermissionEnvironmentRead(int Id, string Environment, int SystemPermissionId, string? SystemPermissionName, int ClientCount, int ApiResourceCount)
{
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; init; }
}

public sealed record HistoryResponseDto(int EntityId, string? EntityName, IReadOnlyList<HistoryEntryDto> History)
{
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; init; }
}

public sealed record HistoryEntryDto(
    [property: JsonConverter(typeof(UtcDateTimeOffsetConverter))] DateTimeOffset Timestamp,
    [property: JsonConverter(typeof(HistoryEventTypeConverter))] string EventType,
    string EntityType,
    string? EntityIdentifier,
    string? ChangedBy,
    JsonElement? Changes)
{
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; init; }
}

public sealed record OperationStatus(bool IsCompleted, IReadOnlyList<string>? Errors, IReadOnlyList<string>? Warnings)
{
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; init; }
}

public sealed record RoleImportBody(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JsonElement? Metadata,
    IReadOnlyList<RoleImportRole> Roles,
    int ImportStrategy)
{
    public const int ImportAdd = 0;
    public const int ImportReplace = 1;
}

public sealed record RoleImportRole(string RoleName, IReadOnlyList<RoleImportMapping> Mappings);

public sealed record RoleImportMapping(
    string MappingType,
    string Value,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Description);

public sealed record IdsClientSearchRequest(string SearchTerm, int Page = 1, int PageSize = 10);

public sealed record SearchResult<T>(int TotalCount, [property: JsonPropertyName("page")] IReadOnlyList<T> Items, int PageNumber, int PageSize)
{
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; init; }
}

public sealed record ClientSearchItem(string ClientId, string ClientName)
{
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; init; }
}

public sealed record ApiRolesReportRequest(
    string ApiResourceName,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Role = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RoleMapType = null);

public sealed record ApiRolesAssignmentsDto(string ApiResourceName, Dictionary<string, List<JsonElement>> Assignments)
{
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; init; }
}

public sealed record ProblemDetailsDto(string? Type, string? Title, int? Status, string? Detail, string? Instance, Dictionary<string, JsonElement>? Errors)
{
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; init; }

    public bool HasErrorKey(string key) =>
        Errors is not null && Errors.Keys.Any(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase));
}

// The product serializes HistoryEventType without a string-enum converter, so ordinals are mapped to names.
public sealed class HistoryEventTypeConverter : JsonConverter<string>
{
    private static readonly string[] Names = [HistoryEventTypes.Created, HistoryEventTypes.Updated, HistoryEventTypes.Deleted];

    public override string Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
        {
            return reader.GetString() ?? string.Empty;
        }

        if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var ordinal))
        {
            return ordinal >= 0 && ordinal < Names.Length ? Names[ordinal] : ordinal.ToString(CultureInfo.InvariantCulture);
        }

        throw new JsonException("History eventType must be a string or an integer.");
    }

    public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options) => writer.WriteStringValue(value);
}

// Product DateTime values may carry no offset; they are read as UTC so age and expiry comparisons are runner-independent.
public sealed class UtcDateTimeOffsetConverter : JsonConverter<DateTimeOffset>
{
    public override DateTimeOffset Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        ProductTimestamps.Parse(ref reader);

    public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options) =>
        writer.WriteStringValue(ProductTimestamps.Format(value));
}

public sealed class NullableUtcDateTimeOffsetConverter : JsonConverter<DateTimeOffset?>
{
    public override bool HandleNull => true;

    public override DateTimeOffset? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType == JsonTokenType.Null ? null : ProductTimestamps.Parse(ref reader);

    public override void Write(Utf8JsonWriter writer, DateTimeOffset? value, JsonSerializerOptions options)
    {
        if (value is null)
        {
            writer.WriteNullValue();
            return;
        }

        writer.WriteStringValue(ProductTimestamps.Format(value.Value));
    }
}

internal static class ProductTimestamps
{
    public static DateTimeOffset Parse(ref Utf8JsonReader reader)
    {
        if (reader.TokenType == JsonTokenType.String
            && DateTimeOffset.TryParse(reader.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var value))
        {
            return value;
        }

        throw new JsonException("Expected an ISO-8601 timestamp string.");
    }

    public static string Format(DateTimeOffset value) => value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
}
