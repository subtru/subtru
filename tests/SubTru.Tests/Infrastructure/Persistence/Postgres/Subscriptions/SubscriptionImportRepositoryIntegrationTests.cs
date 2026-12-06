using Npgsql;
using SubTru.Api.Features.Subscriptions;
using SubTru.Domain.Subscriptions;
using SubTru.Infrastructure.Persistence.Postgres;
using SubTru.Infrastructure.Persistence.Postgres.Subscriptions;
using SubTru.Infrastructure.Persistence.Postgres.WebhookEvents;

namespace SubTru.Tests.Infrastructure.Persistence.Postgres.Subscriptions;

public sealed class SubscriptionImportRepositoryIntegrationTests
{
    private static NormalizedSubscription Sub(Guid project, string provider = "stripe", string id = "subscription")
        => new(project, "production", "app-user", provider, id, "pro", null, "active", null,
            DateTimeOffset.UtcNow.AddDays(30), DateTimeOffset.UtcNow.AddDays(30), false);

    [Trait("Category", "Integration"), RequiresPostgresFact]
    public Task MaximumImportFieldSizesFitDatabaseIndexesAndPreserveUtf8Values()
        => WithProject(async (factory, conn, project, ct) =>
        {
            // Use a poorly compressible identifier to exercise the actual unique-index entry size.
            var identifier = string.Concat(Enumerable.Range(0, 64).Select(_ => Guid.NewGuid().ToString("N")));
            var userId = new string('界', 170);
            var row = new ImportSubscriptionRow(
                Provider: "stripe",
                ProviderSubscriptionId: identifier,
                ExternalUserId: userId,
                ProductId: new string('界', 85),
                Status: "active",
                CurrentPeriodEnd: "2030-01-01T00:00:00Z",
                AccessEndsAt: "2030-01-01T00:00:00Z",
                PriceId: new string('界', 85),
                ProviderStatus: new string('a', 128));
            Assert.Null(SubscriptionImportEndpoints.ValidateRow(project, "production", row, out var normalized));
            var subscription = Assert.IsType<NormalizedSubscription>(normalized);

            var result = await new PostgresSubscriptionImportRepository(factory).ProcessAsync(
                project,
                "production",
                [new SubscriptionImportItem(2, subscription)],
                DateTimeOffset.UtcNow,
                ct);

            Assert.Equal("created", Assert.Single(result.Rows).Outcome);
            var stored = Assert.Single(await new PostgresSubscriptionReadRepository(factory)
                .GetByUserAsync(project, "production", userId, ct));
            Assert.Equal(identifier, stored.ProviderSubscriptionId);
            Assert.Equal(row.ProductId, stored.ProductId);
            Assert.Equal(row.PriceId, stored.PriceId);
            Assert.Equal(row.ProviderStatus, stored.ProviderStatus);
        });

    [Trait("Category", "Integration"), RequiresPostgresFact]
    public Task MixedProvidersKeepTheirOwnIdentifiersAndOptionalValues()
        => WithProject(async (factory, conn, project, ct) =>
        {
            var stripe = Sub(project, "stripe", "123") with { ProductId = "stripe-product", PriceId = "stripe-price", Status = "paused", AccessEndsAt = null };
            var google = Sub(project, "google", "123") with { ProductId = "google-product", ProviderStatus = "SUBSCRIPTION_STATE_ACTIVE", CancelAtPeriodEnd = true };
            var apple = Sub(project, "apple", "123") with { ProductId = "apple-product" };
            var result = await new PostgresSubscriptionImportRepository(factory).ProcessAsync(project, "production",
                [new(2, stripe), new(3, google), new(4, apple)], DateTimeOffset.UtcNow, ct);
            Assert.All(result.Rows, row => Assert.Equal("created", row.Outcome));
            var stored = (await new PostgresSubscriptionReadRepository(factory).GetByUserAsync(project, "production", "app-user", ct))
                .ToDictionary(s => s.Provider);
            Assert.Equal(3, stored.Count);
            Assert.Equal("stripe-product", stored["stripe"].ProductId);
            Assert.Equal("stripe-price", stored["stripe"].PriceId);
            Assert.Null(stored["stripe"].AccessEndsAt);
            Assert.Equal("google-product", stored["google"].ProductId);
            Assert.Equal("SUBSCRIPTION_STATE_ACTIVE", stored["google"].ProviderStatus);
            Assert.True(stored["google"].CancelAtPeriodEnd);
            Assert.Equal("apple-product", stored["apple"].ProductId);
            Assert.Null(stored["apple"].PriceId);
            Assert.Null(stored["apple"].ProviderStatus);
        });

    [Trait("Category", "Integration"), RequiresPostgresFact]
    public Task Imports10000RowsAndPreservesMixedOutcomesAcrossInternalBatches()
        => WithProject(async (factory, conn, project, ct) =>
        {
            var repository = new PostgresSubscriptionImportRepository(factory);
            var importedAt = DateTimeOffset.UtcNow;
            var items = Enumerable.Range(0, 10000)
                .Select(i => new SubscriptionImportItem(i + 2, Sub(project, id: $"sub_{i:D5}"))).ToList();
            var created = await repository.ProcessAsync(project, "production", items.AsEnumerable().Reverse().ToList(), importedAt, ct);
            Assert.Equal(10000, created.Rows.Count);
            Assert.Equal(Enumerable.Range(2, 10000), created.Rows.Select(r => r.RowNumber));
            Assert.All(created.Rows, row => Assert.Equal("created", row.Outcome));
            await using (var update = new NpgsqlCommand("""
                update subscriptions set provider_event_created_at = now()
                where project_id = @project and provider_subscription_id in ('sub_00499', 'sub_00500')
                """, conn))
            {
                update.Parameters.AddWithValue("project", project);
                await update.ExecuteNonQueryAsync(ct);
            }
            var corrections = items.Select((item, i) => item with
            {
                Subscription = item.Subscription with
                {
                    Status = "paused",
                    ExternalUserId = i is 17 or 501 or 9999 ? "other-user" : "app-user"
                }
            }).ToList();
            var results = (await repository.ProcessAsync(project, "production", corrections, importedAt.AddHours(1), ct)).Rows;
            Assert.Equal(10000, results.Count);
            for (var i = 0; i < results.Count; i++)
                Assert.Equal(i is 17 or 501 or 9999 ? "conflict" : i is 499 or 500 ? "skipped" : "updated", results[i].Outcome);
            Assert.All(results.Where(r => r.Outcome == "conflict"), row => Assert.Equal("subscription_user_conflict", row.ErrorCode));
            var stored = await new PostgresSubscriptionReadRepository(factory).GetByUserAsync(project, "production", "app-user", ct);
            Assert.Equal(10000, stored.Count);
            Assert.Equal(9995, stored.Count(s => s.Status == "paused"));
        });

    [Trait("Category", "Integration"), RequiresPostgresFact]
    public Task DatabaseFailureInALaterBatchRollsBackTheEntireFile()
        => WithProject(async (factory, conn, project, ct) =>
        {
            var items = Enumerable.Range(0, 500)
                .Select(i => new SubscriptionImportItem(i + 2, Sub(project, id: $"sub_{i:D5}"))).ToList();
            items.Add(new(502, Sub(project, id: "zz_failure") with { ProductId = null }));
            var error = await Assert.ThrowsAsync<PostgresException>(() =>
                new PostgresSubscriptionImportRepository(factory).ProcessAsync(project, "production", items, DateTimeOffset.UtcNow, ct));
            Assert.Equal(PostgresErrorCodes.NotNullViolation, error.SqlState);
            Assert.Empty(await new PostgresSubscriptionReadRepository(factory).GetByUserAsync(project, "production", "app-user", ct));
        });

    [Trait("Category", "Integration"), RequiresPostgresFact]
    public Task ImportsImmediatelyAndCorrectionsStopAfterAProviderUpdate()
        => WithProject(async (factory, conn, project, ct) =>
        {
            var repository = new PostgresSubscriptionImportRepository(factory);
            var writer = new PostgresSubscriptionWriteRepository(factory);
            var reader = new PostgresSubscriptionReadRepository(factory);
            foreach (var provider in new[] { "stripe", "apple", "google" })
            {
                var sub = Sub(project, provider, "2000000123456789");
                var item = new SubscriptionImportItem(2, sub);
                var imported = await repository.ProcessAsync(project, "production", [item], DateTimeOffset.UtcNow, ct);
                Assert.Equal("created", Assert.Single(imported.Rows).Outcome);
                var original = Assert.IsType<ImportedSubscriptionUser>(
                    await reader.GetImportedSubscriptionUser(project, "production", provider, sub.ProviderSubscriptionId, ct));
                var corrected = item with { Subscription = sub with { AccessEndsAt = sub.AccessEndsAt!.Value.AddDays(2) } };
                Assert.Equal("updated", Assert.Single((await repository.ProcessAsync(project, "production", [corrected], DateTimeOffset.UtcNow, ct)).Rows).Outcome);
                Assert.Equal(original, await reader.GetImportedSubscriptionUser(project, "production", provider, sub.ProviderSubscriptionId, ct));
                var providerCreatedAt = DateTimeOffset.UtcNow;
                Assert.Equal(SubscriptionWriteOutcome.Applied, await writer.UpsertWithEventAsync(
                    sub with { ExternalUserId = "provider-user", ProviderEventCreatedAt = providerCreatedAt }, "renewal-" + provider, ct));
                Assert.Equal("conflict", Assert.Single((await repository.ProcessAsync(project, "production", [corrected], DateTimeOffset.UtcNow, ct)).Rows).Outcome);
                var sameUserCorrection = corrected with { Subscription = corrected.Subscription with { ExternalUserId = "provider-user" } };
                Assert.Equal("skipped", Assert.Single((await repository.ProcessAsync(project, "production", [sameUserCorrection], DateTimeOffset.UtcNow, ct)).Rows).Outcome);
                Assert.Equal(SubscriptionWriteOutcome.Stale, await writer.UpsertWithEventAsync(
                    sub with { ExternalUserId = "stale-user", ProviderEventCreatedAt = providerCreatedAt.AddSeconds(-1) }, "stale-" + provider, ct));
                Assert.Equal(original with { ExternalUserId = "provider-user" },
                    await reader.GetImportedSubscriptionUser(project, "production", provider, sub.ProviderSubscriptionId, ct));
            }
        });

    [Trait("Category", "Integration"), RequiresPostgresFact]
    public Task UserConflictsAndEnvironmentsAreIsolated()
        => WithProject(async (factory, conn, project, ct) =>
        {
            var repository = new PostgresSubscriptionImportRepository(factory);
            var sub = Sub(project);
            await repository.ProcessAsync(project, "production", [new(2, sub)], DateTimeOffset.UtcNow, ct);
            var differentUser = new SubscriptionImportItem(2, sub with { ExternalUserId = "other-user" });
            Assert.Equal("conflict", Assert.Single((await repository.ProcessAsync(project, "production", [differentUser], DateTimeOffset.UtcNow, ct)).Rows).Outcome);
            Assert.Equal("created", Assert.Single((await repository.ProcessAsync(project, "test", [differentUser with { Subscription = differentUser.Subscription with { Environment = "test" } }], DateTimeOffset.UtcNow, ct)).Rows).Outcome);
            var reader = new PostgresSubscriptionReadRepository(factory);
            Assert.Equal("app-user", (await reader.GetImportedSubscriptionUser(project, "production", "stripe", "subscription", ct))!.ExternalUserId);
            Assert.Equal("other-user", (await reader.GetImportedSubscriptionUser(project, "test", "stripe", "subscription", ct))!.ExternalUserId);
        });

    [Trait("Category", "Integration"), RequiresPostgresFact]
    public Task GoogleReplacementInheritsProvenanceAndKeepsItOnSubsequentUpdates()
        => WithProject(async (factory, conn, project, ct) =>
        {
            var repository = new PostgresSubscriptionImportRepository(factory);
            var writer = new PostgresSubscriptionWriteRepository(factory);
            var reader = new PostgresSubscriptionReadRepository(factory);
            var sub = Sub(project, "google", "old-token");
            await repository.ProcessAsync(project, "production", [new(2, sub)], DateTimeOffset.UtcNow, ct);
            var original = Assert.IsType<ImportedSubscriptionUser>(
                await reader.GetImportedSubscriptionUser(project, "production", "google", "old-token", ct));
            var replacement = sub with { ProviderSubscriptionId = "new-token", ExternalUserId = "legacy-account", ProviderEventCreatedAt = DateTimeOffset.UtcNow };
            await writer.UpsertGoogleWithEventAsync(replacement, "upgrade", "old-token", ct);
            Assert.Equal(original with { ExternalUserId = "legacy-account" },
                await reader.GetImportedSubscriptionUser(project, "production", "google", "new-token", ct));
            await writer.UpsertGoogleWithEventAsync(replacement with
            {
                ExternalUserId = "updated-provider-user",
                ProviderEventCreatedAt = DateTimeOffset.UtcNow.AddSeconds(1)
            }, "renewal", null, ct);
            Assert.Equal(original with { ExternalUserId = "updated-provider-user" },
                await reader.GetImportedSubscriptionUser(project, "production", "google", "new-token", ct));
        });

    [Trait("Category", "Integration"), RequiresPostgresFact]
    public Task EarlierFailedEventAdvisoryOnlyAppliesToImportedOrCorrectedRows()
        => WithProject(async (factory, conn, project, ct) =>
        {
            var events = new PostgresWebhookEventLogRepository(factory);
            var now = DateTimeOffset.UtcNow;
            var log = new WebhookEventLogWriteModel(project, "stripe", "production", "unbound", "customer.subscription.updated",
                null, "failed", "missing_or_invalid_subtru_external_user_id", null, now, now, now, null, "subscription");
            await events.UpsertAsync(log, ct);
            var repository = new PostgresSubscriptionImportRepository(factory);
            var sub = Sub(project);
            var imported = await repository.ProcessAsync(project, "production", [new(2, sub)], now, ct);
            Assert.Equal("earlier_unbound_event", Assert.Single(imported.Rows).WarningCode);
            await new PostgresSubscriptionWriteRepository(factory).UpsertWithEventAsync(
                sub with { ProviderEventCreatedAt = now }, "resolved", ct);
            var resolved = await repository.ProcessAsync(project, "production", [new(2, sub)], now, ct);
            Assert.Equal("skipped", Assert.Single(resolved.Rows).Outcome);
            Assert.Null(Assert.Single(resolved.Rows).WarningCode);
        });

    [Trait("Category", "Integration"), RequiresPostgresFact]
    public Task ConcurrentProviderWriteStopsAnImportCorrectionWaitingOnTheRow()
        => WithProject(async (factory, conn, project, ct) =>
        {
            var repository = new PostgresSubscriptionImportRepository(factory);
            var sub = Sub(project);
            await repository.ProcessAsync(project, "production", [new(2, sub)], DateTimeOffset.UtcNow, ct);
            await using var transaction = await conn.BeginTransactionAsync(ct);
            await using (var update = new NpgsqlCommand("update subscriptions set status = 'paused', provider_event_created_at = now() where project_id = @project", conn, transaction))
            {
                update.Parameters.AddWithValue("project", project);
                await update.ExecuteNonQueryAsync(ct);
            }
            var name = "import-race-" + Guid.NewGuid().ToString("N");
            var connection = new NpgsqlConnectionStringBuilder(conn.ConnectionString) { ApplicationName = name };
            var racing = new PostgresSubscriptionImportRepository(new NpgsqlConnectionFactory(connection.ConnectionString));
            var pending = racing.ProcessAsync(project, "production", [new(2, sub)], DateTimeOffset.UtcNow, ct);
            await using (var observer = factory.Create())
            {
                await observer.OpenAsync(ct);
                var waiting = false;
                for (var attempt = 0; attempt < 100 && !waiting; attempt++)
                {
                    await using var query = new NpgsqlCommand("select exists(select 1 from pg_stat_activity where application_name = @name and wait_event_type = 'Lock')", observer);
                    query.Parameters.AddWithValue("name", name);
                    waiting = (bool)(await query.ExecuteScalarAsync(ct))!;
                    if (!waiting) await Task.Delay(20, ct);
                }
                Assert.True(waiting, "The import must wait on the provider's row lock.");
            }
            await transaction.CommitAsync(ct);
            Assert.Equal("skipped", Assert.Single((await pending).Rows).Outcome);
            var rows = await new PostgresSubscriptionReadRepository(factory).GetByUserAsync(project, "production", "app-user", ct);
            Assert.Equal("paused", Assert.Single(rows).Status);
        });

    [Trait("Category", "Integration"), RequiresPostgresFact]
    public Task ProviderUserOverridesAnImportThatCommitsWhileTheUpsertIsWaiting()
        => WithProject(async (factory, conn, project, ct) =>
        {
            const string insertSql = """
                insert into subscriptions (
                    project_id,
                    environment,
                    provider,
                    provider_subscription_id,
                    external_user_id,
                    product_id,
                    status,
                    current_period_end,
                    access_ends_at,
                    imported_at
                )
                values (
                    @project_id,
                    'production',
                    @provider,
                    'racing-subscription',
                    'imported-user',
                    'pro',
                    'active',
                    now() + interval '30 days',
                    now() + interval '30 days',
                    now()
                )
                """;
            const string waitingSql = """
                select exists (
                    select 1
                    from pg_stat_activity
                    where application_name = @application_name
                      and wait_event_type = 'Lock'
                )
                """;

            foreach (var provider in new[] { "stripe", "apple", "google" })
            {
                await using var transaction = await conn.BeginTransactionAsync(ct);
                await using (var insert = new NpgsqlCommand(insertSql, conn, transaction))
                {
                    insert.Parameters.AddWithValue("project_id", project);
                    insert.Parameters.AddWithValue("provider", provider);
                    await insert.ExecuteNonQueryAsync(ct);
                }

                var applicationName = "provider-race-" + Guid.NewGuid().ToString("N");
                var connection = new NpgsqlConnectionStringBuilder(conn.ConnectionString)
                {
                    ApplicationName = applicationName
                };
                var writer = new PostgresSubscriptionWriteRepository(
                    new NpgsqlConnectionFactory(connection.ConnectionString));
                var sub = Sub(project, provider, "racing-subscription") with
                {
                    ExternalUserId = "provider-user",
                    ProviderEventCreatedAt = DateTimeOffset.UtcNow
                };
                var pending = provider == "google"
                    ? writer.UpsertGoogleWithEventAsync(sub, "provider-event", null, ct)
                    : writer.UpsertWithEventAsync(sub, "provider-event", ct);

                await using (var observer = factory.Create())
                {
                    await observer.OpenAsync(ct);
                    var waiting = false;
                    for (var attempt = 0; attempt < 100 && !waiting; attempt++)
                    {
                        await using var query = new NpgsqlCommand(waitingSql, observer);
                        query.Parameters.AddWithValue("application_name", applicationName);
                        waiting = await query.ExecuteScalarAsync(ct) is true;
                        if (!waiting)
                        {
                            await Task.Delay(20, ct);
                        }
                    }
                    Assert.True(waiting, "The provider event must wait for the import to commit.");
                }

                await transaction.CommitAsync(ct);
                Assert.Equal(SubscriptionWriteOutcome.Applied, await pending);
                var reader = new PostgresSubscriptionReadRepository(factory);
                var importedUser = Assert.IsType<ImportedSubscriptionUser>(
                    await reader.GetImportedSubscriptionUser(project, "production", provider, sub.ProviderSubscriptionId, ct));
                Assert.Equal("provider-user", importedUser.ExternalUserId);
                Assert.Empty(await reader.GetByUserAsync(project, "production", "imported-user", ct));
            }
        });

    [Trait("Category", "Integration"), RequiresPostgresFact]
    public Task ManualGoogleBindingRollsBackWhenTheCurrentOrLinkedImportedUserDiffers()
        => WithProject(async (factory, conn, project, ct) =>
        {
            var imports = new PostgresSubscriptionImportRepository(factory);
            var writer = new PostgresSubscriptionWriteRepository(factory);
            var reader = new PostgresSubscriptionReadRepository(factory);
            var imported = Sub(project, "google", "imported-token");
            await imports.ProcessAsync(project, "production", [new(2, imported)], DateTimeOffset.UtcNow, ct);
            var requested = imported with { ExternalUserId = "requested-user", Status = "paused" };
            Assert.Equal(SubscriptionWriteOutcome.UserConflict, await writer.UpsertGoogleManualAsync(requested, null, ct));
            var original = Assert.Single(await reader.GetByUserAsync(project, "production", "app-user", ct));
            Assert.Equal("active", original.Status);
            Assert.Equal(SubscriptionWriteOutcome.UserConflict,
                await writer.UpsertGoogleManualAsync(requested with { ProviderSubscriptionId = "replacement-token" }, "imported-token", ct));
            Assert.Empty(await reader.GetByUserAsync(project, "production", "requested-user", ct));
            Assert.Single(await reader.GetByUserAsync(project, "production", "app-user", ct));
            var other = imported with { ProviderSubscriptionId = "other-user-token", ExternalUserId = "different-user" };
            await imports.ProcessAsync(project, "production", [new(2, other)], DateTimeOffset.UtcNow, ct);
            Assert.Equal(SubscriptionWriteOutcome.UserConflict,
                await writer.UpsertGoogleManualAsync(imported, "other-user-token", ct));
            Assert.Equal("active", Assert.Single(await reader.GetByUserAsync(project, "production", "different-user", ct)).Status);
            var editable = await imports.ProcessAsync(project, "production", [new(2, imported)], DateTimeOffset.UtcNow, ct);
            Assert.Equal("updated", Assert.Single(editable.Rows).Outcome);
            Assert.Equal(SubscriptionWriteOutcome.Applied,
                await writer.UpsertGoogleManualAsync(imported with { ProviderSubscriptionId = "replacement-token" }, "imported-token", ct));
            Assert.NotNull(await reader.GetImportedSubscriptionUser(project, "production", "google", "replacement-token", ct));
        });

    [Trait("Category", "Integration"), RequiresPostgresFact]
    public Task ManualGoogleBindingDetectsAnImportThatCommitsWhileTheUpsertIsWaiting()
        => WithProject(async (factory, conn, project, ct) =>
        {
            await using var transaction = await conn.BeginTransactionAsync(ct);
            await using (var insert = new NpgsqlCommand("""
                insert into subscriptions (project_id, environment, provider, provider_subscription_id,
                    external_user_id, product_id, status, current_period_end, access_ends_at, imported_at)
                values (@project, 'production', 'google', 'racing-token', 'imported-user', 'pro',
                    'active', now() + interval '30 days', now() + interval '30 days', now())
                """, conn, transaction))
            {
                insert.Parameters.AddWithValue("project", project);
                await insert.ExecuteNonQueryAsync(ct);
            }
            var name = "binding-race-" + Guid.NewGuid().ToString("N");
            var connection = new NpgsqlConnectionStringBuilder(conn.ConnectionString) { ApplicationName = name };
            var writer = new PostgresSubscriptionWriteRepository(new NpgsqlConnectionFactory(connection.ConnectionString));
            var pending = writer.UpsertGoogleManualAsync(
                Sub(project, "google", "racing-token") with { ExternalUserId = "requested-user", Status = "paused" }, null, ct);
            await using (var observer = factory.Create())
            {
                await observer.OpenAsync(ct);
                var waiting = false;
                for (var attempt = 0; attempt < 100 && !waiting; attempt++)
                {
                    await using var query = new NpgsqlCommand("select exists(select 1 from pg_stat_activity where application_name = @name and wait_event_type = 'Lock')", observer);
                    query.Parameters.AddWithValue("name", name);
                    waiting = (bool)(await query.ExecuteScalarAsync(ct))!;
                    if (!waiting) await Task.Delay(20, ct);
                }
                Assert.True(waiting);
            }
            await transaction.CommitAsync(ct);
            Assert.Equal(SubscriptionWriteOutcome.UserConflict, await pending);
            var rows = await new PostgresSubscriptionReadRepository(factory).GetByUserAsync(project, "production", "imported-user", ct);
            Assert.Equal("active", Assert.Single(rows).Status);
        });

    private static async Task WithProject(Func<NpgsqlConnectionFactory, NpgsqlConnection, Guid, CancellationToken, Task> test)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        var factory = new NpgsqlConnectionFactory(Environment.GetEnvironmentVariable("SUBTRU_TEST_DB_CONNECTION")!);
        await using var conn = factory.Create();
        await conn.OpenAsync(ct);
        var project = await PostgresIntegrationTestData.InsertProjectAsync(conn, "import-" + Guid.NewGuid().ToString("N"), ct);
        try { await test(factory, conn, project, ct); }
        finally { await PostgresIntegrationTestData.DeleteProjectAsync(conn, project, CancellationToken.None); }
    }
}
