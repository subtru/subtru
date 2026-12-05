using System.Globalization;
using System.Text.RegularExpressions;
using System.Text.Json.Serialization;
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
    IReadOnlyList<ImportSubscriptionRow?>? Subscriptions, string? Environment = null);
public sealed record ImportSubscriptionsResponse(IReadOnlyList<SubscriptionImportRowResult> Rows);

public static partial class SubscriptionImportEndpoints
{
    public const int MaxImportRows = 10000;

    public static void MapSubscriptionImportEndpoints(this IEndpointRouteBuilder app)
        => app.MapPost("/v1/projects/{projectId}/subscriptions", ImportAsync);

    private static async Task<IResult> ImportAsync(
        Guid projectId, ImportSubscriptionsRequest request, HttpContext ctx,
        ISubscriptionImportRepository repository, CancellationToken ct)
    {
        var permissionError = ManagementAuthorization.RequireAdmin(ctx, "Subscription imports");
        if (permissionError is not null) return permissionError;
        if (string.IsNullOrWhiteSpace(request.Environment))
            return Results.BadRequest(new ApiErrorResponse("missing_environment", "Choose production or test for this import."));
        if (!RequestEnvironment.TryResolve(ctx, request.Environment, out var environment, out var error))
            return Results.BadRequest(error);
        if (request.Subscriptions is null || request.Subscriptions.Count == 0
            || request.Subscriptions.Count > MaxImportRows)
            return Results.BadRequest(new ApiErrorResponse("invalid_import_size",
                $"Send 1 to {MaxImportRows} subscriptions per request."));
        if (!await repository.ProjectExistsAsync(projectId, ct)) return Results.NotFound();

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
        if (new[] { row.ProviderSubscriptionId, row.ExternalUserId, row.ProductId, row.PriceId, row.ProviderStatus }
            .Any(value => value?.Length > 4096 || value?.Contains('\0') == true)) return "invalid_field_length";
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
