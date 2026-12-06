using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using SubTru.Api.Platform.Authentication;
using SubTru.Api.Platform.Http;
using SubTru.Domain.Subscriptions;
using SubTru.Infrastructure.Persistence.Postgres.Subscriptions;

namespace SubTru.Api.Features.Subscriptions;

public sealed record ImportSubscriptionRow(
    string? Provider = null, string? ProviderSubscriptionId = null, string? ExternalUserId = null,
    string? ProductId = null, string? Status = null, string? CurrentPeriodEnd = null,
    string? AccessEndsAt = null, bool CancelAtPeriodEnd = false,
    string? PriceId = null, string? ProviderStatus = null, int RowNumber = 0);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ImportSubscriptionsRequest(
    [property: JsonConverter(typeof(SubscriptionImportRowsConverter))]
    IReadOnlyList<ImportSubscriptionRow?>? Subscriptions, string? Environment = null);
public sealed record ImportSubscriptionsResponse(IReadOnlyList<SubscriptionImportRowResult> Rows);

public static partial class SubscriptionImportEndpoints
{
    public const int MaxImportRows = 10000;
    public const int MaxProviderSubscriptionIdBytes = 2048;
    public const int MaxExternalUserIdBytes = 512;
    public const int MaxProductIdBytes = 256;
    public const int MaxPriceIdBytes = 256;
    public const int MaxProviderStatusLength = 128;

    public static void MapSubscriptionImportEndpoints(this IEndpointRouteBuilder app)
        => app.MapPost("/v1/projects/{projectId}/subscriptions", ImportAsync)
            .Accepts<ImportSubscriptionsRequest>("application/json");

    private static async Task<IResult> ImportAsync(
        Guid projectId,
        HttpContext ctx,
        ISubscriptionImportRepository repository,
        SubscriptionImportLimiter importLimiter,
        CancellationToken ct)
    {
        var permissionError = ManagementAuthorization.RequireAdmin(ctx, "Subscription imports");
        if (permissionError is not null) return permissionError;
        if (!await repository.ProjectExistsAsync(projectId, ct)) return Results.NotFound();

        using var lease = importLimiter.AttemptAcquire(projectId);
        if (!lease.IsAcquired)
        {
            ctx.Response.Headers.RetryAfter = lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter)
                ? Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds)).ToString(CultureInfo.InvariantCulture)
                : "5";
            return Results.Json(
                new ApiErrorResponse("import_rate_limited", "Please wait before starting another import for this project."),
                statusCode: StatusCodes.Status429TooManyRequests);
        }

        if (!ctx.Request.HasJsonContentType())
        {
            return Results.Json(
                new ApiErrorResponse("invalid_content_type", "Please send the import as application/json."),
                statusCode: StatusCodes.Status415UnsupportedMediaType);
        }

        ImportSubscriptionsRequest? request;
        try
        {
            request = await SubscriptionImportRequestReader.ReadAsync(ctx.Request, ct);
        }
        catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return Results.Json(
                new ApiErrorResponse("import_request_too_large", "The import request exceeds 8 MiB. Please split it into smaller files and try again."),
                statusCode: StatusCodes.Status413PayloadTooLarge);
        }
        catch (SubscriptionImportRowLimitException)
        {
            return Results.BadRequest(new ApiErrorResponse("invalid_import_size",
                $"Send 1 to {MaxImportRows} subscriptions per request."));
        }
        catch (JsonException)
        {
            return Results.BadRequest(new ApiErrorResponse("invalid_request", "The import JSON is invalid. Please check the fields and their types."));
        }

        if (request is null)
        {
            return Results.BadRequest(new ApiErrorResponse("invalid_request", "Please send an import request containing subscriptions and an environment."));
        }
        if (string.IsNullOrWhiteSpace(request.Environment))
            return Results.BadRequest(new ApiErrorResponse("missing_environment", "Choose production or test for this import."));
        if (!RequestEnvironment.TryResolve(ctx, request.Environment, out var environment, out var error))
            return Results.BadRequest(error);
        if (request.Subscriptions is null || request.Subscriptions.Count == 0
            || request.Subscriptions.Count > MaxImportRows)
            return Results.BadRequest(new ApiErrorResponse("invalid_import_size",
                $"Send 1 to {MaxImportRows} subscriptions per request."));

        var rowNumbers = request.Subscriptions.Select((r, index) => r?.RowNumber > 0 ? r.RowNumber : index + 2).ToArray();
        if (rowNumbers.Distinct().Count() != rowNumbers.Length)
            return Results.BadRequest(new ApiErrorResponse("duplicate_row_number", "CSV row numbers must be unique."));
        var duplicates = request.Subscriptions.Where(r => r is not null)
            .GroupBy(r => (r!.Provider?.Trim().ToLowerInvariant(), r.ProviderSubscriptionId?.Trim()))
            .Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
        var invalid = new List<SubscriptionImportRowResult>();
        var valid = new List<SubscriptionImportItem>();
        for (var index = 0; index < request.Subscriptions.Count; index++)
        {
            var row = request.Subscriptions[index];
            var validation = ValidateRow(projectId, environment, row, out var subscription);
            if (row is not null && duplicates.Contains((row.Provider?.Trim().ToLowerInvariant(), row.ProviderSubscriptionId?.Trim())))
                validation = "duplicate_subscription_in_file";
            if (validation is not null) invalid.Add(new(rowNumbers[index], "invalid", validation));
            else valid.Add(new(rowNumbers[index], subscription!));
        }
        if (invalid.Count > 0)
            return Results.BadRequest(new
            {
                error = "invalid_subscriptions",
                message = "No subscriptions were imported. Please fix the invalid rows and try again.",
                rows = invalid.OrderBy(r => r.RowNumber).ToList()
            });
        var result = await repository.ProcessAsync(projectId, environment, valid, DateTimeOffset.UtcNow, ct);
        return Results.Ok(new ImportSubscriptionsResponse(result.Rows));
    }

    public static string? ValidateRow(Guid projectId, string environment, ImportSubscriptionRow? row,
        out NormalizedSubscription? subscription)
    {
        subscription = null;
        if (row is null) return "missing_subscription";
        var provider = row.Provider?.Trim().ToLowerInvariant();
        var status = row.Status?.Trim().ToLowerInvariant();
        if (provider is not ("stripe" or "apple" or "google")) return "invalid_provider";
        if (string.IsNullOrWhiteSpace(row.ProviderSubscriptionId)) return "missing_provider_subscription_id";
        if (string.IsNullOrWhiteSpace(row.ExternalUserId)) return "missing_external_user_id";
        if (string.IsNullOrWhiteSpace(row.ProductId)) return "missing_product_id";
        if (!FitsUtf8Limit(row.ProviderSubscriptionId, MaxProviderSubscriptionIdBytes)
            || !FitsUtf8Limit(row.ExternalUserId, MaxExternalUserIdBytes)
            || !FitsUtf8Limit(row.ProductId, MaxProductIdBytes)
            || !FitsUtf8Limit(row.PriceId, MaxPriceIdBytes)
            || row.ProviderStatus?.Length > MaxProviderStatusLength
            || row.ProviderStatus?.Contains('\0') == true)
        {
            return "invalid_field_length";
        }
        if (provider == "apple" && !AppleId().IsMatch(row.ProviderSubscriptionId.Trim())) return "invalid_apple_transaction_id";
        if (status is not ("active" or "trialing" or "canceled" or "billing_grace" or "billing_suspended" or "paused" or "expired"))
            return "invalid_subscription_status";
        if (!TryDate(row.CurrentPeriodEnd, out var period)) return "invalid_current_period_end";
        DateTimeOffset? access = null;
        if (!string.IsNullOrWhiteSpace(row.AccessEndsAt))
        {
            if (!TryDate(row.AccessEndsAt, out var parsed)) return "invalid_access_ends_at";
            access = parsed;
        }
        if (status is "active" or "trialing" or "canceled" && !access.HasValue) return "missing_access_ends_at";
        subscription = new(projectId, environment, row.ExternalUserId.Trim(), provider, row.ProviderSubscriptionId.Trim(),
            row.ProductId.Trim(), NullIfEmpty(row.PriceId), status, NullIfEmpty(row.ProviderStatus),
            period, access, row.CancelAtPeriodEnd);
        return null;
    }

    private static string? NullIfEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static bool FitsUtf8Limit(string? value, int maxBytes)
        => value is null || (!value.Contains('\0') && Encoding.UTF8.GetByteCount(value) <= maxBytes);

    private static bool TryDate(string? value, out DateTimeOffset date)
    {
        date = default;
        return value is not null && ZonedDate().IsMatch(value.Trim())
            && DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out date)
            && (date = date.ToUniversalTime()) != default;
    }

    [GeneratedRegex(@"^[0-9]+$")] private static partial Regex AppleId();
    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d+)?(?:Z|[+-]\d{2}:\d{2})$", RegexOptions.IgnoreCase)]
    private static partial Regex ZonedDate();
}
