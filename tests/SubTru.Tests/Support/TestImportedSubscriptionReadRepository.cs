using SubTru.Infrastructure.Persistence.Postgres.Subscriptions;

namespace SubTru.Tests;

internal sealed class TestImportedSubscriptionReadRepository : ISubscriptionReadRepository
{
    public Dictionary<string, ImportedSubscriptionUser> Users { get; } = new(StringComparer.Ordinal);
    public Task<ImportedSubscriptionUser?> GetImportedSubscriptionUser(Guid projectId, string environment, string provider,
        string providerSubscriptionId, CancellationToken ct)
        => Task.FromResult(Users.GetValueOrDefault(providerSubscriptionId));
    public Task<IReadOnlyList<SubscriptionReadModel>> GetByUserAsync(Guid projectId, string environment, string externalUserId, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<SubscriptionReadModel>>([]);
    public Task<string?> GetExternalUserIdByProviderSubscriptionIdAsync(Guid projectId, string environment, string provider,
        string providerSubscriptionId, CancellationToken ct) => Task.FromResult<string?>(null);
}
