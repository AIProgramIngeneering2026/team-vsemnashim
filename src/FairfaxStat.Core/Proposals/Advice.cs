using System.Text.Json;

namespace FairfaxStat.Core.Proposals;

internal static class Advice
{
    // Count and require every expected property. This also rejects duplicate names.
    internal static string? Validate(ProposalInput input, JsonElement output)
    {
        if (output.ValueKind != JsonValueKind.Object)
            return "expected_object";
        if (output.GetPropertyCount() != 4)
            return output.GetPropertyCount() > 4 ? "unknown_field" : "missing_field";
        var action = Text(output, "action");
        if (action is null || action != input.AllowedAction())
            return "forbidden_action";
        if (string.IsNullOrWhiteSpace(Text(output, "reason")))
            return "invalid_reason";
        if (!output.TryGetProperty("confidence", out var number) || number.ValueKind != JsonValueKind.Number ||
            !number.TryGetDecimal(out var confidence) || confidence is < 0 or > 1 ||
            // Decimal conversion can round a value just beyond the boundary.
            (confidence is 0 or 1 && !JsonElement.DeepEquals(number, JsonSerializer.SerializeToElement(confidence))))
            return "invalid_confidence";
        if (!output.TryGetProperty("evidence", out var evidence) || evidence.ValueKind != JsonValueKind.Array ||
            evidence.GetArrayLength() == 0)
            return "missing_evidence";

        foreach (var fact in evidence.EnumerateArray())
        {
            if (fact.ValueKind != JsonValueKind.Object || fact.GetPropertyCount() != 2)
                return "invalid_evidence";
            var expected = Text(fact, "field") switch
            {
                "state" => input.State,
                "error_code" => input.ErrorCode,
                _ => null
            };
            if (expected is null || expected != Text(fact, "value"))
                return "unverified_fact";
        }
        return null;
    }

    private static string? Text(JsonElement value, string name) =>
        value.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;
}
