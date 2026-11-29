using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FairfaxStat.Core.Results;
using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;

namespace FairfaxStat.Api;

internal sealed record CreateInput(string Operation, JsonElement Parameters);

internal static class ApiInput
{
    private const int MaxBody = 8192;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static Result<string> Owner(HttpRequest request)
    {
        var headers = request.Headers.Authorization;
        string? value = headers.Count == 1 ? headers[0] : null;
        if (value is { Length: 71 } && value.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            var secret = value[7..];
            if (secret.All(char.IsAsciiHexDigitLower))
                return Result<string>.Ok(Convert.ToHexStringLower(SHA256.HashData(Convert.FromHexString(secret))));
        }
        return Result<string>.Fail(new("UNAUTHORIZED", "Нужен секрет клиента.", Details: [new("header", "Authorization", "invalid_bearer")]));
    }

    internal static bool IsUuid(string? text, out Guid id) =>
        Guid.TryParseExact(text, "D", out id) && text == id.ToString("D") && text[14] == '4' && "89ab".Contains(text[19]);

    internal static async Task<Result<byte[]>> ReadBody(HttpRequest request, CancellationToken cancellation)
    {
        if (!MediaTypeHeaderValue.TryParse(request.ContentType, out var type) ||
            !type.MediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase) ||
            type.Parameters.Any(p => !p.Name.Equals("charset", StringComparison.OrdinalIgnoreCase)) ||
            type.Parameters.Count > 1 || (type.Charset.HasValue &&
            !HeaderUtilities.RemoveQuotes(type.Charset).Equals("utf-8", StringComparison.OrdinalIgnoreCase)))
            return Result<byte[]>.Fail(Unsupported("Content-Type"));
        var encoding = request.Headers.ContentEncoding;
        if (encoding.Count > 0 && (encoding.Count != 1 || !string.Equals(encoding[0], "identity", StringComparison.OrdinalIgnoreCase)))
            return Result<byte[]>.Fail(Unsupported("Content-Encoding"));

        if (request.ContentLength > MaxBody)
            return Result<byte[]>.Fail(TooLarge());
        byte[] bytes = new byte[MaxBody + 1];
        int count = await request.Body.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false, cancellation);
        return count > MaxBody ? Result<byte[]>.Fail(TooLarge()) : Result<byte[]>.Ok(bytes[..count]);
    }

    internal static Result<CreateInput> Parse(byte[] bytes)
    {
        try
        {
            Utf8.GetCharCount(bytes);
            var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { MaxDepth = MaxBody });
            while (reader.Read())
            {
                if (reader.CurrentDepth >= 8 && reader.TokenType is JsonTokenType.StartArray or JsonTokenType.StartObject)
                    return Invalid("", "max_depth");
            }
            using var json = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 8, AllowDuplicateProperties = false });
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return Invalid("", "expected_object");
            foreach (var property in root.EnumerateObject())
            {
                if (property.Name is not ("operation" or "params"))
                    return Invalid("/" + property.Name.Replace("~", "~0").Replace("/", "~1"), "unexpected");
            }
            if (!root.TryGetProperty("operation", out var operation) || operation.ValueKind != JsonValueKind.String)
                return Invalid("/operation", "expected_string");
            if (!root.TryGetProperty("params", out var parameters) || parameters.ValueKind != JsonValueKind.Object)
                return Invalid("/params", "expected_object");
            // Force decoding of escaped strings while malformed Unicode still belongs to the HTTP input.
            foreach (var property in parameters.EnumerateObject())
            {
                _ = property.Name;
                if (property.Value.ValueKind == JsonValueKind.String)
                    _ = property.Value.GetString();
            }
            return Result<CreateInput>.Ok(new(operation.GetString()!, parameters.Clone()));
        }
        catch (Exception ex) when (ex is JsonException or DecoderFallbackException or InvalidOperationException)
        {
            return Result<CreateInput>.Fail(InvalidJson());
        }
    }

    internal static Error Validation(string location, string field, string reason) =>
        new("VALIDATION_ERROR", "Некорректные параметры запроса.", Details: [new(location, field, reason)]);
    internal static Error InvalidJson() => new("INVALID_JSON", "Некорректный JSON.", Details: [new("body", "", "malformed")]);
    internal static Error TooLarge() => new("PAYLOAD_TOO_LARGE", "Тело запроса превышает 8192 байта.", Details: [new("body", "", "too_large")]);
    private static Result<CreateInput> Invalid(string field, string reason) => Result<CreateInput>.Fail(Validation("body", field, reason));
    private static Error Unsupported(string field) =>
        new("UNSUPPORTED_MEDIA_TYPE", "Требуется JSON в UTF-8 без сжатия.", Details: [new("header", field, "unsupported")]);
}
