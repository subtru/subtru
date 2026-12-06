using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using SubTru.Api.Features.Subscriptions;

namespace SubTru.Tests.Features.Subscriptions;

public sealed partial class SubscriptionImportTests
{
    [Theory]
    [InlineData("providerSubscriptionId", 2048)]
    [InlineData("externalUserId", 512)]
    [InlineData("productId", 256)]
    [InlineData("priceId", 256)]
    [InlineData("providerStatus", 128)]
    public void Validate_EnforcesFieldSpecificLimits(string field, int limit)
    {
        var row = WithField(Row(), field, new string('a', limit));
        Assert.Null(SubscriptionImportEndpoints.ValidateRow(Guid.NewGuid(), "test", row, out _));

        row = WithField(row, field, new string('a', limit + 1));
        Assert.Equal("invalid_field_length",
            SubscriptionImportEndpoints.ValidateRow(Guid.NewGuid(), "test", row, out _));

        row = WithField(row, field, "a\0b");
        Assert.Equal("invalid_field_length",
            SubscriptionImportEndpoints.ValidateRow(Guid.NewGuid(), "test", row, out _));
    }

    [Theory]
    [InlineData("providerSubscriptionId", 682)]
    [InlineData("externalUserId", 170)]
    [InlineData("productId", 85)]
    [InlineData("priceId", 85)]
    public void Validate_LimitsUtf8BytesRatherThanCharacterCount(string field, int count)
    {
        var row = WithField(Row(), field, new string('界', count));
        Assert.Null(SubscriptionImportEndpoints.ValidateRow(Guid.NewGuid(), "test", row, out _));
        row = WithField(row, field, new string('界', count + 1));
        Assert.Equal("invalid_field_length",
            SubscriptionImportEndpoints.ValidateRow(Guid.NewGuid(), "test", row, out _));
    }

    [Fact]
    public async Task Endpoint_OversizedMetadataBlocksTheWholeImport()
    {
        var repository = new RecordingImportRepository();
        await using var app = await CreateApp(repository);
        using var client = app.GetTestClient();
        using var response = await client.PostAsJsonAsync(
            $"/v1/projects/{Guid.NewGuid()}/subscriptions",
            new ImportSubscriptionsRequest([
                Row(id: "valid"),
                Row(id: "invalid") with { ProviderStatus = new string('x', 129) }
            ], "test"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.False(repository.Called);
        var result = Assert.IsType<ImportSubscriptionsResponse>(
            await response.Content.ReadFromJsonAsync<ImportSubscriptionsResponse>());
        Assert.Equal("invalid_field_length", Assert.Single(result.Rows).ErrorCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Endpoint_EnforcesBodyLimitWithAndWithoutContentLength(bool unknownLength)
    {
        var repository = new RecordingImportRepository();
        await using var app = await CreateApp(repository);
        using var client = app.GetTestClient();
        var body = new string(' ', SubscriptionImportRequestReader.MaxBodySizeBytes + 1);
        using HttpContent content = unknownLength
            ? new UnknownLengthJsonContent(body)
            : new StringContent(body, Encoding.UTF8, "application/json");
        using var response = await client.PostAsync($"/v1/projects/{Guid.NewGuid()}/subscriptions", content);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        using var result = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("import_request_too_large", result.RootElement.GetProperty("error").GetString());
        Assert.False(repository.Called);
    }

    [Fact]
    public async Task Endpoint_AcceptsARequestExactlyAtTheBodyLimit()
    {
        var repository = new RecordingImportRepository();
        await using var app = await CreateApp(repository);
        using var client = app.GetTestClient();
        var json = JsonSerializer.Serialize(new ImportSubscriptionsRequest([Row()], "test"), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var body = json + new string(' ', SubscriptionImportRequestReader.MaxBodySizeBytes - Encoding.UTF8.GetByteCount(json));
        using var content = new UnknownLengthJsonContent(body);
        using var response = await client.PostAsync($"/v1/projects/{Guid.NewGuid()}/subscriptions", content);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(repository.Called);
    }

    [Fact]
    public async Task Endpoint_StopsBeforeDeserializingTheRowBeyondTheLimit()
    {
        var repository = new RecordingImportRepository();
        await using var app = await CreateApp(repository);
        using var client = app.GetTestClient();
        // The extra row has the wrong type. The row limit must reject it before row deserialization.
        var body = "{\"environment\":\"test\",\"subscriptions\":["
            + string.Join(',', Enumerable.Repeat("null", 10000)) + ",42]}";
        using var content = new StringContent(body, Encoding.UTF8, "application/json");
        using var response = await client.PostAsync($"/v1/projects/{Guid.NewGuid()}/subscriptions", content);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var result = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("invalid_import_size", result.RootElement.GetProperty("error").GetString());
        Assert.False(repository.Called);
    }

    [Theory]
    [InlineData("{")]
    [InlineData("null")]
    [InlineData("{\"environment\":\"test\",\"subscriptions\":42}")]
    [InlineData("{\"environment\":\"test\",\"subscriptions\":[],\"subscriptions\":[]}")]
    public async Task Endpoint_RejectsMalformedOrDuplicateJsonProperties(string body)
    {
        var repository = new RecordingImportRepository();
        await using var app = await CreateApp(repository);
        using var client = app.GetTestClient();
        using var content = new StringContent(body, Encoding.UTF8, "application/json");
        using var response = await client.PostAsync($"/v1/projects/{Guid.NewGuid()}/subscriptions", content);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.False(repository.Called);
    }

    [Fact]
    public async Task Endpoint_RejectsNonAdminBeforeParsingTheBody()
    {
        var repository = new RecordingImportRepository();
        await using var app = await CreateApp(repository);
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Add("X-Test-NonAdmin", "true");
        using var content = new StringContent("{invalid-json", Encoding.UTF8, "application/json");
        using var response = await client.PostAsync($"/v1/projects/{Guid.NewGuid()}/subscriptions", content);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.False(repository.Called);
    }

    [Fact]
    public async Task Endpoint_LimitsRepeatedImportsAcrossEnvironmentsAndAllowsRetryAfterTheWindow()
    {
        var repository = new RecordingImportRepository();
        await using var app = await CreateApp(repository);
        using var client = app.GetTestClient();
        var path = $"/v1/projects/{Guid.NewGuid()}/subscriptions";
        var request = new ImportSubscriptionsRequest([Row()], "test");
        using var accepted = await client.PostAsJsonAsync(path, request);
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);

        var productionRequest = request with { Environment = "production" };
        using var rejected = await client.PostAsJsonAsync(path, productionRequest);
        Assert.Equal(HttpStatusCode.TooManyRequests, rejected.StatusCode);
        Assert.InRange(rejected.Headers.RetryAfter?.Delta ?? TimeSpan.Zero,
            TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5));
        using var result = JsonDocument.Parse(await rejected.Content.ReadAsStringAsync());
        Assert.Equal("import_rate_limited", result.RootElement.GetProperty("error").GetString());

        using var independent = await client.PostAsJsonAsync(
            $"/v1/projects/{Guid.NewGuid()}/subscriptions", productionRequest);
        Assert.Equal(HttpStatusCode.OK, independent.StatusCode);

        await Task.Delay(TimeSpan.FromSeconds(6));
        using var retry = await client.PostAsJsonAsync(path, productionRequest);
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
    }

    [Fact]
    public async Task Endpoint_InvalidImportAttemptsCountTowardTheTimeLimit()
    {
        var repository = new RecordingImportRepository();
        await using var app = await CreateApp(repository);
        using var client = app.GetTestClient();
        var path = $"/v1/projects/{Guid.NewGuid()}/subscriptions";
        using var content = new StringContent("{", Encoding.UTF8, "application/json");
        using var invalid = await client.PostAsync(path, content);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);

        using var retry = await client.PostAsJsonAsync(path, new ImportSubscriptionsRequest([Row()], "test"));
        Assert.Equal(HttpStatusCode.TooManyRequests, retry.StatusCode);
        Assert.False(repository.Called);
    }

    [Fact]
    public async Task Endpoint_LimitsConcurrentImportsAfterTheTimeWindowAndReleasesThePermit()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var processCount = 0;
        var repository = new RecordingImportRepository
        {
            BeforeProcess = async ct =>
            {
                if (Interlocked.Increment(ref processCount) == 1)
                {
                    started.TrySetResult();
                    await release.Task.WaitAsync(ct);
                }
            }
        };
        await using var app = await CreateApp(repository);
        using var client = app.GetTestClient();
        var path = $"/v1/projects/{Guid.NewGuid()}/subscriptions";
        var otherPath = $"/v1/projects/{Guid.NewGuid()}/subscriptions";
        var request = new ImportSubscriptionsRequest([Row()], "test");
        var pending = client.PostAsJsonAsync(path, request);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await Task.Delay(TimeSpan.FromSeconds(6));
            using var concurrent = await client.PostAsJsonAsync(path, request);
            Assert.Equal(HttpStatusCode.TooManyRequests, concurrent.StatusCode);
            Assert.Equal(TimeSpan.FromSeconds(5), concurrent.Headers.RetryAfter?.Delta);

            using var independent = await client.PostAsJsonAsync(otherPath, request);
            Assert.Equal(HttpStatusCode.OK, independent.StatusCode);
        }
        finally
        {
            release.TrySetResult();
        }
        using var completed = await pending;
        Assert.Equal(HttpStatusCode.OK, completed.StatusCode);
        using var next = await client.PostAsJsonAsync(path, request);
        Assert.Equal(HttpStatusCode.OK, next.StatusCode);
    }

    private static ImportSubscriptionRow WithField(ImportSubscriptionRow row, string field, string value)
        => field switch
        {
            "providerSubscriptionId" => row with { ProviderSubscriptionId = value },
            "externalUserId" => row with { ExternalUserId = value },
            "productId" => row with { ProductId = value },
            "priceId" => row with { PriceId = value },
            "providerStatus" => row with { ProviderStatus = value },
            _ => throw new ArgumentOutOfRangeException(nameof(field))
        };

    private sealed class UnknownLengthJsonContent : HttpContent
    {
        private readonly byte[] _body;

        public UnknownLengthJsonContent(string body)
        {
            _body = Encoding.UTF8.GetBytes(body);
            Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            => stream.WriteAsync(_body).AsTask();

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }
}
