using System.Text.Json;
using System.Text.Json.Serialization;
using FairfaxStat.Core.Execution;
using FairfaxStat.Core.Jobs;
using FairfaxStat.Core.Results;

namespace FairfaxStat.Core.Proposals;

public sealed record ProposalInput(
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("error_code"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ErrorCode)
{
    internal string? AllowedAction() => (State, ErrorCode) switch
    {
        ("succeeded", null) => "review_report",
        ("failed", "MATCH_DATA_UNAVAILABLE") => "check_source",
        ("failed", string code) when code.StartsWith("SOURCE_", StringComparison.Ordinal) => "check_source",
        ("failed", { Length: > 0 }) => "inspect_failure",
        _ => null
    };
}

public sealed class MockProposalTool : ITool<ProposalInput, JsonElement>
{
    public static readonly ToolKey Key = new("suggest_next_step", 1);
    internal static readonly TimeSpan Budget = TimeSpan.FromSeconds(2);
    internal static readonly Error TimeoutError = new("AGENT_TIMEOUT", "Истёк срок ожидания совета.", true);
    public ToolDescriptor Descriptor { get; } = new(Key, nameof(ProposalInput), "Advice", Budget, TimeoutError);

    public ValueTask<Result<JsonElement>> RunAsync(ProposalInput input, ToolContext context, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (context.Validate(Key) is { } error)
            return ValueTask.FromResult(Result<JsonElement>.Fail(error));

        var action = input.AllowedAction();
        string? reason = action switch
        {
            "review_report" => "Перед разбором матча проверьте, какие разделы отчёта доступны.",
            "check_source" => "Проверьте доступность данных матча у источника.",
            "inspect_failure" => "По ID задания найдите причину сбоя обработки в журнале.",
            _ => null
        };
        if (reason is null)
            return ValueTask.FromResult(Result<JsonElement>.Fail(Error.Field(
                "TOOL_INPUT_INVALID", "job", "state", "invalid_outcome")));

        var fact = input.ErrorCode is { } code
            ? new { field = "error_code", value = code }
            : new { field = "state", value = input.State };
        return ValueTask.FromResult(Result<JsonElement>.Ok(JsonSerializer.SerializeToElement(
            new { action, reason, evidence = new[] { fact }, confidence = 0.8m })));
    }

    public bool AcceptsOutput(ProposalInput input, JsonElement output, ToolContext context) =>
        Advice.Validate(input, output) is null;
}
