using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using SubTru.Api.Features.Subscriptions;
using SubTru.Api.Platform.Authentication;
using SubTru.Domain.Subscriptions;
using SubTru.Infrastructure.Persistence.Postgres.Subscriptions;

namespace SubTru.Tests.Features.Subscriptions;

public sealed partial class SubscriptionImportTests
{
    private static ImportSubscriptionRow Row(string provider = "stripe", string id = "sub_test")
        => new(provider, id, "app-user", "pro", "active", "2030-01-01T00:00:00Z", "2030-01-01T00:00:00Z");

    [Theory]
    [InlineData("stripe", "sub_123")]
    [InlineData("apple", "20000001234567891")]
    [InlineData("google", "purchase-token")]
    public void Validate_PreservesNativeSubscriptionAndApplicationUserIds(string provider, string id)
    {
        var error = SubscriptionImportEndpoints.ValidateRow(Guid.NewGuid(), "test", Row(provider, id), out var sub);
        Assert.Null(error);
        Assert.Equal(id, sub!.ProviderSubscriptionId);
        Assert.Equal("app-user", sub.ExternalUserId);
        Assert.Equal("test", sub.Environment);
        Assert.Null(sub.ProviderEventCreatedAt);
    }

    [Theory]
    [InlineData("active", "missing_access_ends_at")]
    [InlineData("trialing", "missing_access_ends_at")]
    [InlineData("canceled", "missing_access_ends_at")]
    [InlineData("billing_grace", null)]
    [InlineData("paused", null)]
    [InlineData("billing_suspended", null)]
    [InlineData("expired", null)]
    public void Validate_ExpiryMatchesAccessRules(string status, string? expected)
        => Assert.Equal(expected, SubscriptionImportEndpoints.ValidateRow(Guid.NewGuid(), "production",
            Row() with { Status = status, AccessEndsAt = null }, out _));

    [Fact]
    public void Validate_RejectsMissingIdentifiersInvalidStatusesAndAmbiguousDates()
    {
        var project = Guid.NewGuid();
        Assert.Equal("missing_external_user_id", SubscriptionImportEndpoints.ValidateRow(project, "test", Row() with { ExternalUserId = " " }, out _));
        Assert.Equal("missing_provider_subscription_id", SubscriptionImportEndpoints.ValidateRow(project, "test", Row() with { ProviderSubscriptionId = "" }, out _));
        Assert.Equal("invalid_subscription_status", SubscriptionImportEndpoints.ValidateRow(project, "test", Row() with { Status = "paid" }, out _));
        Assert.Equal("invalid_current_period_end", SubscriptionImportEndpoints.ValidateRow(project, "test", Row() with { CurrentPeriodEnd = "2030-01-01T00:00:00" }, out _));
        Assert.Equal("invalid_apple_transaction_id", SubscriptionImportEndpoints.ValidateRow(project, "test", Row("apple", "2.000001E+16"), out _));
    }

    [Fact]
    public void AppleImport_PreservesExplicitUuidUserIdCasing()
    {
        const string user = "AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE";
        Assert.Null(SubscriptionImportEndpoints.ValidateRow(Guid.NewGuid(), "production",
            Row("apple", "2000000123456789") with { ExternalUserId = user }, out var sub));
        Assert.Equal(user, sub!.ExternalUserId);
    }

    [Fact]
    public async Task Endpoint_RejectsConflictingFileDuplicates()
    {
        var repository = new RecordingImportRepository();
        await using var app = await CreateApp(repository);
        using var client = app.GetTestClient();
        var id = Guid.NewGuid();
        using var response = await client.PostAsJsonAsync($"/v1/projects/{id}/subscriptions",
            new ImportSubscriptionsRequest([Row(), Row() with { ExternalUserId = "other-user" }], "test"));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<ImportSubscriptionsResponse>();
        Assert.All(result!.Rows, row => Assert.Equal("duplicate_subscription_in_file", row.ErrorCode));
        Assert.Empty(repository.Items);
        Assert.False(repository.Called);
    }

    [Fact]
    public async Task Endpoint_RequiresAdminAndExplicitEnvironment()
    {
        var repository = new RecordingImportRepository();
        await using var app = await CreateApp(repository);
        using var client = app.GetTestClient();
        var path = $"/v1/projects/{Guid.NewGuid()}/subscriptions";
        client.DefaultRequestHeaders.Add("X-Test-NonAdmin", "true");
        using var forbidden = await client.PostAsJsonAsync(path, new ImportSubscriptionsRequest([Row()], "production"));
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        client.DefaultRequestHeaders.Remove("X-Test-NonAdmin");
        using var missing = await client.PostAsJsonAsync(path, new ImportSubscriptionsRequest([Row()]));
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        Assert.False(repository.Called);
    }

    [Fact]
    public async Task Endpoint_ImportsValidRowsAndPreservesCsvRowNumbers()
    {
        var repository = new RecordingImportRepository();
        await using var app = await CreateApp(repository);
        using var client = app.GetTestClient();
        using var response = await client.PostAsJsonAsync($"/v1/projects/{Guid.NewGuid()}/subscriptions",
            new ImportSubscriptionsRequest([Row() with { RowNumber = 12 }, Row("google", "token") with { RowNumber = 20 }], "production"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<ImportSubscriptionsResponse>();
        Assert.Equal([12, 20], result!.Rows.Select(r => r.RowNumber));
        Assert.All(result.Rows, row => Assert.Equal("created", row.Outcome));
        Assert.True(repository.Called);
        Assert.Equal(2, repository.Items.Count);
        Assert.Equal("production", repository.Environment);
    }

    [Fact]
    public async Task Endpoint_InvalidInputBlocksEveryRowInTheRequest()
    {
        var repository = new RecordingImportRepository();
        await using var app = await CreateApp(repository);
        using var client = app.GetTestClient();
        using var response = await client.PostAsJsonAsync($"/v1/projects/{Guid.NewGuid()}/subscriptions",
            new ImportSubscriptionsRequest([
                Row() with { RowNumber = 12 },
                Row("google", "token") with { RowNumber = 20, ExternalUserId = "" },
                Row("apple", "123") with { RowNumber = 30, CurrentPeriodEnd = "not-a-date" }
            ], "production"));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<ImportSubscriptionsResponse>();
        Assert.Equal([20, 30], result!.Rows.Select(r => r.RowNumber));
        Assert.Equal(["missing_external_user_id", "invalid_current_period_end"], result.Rows.Select(r => r.ErrorCode));
        Assert.All(result.Rows, row => Assert.Equal("invalid", row.Outcome));
        Assert.False(repository.Called);
    }

    [Fact]
    public async Task Endpoint_ValidatesTheWholeFileBeforeWritingAndAccepts10000Rows()
    {
        var repository = new RecordingImportRepository();
        await using var app = await CreateApp(repository);
        using var client = app.GetTestClient();
        var rows = Enumerable.Range(0, 10000).Select(i => Row(id: "sub_" + i) with { RowNumber = i + 2 }).ToList();
        rows[^1] = rows[^1] with { ExternalUserId = "" };
        var path = $"/v1/projects/{Guid.NewGuid()}/subscriptions";
        using var invalid = await client.PostAsJsonAsync(path, new ImportSubscriptionsRequest(rows, "test"));
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        var result = await invalid.Content.ReadFromJsonAsync<ImportSubscriptionsResponse>();
        var error = Assert.Single(result!.Rows);
        Assert.Equal(10001, error.RowNumber);
        Assert.Equal("missing_external_user_id", error.ErrorCode);
        Assert.False(repository.Called);
        rows[^1] = rows[^1] with { ExternalUserId = "user" };
        await Task.Delay(TimeSpan.FromSeconds(6));
        using var valid = await client.PostAsJsonAsync(path, new ImportSubscriptionsRequest(rows, "test"));
        Assert.Equal(HttpStatusCode.OK, valid.StatusCode);
        Assert.All((await valid.Content.ReadFromJsonAsync<ImportSubscriptionsResponse>())!.Rows,
            row => Assert.Equal("created", row.Outcome));
        Assert.True(repository.Called);
        Assert.Equal(10000, repository.Items.Count);
    }

    [Fact]
    public async Task Endpoint_RejectsDuplicateSubscriptionsAnywhereInTheFile()
    {
        var repository = new RecordingImportRepository();
        await using var app = await CreateApp(repository);
        using var client = app.GetTestClient();
        var rows = Enumerable.Range(0, 501).Select(i => Row(id: "sub_" + i)).ToList();
        rows[^1] = rows[0] with { ExternalUserId = "other-user" };
        using var response = await client.PostAsJsonAsync($"/v1/projects/{Guid.NewGuid()}/subscriptions",
            new ImportSubscriptionsRequest(rows, "test"));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<ImportSubscriptionsResponse>();
        Assert.Equal([2, 502], result!.Rows.Select(r => r.RowNumber));
        Assert.All(result.Rows, row => Assert.Equal("duplicate_subscription_in_file", row.ErrorCode));
        Assert.False(repository.Called);
    }

    [Fact]
    public async Task Endpoint_RejectsUnknownRequestPropertiesBeforeImporting()
    {
        var repository = new RecordingImportRepository();
        await using var app = await CreateApp(repository);
        using var client = app.GetTestClient();
        using var response = await client.PostAsJsonAsync($"/v1/projects/{Guid.NewGuid()}/subscriptions",
            new { environment = "production", subscriptions = new[] { Row() }, unknownProperty = true });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.False(repository.Called);
    }

    [Fact]
    public async Task Endpoint_RejectsOversizedFilesBeforeImporting()
    {
        var repository = new RecordingImportRepository();
        await using var app = await CreateApp(repository);
        using var client = app.GetTestClient();
        using var response = await client.PostAsJsonAsync($"/v1/projects/{Guid.NewGuid()}/subscriptions",
            new ImportSubscriptionsRequest(Enumerable.Range(0, 10001).Select(i => Row(id: "sub_" + i)).ToList(), "production"));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.False(repository.Called);
    }

    private static async Task<WebApplication> CreateApp(RecordingImportRepository repository)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<ISubscriptionImportRepository>(repository);
        builder.Services.AddSingleton<SubscriptionImportLimiter>();
        var app = builder.Build();
        app.Use((context, next) =>
        {
            context.Items[AuthConstants.ProjectContextItemKey] = new ProjectContext(null, false,
                IsAdminAuth: !context.Request.Headers.ContainsKey("X-Test-NonAdmin"));
            return next(context);
        });
        app.MapSubscriptionImportEndpoints();
        await app.StartAsync();
        return app;
    }

    private sealed class RecordingImportRepository : ISubscriptionImportRepository
    {
        public bool Called { get; private set; }
        public Func<CancellationToken, Task>? BeforeProcess { get; set; }
        public string? Environment { get; private set; }
        public IReadOnlyList<SubscriptionImportItem> Items { get; private set; } = [];
        public Task<bool> ProjectExistsAsync(Guid projectId, CancellationToken ct) => Task.FromResult(true);
        public async Task<SubscriptionImportBatchResult> ProcessAsync(Guid projectId, string environment,
            IReadOnlyList<SubscriptionImportItem> items, DateTimeOffset now, CancellationToken ct)
        {
            Called = true; Environment = environment; Items = items;
            if (BeforeProcess is not null)
            {
                await BeforeProcess(ct);
            }
            return new SubscriptionImportBatchResult(
                items.Select(i => new SubscriptionImportRowResult(i.RowNumber, "created")).ToList());
        }
    }
}
