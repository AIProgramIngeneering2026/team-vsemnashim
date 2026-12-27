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
        if (!output.TryGetProperty("confidence", out var number) || !InUnitInterval(number))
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

    // JSON syntax is already checked. Compare the position of the decimal point
    // without rounding a tiny negative value to zero or a value above one to one.
    private static bool InUnitInterval(JsonElement number)
    {
        if (number.ValueKind != JsonValueKind.Number)
            return false;
        var parts = number.GetRawText().Split('e', 'E');
        var mantissa = parts[0].TrimStart('-');
        var digits = mantissa.Replace(".", "").TrimStart('0');
        if (digits.Length == 0)
            return true;
        if (parts[0][0] == '-')
            return false;

        int exponent = 0;
        if (parts.Length == 2 && !int.TryParse(parts[1], System.Globalization.CultureInfo.InvariantCulture, out exponent))
            return parts[1][0] == '-'; // Exponent magnitude exceeds any possible input length.
        int point = mantissa.IndexOf('.');
        int fraction = point < 0 ? 0 : mantissa.Length - point - 1;
        long integerDigits = digits.Length + (long)exponent - fraction;
        return integerDigits <= 0 || (integerDigits == 1 && digits.TrimEnd('0') == "1");
    }

    private static string? Text(JsonElement value, string name) =>
        value.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;
}
