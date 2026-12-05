using Npgsql;
using NpgsqlTypes;
using SubTru.Domain.Subscriptions;

namespace SubTru.Infrastructure.Persistence.Postgres.Subscriptions;

public sealed class PostgresSubscriptionImportRepository : ISubscriptionImportRepository
{
    private readonly NpgsqlConnectionFactory _factory;

    public PostgresSubscriptionImportRepository(NpgsqlConnectionFactory factory)
    {
        _factory = factory;
    }

    public async Task<bool> ProjectExistsAsync(
        Guid projectId,
        CancellationToken ct)
    {
        const string sql = """
            select exists (
                select 1
                from projects
                where id = @project_id
            )
        """;

        await using var conn = _factory.Create();
        await conn.OpenAsync(ct);

        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("project_id", projectId);

        return (bool)(await cmd.ExecuteScalarAsync(ct))!;
    }

    public async Task<SubscriptionImportBatchResult> ProcessAsync(
        Guid projectId,
        string environment,
        IReadOnlyList<SubscriptionImportItem> items,
        DateTimeOffset now,
        CancellationToken ct)
    {
        const string sql = """
            insert into subscriptions (
                project_id,
                environment,
                provider,
                provider_subscription_id,
                external_user_id,
                product_id,
                price_id,
                status,
                provider_status,
                current_period_end,
                access_ends_at,
                cancel_at_period_end,
                imported_at
            )
            select
                @project_id,
                @environment,
                input.provider,
                input.provider_subscription_id,
                input.external_user_id,
                input.product_id,
                input.price_id,
                input.status,
                input.provider_status,
                input.current_period_end,
                input.access_ends_at,
                input.cancel_at_period_end,
                @imported_at
            from unnest(
                @providers,
                @provider_subscription_ids,
                @external_user_ids,
                @product_ids,
                @price_ids,
                @statuses,
                @provider_statuses,
                @current_period_ends,
                @access_end_times,
                @cancel_at_period_end_flags
            ) with ordinality as input(
                provider,
                provider_subscription_id,
                external_user_id,
                product_id,
                price_id,
                status,
                provider_status,
                current_period_end,
                access_ends_at,
                cancel_at_period_end,
                position
            )
            order by input.position
            on conflict (project_id, provider, environment, provider_subscription_id)
            do update set
                product_id = excluded.product_id,
                price_id = excluded.price_id,
                status = excluded.status,
                provider_status = excluded.provider_status,
                current_period_end = excluded.current_period_end,
                access_ends_at = excluded.access_ends_at,
                cancel_at_period_end = excluded.cancel_at_period_end
            where subscriptions.imported_at is not null
              and subscriptions.provider_event_created_at is null
              and subscriptions.external_user_id = excluded.external_user_id
            returning
                provider,
                provider_subscription_id,
                (xmax = 0);
        """;

        if (items.Count == 0)
        {
            return new SubscriptionImportBatchResult(Rows: []);
        }

        await using var conn = _factory.Create();
        await conn.OpenAsync(ct);

        await using var transaction = await conn.BeginTransactionAsync(ct);

        var warnings = await FindUnboundAsync(
            conn,
            transaction,
            projectId,
            environment,
            items,
            ct);
        var results = new List<SubscriptionImportRowResult>();

        foreach (var chunk in items
                     .OrderBy(item => item.Subscription.Provider, StringComparer.Ordinal)
                     .ThenBy(item => item.Subscription.ProviderSubscriptionId, StringComparer.Ordinal)
                     .Chunk(500))
        {
            var written = new Dictionary<(string, string), bool>();

            await using (var cmd = new NpgsqlCommand(sql, conn, transaction))
            {
                cmd.Parameters.AddWithValue("project_id", projectId);
                cmd.Parameters.AddWithValue("environment", environment);
                AddImportBatchParameters(cmd, chunk, now);

                await using var reader = await cmd.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    written.Add(
                        (reader.GetString(0), reader.GetString(1)),
                        reader.GetBoolean(2));
                }
            }

            var unchanged = chunk
                .Where(item => !written.ContainsKey(Key(item.Subscription)))
                .ToArray();

            var subscriptionUsers = unchanged.Length == 0
                ? new Dictionary<(string, string), string>()
                : await FindSubscriptionUsersAsync(
                    conn,
                    transaction,
                    projectId,
                    environment,
                    unchanged,
                    ct);

            foreach (var item in chunk)
            {
                var key = Key(item.Subscription);
                string outcome;

                if (written.TryGetValue(key, out var created))
                {
                    outcome = created ? "created" : "updated";
                }
                else
                {
                    outcome = subscriptionUsers.GetValueOrDefault(key) == item.Subscription.ExternalUserId
                        ? "skipped"
                        : "conflict";
                }

                results.Add(new SubscriptionImportRowResult(
                    RowNumber: item.RowNumber,
                    Outcome: outcome,
                    ErrorCode: outcome == "conflict" ? "subscription_user_conflict" : null,
                    WarningCode: outcome is "created" or "updated" && warnings.Contains(Key(item.Subscription))
                        ? "earlier_unbound_event"
                        : null));
            }
        }

        await transaction.CommitAsync(ct);

        return new SubscriptionImportBatchResult(
            Rows: results.OrderBy(row => row.RowNumber).ToList());
    }

    private static (string, string) Key(NormalizedSubscription subscription)
        => (subscription.Provider, subscription.ProviderSubscriptionId);

    private static void AddImportBatchParameters(
        NpgsqlCommand cmd,
        IReadOnlyList<SubscriptionImportItem> items,
        DateTimeOffset now)
    {
        cmd.Parameters.AddWithValue(
            "providers",
            items.Select(item => item.Subscription.Provider).ToArray());
        cmd.Parameters.AddWithValue(
            "provider_subscription_ids",
            items.Select(item => item.Subscription.ProviderSubscriptionId).ToArray());
        cmd.Parameters.AddWithValue(
            "external_user_ids",
            items.Select(item => item.Subscription.ExternalUserId).ToArray());

        cmd.Parameters.Add("product_ids", NpgsqlDbType.Array | NpgsqlDbType.Text).Value =
            items.Select(item => item.Subscription.ProductId).ToArray();
        cmd.Parameters.Add("price_ids", NpgsqlDbType.Array | NpgsqlDbType.Text).Value =
            items.Select(item => item.Subscription.PriceId).ToArray();

        cmd.Parameters.AddWithValue(
            "statuses",
            items.Select(item => item.Subscription.Status).ToArray());
        cmd.Parameters.Add("provider_statuses", NpgsqlDbType.Array | NpgsqlDbType.Text).Value =
            items.Select(item => item.Subscription.ProviderStatus).ToArray();
        cmd.Parameters.Add("current_period_ends", NpgsqlDbType.Array | NpgsqlDbType.TimestampTz).Value =
            items.Select(item => item.Subscription.CurrentPeriodEnd).ToArray();
        cmd.Parameters.Add("access_end_times", NpgsqlDbType.Array | NpgsqlDbType.TimestampTz).Value =
            items.Select(item => item.Subscription.AccessEndsAt).ToArray();
        cmd.Parameters.AddWithValue(
            "cancel_at_period_end_flags",
            items.Select(item => item.Subscription.CancelAtPeriodEnd).ToArray());
        cmd.Parameters.AddWithValue("imported_at", now);
    }

    private static async Task<Dictionary<(string, string), string>> FindSubscriptionUsersAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction transaction,
        Guid projectId,
        string environment,
        IReadOnlyList<SubscriptionImportItem> items,
        CancellationToken ct)
    {
        const string sql = """
            select
                provider,
                provider_subscription_id,
                external_user_id
            from subscriptions
            where project_id = @project_id
              and environment = @environment
              and provider = any(@providers)
              and provider_subscription_id = any(@provider_subscription_ids)
        """;

        await using var cmd = new NpgsqlCommand(sql, conn, transaction);
        AddImportLookupParameters(cmd, projectId, environment, items);

        var result = new Dictionary<(string, string), string>();

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            result.Add(
                (reader.GetString(0), reader.GetString(1)),
                reader.GetString(2));
        }

        return result;
    }

    private static async Task<HashSet<(string, string)>> FindUnboundAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction transaction,
        Guid projectId,
        string environment,
        IReadOnlyList<SubscriptionImportItem> items,
        CancellationToken ct)
    {
        const string sql = """
            select distinct
                provider,
                provider_subscription_id
            from webhook_events
            where project_id = @project_id
              and environment = @environment
              and provider = any(@providers)
              and provider_subscription_id = any(@provider_subscription_ids)
              and status = 'failed'
              and error_code in (
                  'missing_or_invalid_subtru_external_user_id',
                  'missing_or_invalid_app_account_token',
                  'google_unbound_purchase'
              )
        """;

        await using var cmd = new NpgsqlCommand(sql, conn, transaction);
        AddImportLookupParameters(cmd, projectId, environment, items);

        var result = new HashSet<(string, string)>();

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            result.Add((reader.GetString(0), reader.GetString(1)));
        }

        return result;
    }

    private static void AddImportLookupParameters(
        NpgsqlCommand cmd,
        Guid projectId,
        string environment,
        IReadOnlyList<SubscriptionImportItem> items)
    {
        cmd.Parameters.AddWithValue("project_id", projectId);
        cmd.Parameters.AddWithValue("environment", environment);
        cmd.Parameters.AddWithValue(
            "providers",
            items.Select(item => item.Subscription.Provider).Distinct().ToArray());
        cmd.Parameters.AddWithValue(
            "provider_subscription_ids",
            items.Select(item => item.Subscription.ProviderSubscriptionId).Distinct().ToArray());
    }
}
