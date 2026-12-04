namespace SubTru.Infrastructure.Persistence.Postgres.Subscriptions;

public interface ISubscriptionReadRepository
{
    Task<ImportedSubscriptionUser?> GetImportedSubscriptionUser(
        Guid projectId,
        string environment,
        string provider,
        string providerSubscriptionId,
        CancellationToken ct
    );

    Task<IReadOnlyList<SubscriptionReadModel>> GetByUserAsync(
        Guid projectId,
        string environment,
        string externalUserId,
        CancellationToken ct
    );

    Task<string?> GetExternalUserIdByProviderSubscriptionIdAsync(
        Guid projectId,
        string environment,
        string provider,
        string providerSubscriptionId,
        CancellationToken ct
    );
}

public sealed record ImportedSubscriptionUser(string ExternalUserId, DateTimeOffset ImportedAt);
