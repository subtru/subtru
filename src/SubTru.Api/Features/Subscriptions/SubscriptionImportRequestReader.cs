using System.Buffers;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http.Features;

namespace SubTru.Api.Features.Subscriptions;

internal static class SubscriptionImportRequestReader
{
    internal const int MaxBodySizeBytes = 8 * 1024 * 1024;
    private const int BufferSizeBytes = 16 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false
    };

    internal static async Task<ImportSubscriptionsRequest?> ReadAsync(
        HttpRequest request,
        CancellationToken ct)
    {
        if (request.ContentLength > MaxBodySizeBytes)
        {
            throw new BadHttpRequestException("The import request is too large.", StatusCodes.Status413PayloadTooLarge);
        }

        var sizeFeature = request.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (sizeFeature is { IsReadOnly: false })
        {
            sizeFeature.MaxRequestBodySize = Math.Min(sizeFeature.MaxRequestBodySize ?? MaxBodySizeBytes, MaxBodySizeBytes);
        }

        using var body = new MemoryStream();
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSizeBytes);
        try
        {
            var totalBytesRead = 0;
            while (true)
            {
                var remainingBytes = MaxBodySizeBytes - totalBytesRead;
                var bytesRead = await request.Body.ReadAsync(
                    buffer.AsMemory(0, Math.Min(buffer.Length, remainingBytes + 1)),
                    ct);
                if (bytesRead == 0)
                {
                    break;
                }

                totalBytesRead += bytesRead;
                if (totalBytesRead > MaxBodySizeBytes)
                {
                    throw new BadHttpRequestException("The import request is too large.", StatusCodes.Status413PayloadTooLarge);
                }
                body.Write(buffer, 0, bytesRead);
            }

            ct.ThrowIfCancellationRequested();
            var json = body.GetBuffer().AsSpan(0, totalBytesRead);
            if (json.StartsWith(new byte[] { 0xEF, 0xBB, 0xBF }))
            {
                json = json[3..];
            }
            return JsonSerializer.Deserialize<ImportSubscriptionsRequest>(json, JsonOptions);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }
}

public sealed class SubscriptionImportRowsConverter : JsonConverter<IReadOnlyList<ImportSubscriptionRow?>>
{
    public override IReadOnlyList<ImportSubscriptionRow?> Read(
        ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartArray)
        {
            throw new JsonException("Subscriptions must be an array.");
        }

        var rows = new List<ImportSubscriptionRow?>();
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndArray)
            {
                return rows;
            }
            if (rows.Count >= SubscriptionImportEndpoints.MaxImportRows)
            {
                throw new SubscriptionImportRowLimitException();
            }
            rows.Add(JsonSerializer.Deserialize<ImportSubscriptionRow>(ref reader, options));
        }
        throw new JsonException("The subscriptions array is incomplete.");
    }

    public override void Write(
        Utf8JsonWriter writer,
        IReadOnlyList<ImportSubscriptionRow?> value,
        JsonSerializerOptions options)
    {
        writer.WriteStartArray();
        foreach (var row in value)
        {
            JsonSerializer.Serialize(writer, row, options);
        }
        writer.WriteEndArray();
    }
}

internal sealed class SubscriptionImportRowLimitException : JsonException;
