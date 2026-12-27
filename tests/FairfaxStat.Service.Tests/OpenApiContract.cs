using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Json.Schema;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace FairfaxStat.Service.Tests;

internal sealed class OpenApiContract
{
    private readonly JsonNode document;
    private readonly Dictionary<string, JsonSchema> schemas = new(StringComparer.Ordinal);

    internal OpenApiContract()
    {
        using var text = File.OpenText(Path.Combine(AppContext.BaseDirectory, "openapi.yaml"));
        var yaml = new YamlStream();
        yaml.Load(text);
        document = ToJson(yaml.Documents[0].RootNode)!;
        var definitions = document["components"]!["schemas"]!;
        foreach (var (name, _) in definitions.AsObject())
        {
            var schema = new JsonObject
            {
                ["$schema"] = "https://json-schema.org/draft/2020-12/schema",
                ["$ref"] = "#/$defs/" + name,
                ["$defs"] = definitions.DeepClone()
            };
            schemas.Add(name, JsonSchema.FromText(schema.ToJsonString().Replace("#/components/schemas/", "#/$defs/")));
        }
    }

    internal void ValidateResponse(HttpResponseMessage response, JsonNode body)
    {
        var request = response.RequestMessage!;
        var path = request.RequestUri!.AbsolutePath;
        var parts = path.Split('/');
        string? route = parts switch
        {
            ["", "api", "v1", "jobs"] => "/jobs",
            ["", "api", "v1", "jobs", { Length: > 0 }] => "/jobs/{job_id}",
            ["", "api", "v1", "jobs", { Length: > 0 }, "result"] => "/jobs/{job_id}/result",
            ["", "api", "v1", "jobs", { Length: > 0 }, "proposal"] => "/jobs/{job_id}/proposal",
            ["", "api", "v1", "jobs", { Length: > 0 }, "proposal", "decision"] => "/jobs/{job_id}/proposal/decision",
            _ => null
        };
        string method = request.Method.Method.ToLowerInvariant();
        var operation = route is null ? null : document["paths"]![route]?[method];
        JsonNode? description;
        if (operation is null)
        {
            var rule = document["x-router-errors"]![route is null ? "unknown-path" : "unsupported-method"]!;
            Assert.Equal(rule["status"]!.GetValue<int>(), (int)response.StatusCode);
            description = rule["response"];
        }
        else
            description = operation["responses"]![((int)response.StatusCode).ToString(CultureInfo.InvariantCulture)];
        Assert.NotNull(description);
        if (description["$ref"] is { } reference)
            description = document["components"]!["responses"]![reference.GetValue<string>().Split('/')[^1]]!;
        string media = response.Content.Headers.ContentType!.MediaType!;
        var schema = description["content"]![media]!["schema"]!["$ref"]!.GetValue<string>().Split('/')[^1];
        var result = schemas[schema].Evaluate(body, new EvaluationOptions { OutputFormat = OutputFormat.List, RequireFormatValidation = true });
        Assert.True(result.IsValid, $"{method} {path} {(int)response.StatusCode}: {schema} {JsonSerializer.Serialize(result)}");
        Assert.True(response.Headers.CacheControl?.NoStore);
        if (description["headers"] is JsonObject headers)
            foreach (var (name, _) in headers)
                Assert.True(response.Headers.Concat(response.Content.Headers).Any(h => string.Equals(h.Key, name, StringComparison.OrdinalIgnoreCase)), name);
    }

    private static JsonNode? ToJson(YamlNode node)
    {
        if (node is YamlMappingNode mapping)
            return new JsonObject(mapping.Children.Select(p => KeyValuePair.Create(((YamlScalarNode)p.Key).Value!, ToJson(p.Value))));
        if (node is YamlSequenceNode sequence)
            return new JsonArray(sequence.Children.Select(ToJson).ToArray());
        var scalar = (YamlScalarNode)node;
        string? value = scalar.Value;
        if (scalar.Style == ScalarStyle.Plain)
        {
            if (value is "null" or "~") return null;
            if (bool.TryParse(value, out var boolean)) return JsonValue.Create(boolean);
            if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var integer)) return JsonValue.Create(integer);
            if (decimal.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)) return JsonValue.Create(number);
        }
        return JsonValue.Create(value);
    }
}
