using SubTru.Domain.Subscriptions;

namespace SubTru.Infrastructure.Persistence.Postgres.Subscriptions;

public sealed record SubscriptionImportItem(
    int RowNumber,
    NormalizedSubscription Subscription);

public sealed record SubscriptionImportRowResult(
    int RowNumber,
    string Outcome,
    string? ErrorCode = null,
    string? WarningCode = null);

public sealed record SubscriptionImportBatchResult(IReadOnlyList<SubscriptionImportRowResult> Rows);

public interface ISubscriptionImportRepository
{
    Task<bool> ProjectExistsAsync(
        Guid projectId,
        CancellationToken ct);

    Task<SubscriptionImportBatchResult> ProcessAsync(
        Guid projectId,
        string environment,
        IReadOnlyList<SubscriptionImportItem> items,
        DateTimeOffset now,
        CancellationToken ct);
}
