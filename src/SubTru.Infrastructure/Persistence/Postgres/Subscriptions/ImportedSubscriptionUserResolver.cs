namespace SubTru.Infrastructure.Persistence.Postgres.Subscriptions;

public static class ImportedSubscriptionUserResolver
{
    public static async Task<ImportedSubscriptionUser?> ResolveAsync(
        ISubscriptionReadRepository repository,
        Guid projectId,
        string environment,
        string provider,
        CancellationToken ct,
        params string?[] subscriptionIdentifiers)
    {
        foreach (var subscriptionIdentifier in subscriptionIdentifiers.Distinct(StringComparer.Ordinal))
        {
            if (string.IsNullOrWhiteSpace(subscriptionIdentifier))
            {
                continue;
            }

            var importedUser = await repository.GetImportedSubscriptionUser(
                projectId,
                environment,
                provider,
                subscriptionIdentifier,
                ct);

            if (importedUser is not null)
            {
                return importedUser;
            }
        }

        return null;
    }
}
