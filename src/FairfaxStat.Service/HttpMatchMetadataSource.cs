using System.Net.Http.Headers;
using FairfaxStat.Core.MatchAnalysis.Metadata;
using FairfaxStat.Core.Results;

namespace FairfaxStat.Service;

public sealed class HttpMatchMetadataSource(HttpClient client, TimeProvider clock) : IMatchMetadataSource
{
    private const int Limit = 32 * 1024 * 1024;

    public async ValueTask<Result<ReadOnlyMemory<byte>>> ReadAsync(string matchId, CancellationToken cancellation,
        string? correlationId = null)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"v1/matches/{matchId}/metadata?disable_steam=true");
            if (correlationId is not null)
                request.Headers.Add("X-Correlation-ID", correlationId);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation);
            if ((int)response.StatusCode != 200)
                return HttpError((int)response.StatusCode, response.Headers.RetryAfter);
            if (!string.Equals(response.Content.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase))
                return Fail("SOURCE_PROTOCOL_ERROR", "Источник вернул неожиданный тип данных.", "body", "content_type");
            if (response.Content.Headers.ContentLength > Limit)
                return TooLarge();

            await using var stream = await response.Content.ReadAsStreamAsync(cancellation);
            using var output = new MemoryStream();
            byte[] buffer = new byte[65536];
            int count;
            while ((count = await stream.ReadAsync(buffer, cancellation)) != 0)
            {
                if (output.Length + count > Limit)
                    return TooLarge();
                output.Write(buffer, 0, count);
            }
            return Result<ReadOnlyMemory<byte>>.Ok(output.GetBuffer().AsMemory(0, (int)output.Length));
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException ||
            ex is OperationCanceledException && !cancellation.IsCancellationRequested)
        {
            return Fail("SOURCE_UNAVAILABLE", "Источник временно недоступен.", "status", "transport", true);
        }
    }

    private Result<ReadOnlyMemory<byte>> HttpError(int status, RetryConditionHeaderValue? header)
    {
        var now = clock.GetUtcNow();
        DateTimeOffset? retry = header?.Date;
        if (header?.Delta is { } delta)
            retry = delta > DateTimeOffset.MaxValue - now ? DateTimeOffset.MaxValue : now + delta;
        if (retry < now)
            retry = now;
        return status switch
        {
            404 => Fail("MATCH_DATA_UNAVAILABLE", "Данные матча недоступны в источнике.", "status", "not_found"),
            429 => Fail("SOURCE_RATE_LIMITED", "Источник ограничил частоту запросов.", "status", "rate_limited", true, retry),
            500 or 502 or 503 => Fail("SOURCE_UNAVAILABLE", "Источник временно недоступен.", "status", "unavailable", true, retry),
            504 => Fail("SOURCE_QUERY_TIMEOUT", "Истекло время запроса в источнике.", "status", "timeout"),
            401 or 403 => Fail("SOURCE_ACCESS_DENIED", "Источник отказал в доступе.", "status", "denied"),
            >= 400 and < 500 => Fail("SOURCE_REQUEST_REJECTED", "Источник отклонил запрос.", "status", "rejected"),
            _ => Fail("SOURCE_PROTOCOL_ERROR", "Непредусмотренный ответ источника.", "status", "unexpected")
        };
    }

    private static Result<ReadOnlyMemory<byte>> TooLarge() =>
        Fail("SOURCE_RESPONSE_TOO_LARGE", "Превышен размер данных матча.", "body", "too_large");

    private static Result<ReadOnlyMemory<byte>> Fail(string code, string message, string field, string reason,
        bool retryable = false, DateTimeOffset? retryAt = null) =>
        Result<ReadOnlyMemory<byte>>.Fail(new(code, message, retryable, retryAt, [new("source", field, reason)]));
}
