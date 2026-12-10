using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Structly.AI.Testing;

/// <summary>Detached provider envelopes for offline tests. Supplied output is never corrected implicitly.</summary>
public static class ResponseEnvelopes
{
    /// <summary>Explicitly completes output from a Structly-emitted JSON schema, preserving supplied values and validating transmitted constraints.</summary>
    public static JsonElement CompleteFromSchema(JsonElement schema, string partialJson)
        => RequestSchemaCompletion.Complete(schema, partialJson);

    /// <summary>Explicitly completes output from the schema in a provider request (Responses, Chat Completions or Gemini Interactions). Supports Structly-emitted schemas, not arbitrary JSON Schema or CLR-only constraints.</summary>
    public static JsonElement CompleteFromRequest(string requestJson, string partialJson)
    {
        using var request = JsonDocument.Parse(requestJson);
        return CompleteFromRequest(request.RootElement, partialJson);
    }

    /// <summary>Explicitly completes output from a detached request, preserving supplied values and validating transmitted constraints.</summary>
    public static JsonElement CompleteFromRequest(JsonElement requestJson, string partialJson)
    {
        if(!TryExtractRequestSchema(requestJson, out var schema))
            throw new ArgumentException("Expected a provider request containing a structured JSON schema.", nameof(requestJson));

        return RequestSchemaCompletion.Complete(schema, partialJson);
    }

    static bool TryExtractRequestSchema(JsonElement requestJson, out JsonElement schema)
    {
        schema = default;
        if(requestJson.ValueKind != JsonValueKind.Object)
            return false;

        // OpenAI Responses API: text.format.schema
        if(requestJson.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.Object &&
            text.TryGetProperty("format", out var format) && format.ValueKind == JsonValueKind.Object &&
            format.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && type.GetString() == "json_schema" &&
            format.TryGetProperty("schema", out schema))
            return true;

        // Chat Completions / Mistral: response_format.json_schema.schema
        if(requestJson.TryGetProperty("response_format", out var responseFormat) && responseFormat.ValueKind == JsonValueKind.Object &&
            responseFormat.TryGetProperty("type", out var formatType) && formatType.ValueKind == JsonValueKind.String && formatType.GetString() == "json_schema" &&
            responseFormat.TryGetProperty("json_schema", out var jsonSchema) && jsonSchema.ValueKind == JsonValueKind.Object &&
            jsonSchema.TryGetProperty("schema", out schema))
            return true;

        // Gemini Interactions: response_format.schema with mime_type application/json
        if(requestJson.TryGetProperty("response_format", out responseFormat) && responseFormat.ValueKind == JsonValueKind.Object &&
            responseFormat.TryGetProperty("mime_type", out var mimeType) && mimeType.ValueKind == JsonValueKind.String && mimeType.GetString() == "application/json" &&
            responseFormat.TryGetProperty("schema", out schema) && schema.ValueKind == JsonValueKind.Object)
            return true;

        schema = default;
        return false;
    }

    /// <summary>Builds a completed response preserving text exactly, including invalid JSON.</summary>
    public static JsonElement CompletedText(string text, string model = "test-model", string responseId = "test-response", StructuredUsage? usage = null)
        => Response("completed", new { type = "output_text", text }, model, responseId, usage);

    /// <summary>Builds a completed response from detached JSON.</summary>
    public static JsonElement CompletedJson(JsonElement json, string model = "test-model", string responseId = "test-response", StructuredUsage? usage = null)
        => CompletedText(json.GetRawText(), model, responseId, usage);

    /// <summary>Builds a refusal response.</summary>
    public static JsonElement Refusal(string refusal = "refused", string model = "test-model", string responseId = "test-response", StructuredUsage? usage = null)
        => Response("completed", new { type = "refusal", refusal }, model, responseId, usage);

    /// <summary>Builds an incomplete response, preserving supplied partial text.</summary>
    public static JsonElement Incomplete(string text = "", string model = "test-model", string responseId = "test-response", StructuredUsage? usage = null)
        => Response("incomplete", new { type = "output_text", text }, model, responseId, usage);

    static JsonElement Response(string status, object content, string model, string responseId, StructuredUsage? usage)
        => JsonSerializer.SerializeToElement(new { id = responseId, model, status, output = new[] { new { type = "message", role = "assistant", status = "completed", content = new[] { content } } }, usage = Usage(usage) });

    /// <summary>Builds an embedding envelope preserving vector values and order.</summary>
    public static JsonElement Embeddings(IReadOnlyList<IReadOnlyList<float>> vectors, string model = "test-model", StructuredUsage? usage = null)
        => JsonSerializer.SerializeToElement(new { model, data = vectors.Select((embedding, index) => new { index, embedding }), usage = Usage(usage) });

    static object? Usage(StructuredUsage? usage) => usage is null ? null : new
    {
        input_tokens = usage.InputTokens,
        output_tokens = usage.OutputTokens,
        total_tokens = usage.TotalTokens,
        input_tokens_details = new { cached_tokens = usage.CachedInputTokens, cache_write_tokens = usage.CacheWriteTokens, text_tokens = usage.InputTextTokens, image_tokens = usage.InputImageTokens },
        output_tokens_details = new { reasoning_tokens = usage.ReasoningTokens, text_tokens = usage.OutputTextTokens, image_tokens = usage.OutputImageTokens },
    };

    /// <summary>Creates a fresh HTTP response; the client may dispose it independently.</summary>
    public static HttpResponseMessage ToHttpResponse(JsonElement envelope, HttpStatusCode status = HttpStatusCode.OK)
        => new(status) { Content = new StringContent(envelope.GetRawText(), Encoding.UTF8, "application/json") };

    /// <summary>Creates an SSE response with optional delta events followed by the supplied terminal envelope.</summary>
    public static HttpResponseMessage Streamed(JsonElement envelope, params JsonElement[] deltas)
    {
        var status = envelope.GetProperty("status").GetString();
        if(status is not ("completed" or "incomplete" or "failed"))
            throw new ArgumentException("Expected a terminal Responses envelope.", nameof(envelope));

        var events = new StringBuilder();
        foreach(var delta in deltas)
            events.Append("data: ").Append(delta.GetRawText()).Append("\n\n");

        var terminal = JsonSerializer.Serialize(new { type = "response." + status, response = envelope });
        events.Append("data: ").Append(terminal).Append("\n\n");
        return new(HttpStatusCode.OK) { Content = new StringContent(events.ToString(), Encoding.UTF8, "text/event-stream") };
    }

    /// <summary>Builds an output-text delta event. Terminal envelope output remains authoritative.</summary>
    public static JsonElement OutputTextDelta(string delta, int outputIndex = 0)
        => JsonSerializer.SerializeToElement(new { type = "response.output_text.delta", delta, output_index = outputIndex, content_index = 0 });

    /// <summary>Builds a reasoning-summary delta event, exposed only when summaries are requested.</summary>
    public static JsonElement ReasoningSummaryDelta(string delta, int outputIndex = 0, int summaryIndex = 0)
        => JsonSerializer.SerializeToElement(new { type = "response.reasoning_summary_text.delta", delta, output_index = outputIndex, summary_index = summaryIndex });

    /// <summary>Returns a copied Responses envelope with an appended reasoning summary item.</summary>
    public static JsonElement WithReasoningSummary(JsonElement envelope, string summary)
    {
        var response = JsonNode.Parse(envelope.GetRawText())!.AsObject();
        response["output"]!.AsArray().Add(JsonSerializer.SerializeToNode(new
        {
            type = "reasoning",
            summary = new[] { new { type = "summary_text", text = summary } },
        }));
        return JsonSerializer.SerializeToElement(response);
    }

    /// <summary>Explicitly fills missing object properties, preserves supplied data, then validates the completed output.</summary>
    public static JsonElement CompleteExample<T>(StructuredTask<T> task, string partialJson,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? vocabularies = null)
    {
        ArgumentNullException.ThrowIfNull(task);
        var supplied = JsonNode.Parse(partialJson);
        var example = JsonNode.Parse(task.CreateExample(vocabularies).GetRawText());
        Fill(supplied, example);
        var json = supplied?.ToJsonString() ?? "null";
        if(!task.ReadOutput(json, vocabularies).IsSuccess)
            throw new ArgumentException("Completed example does not satisfy the contract.", nameof(partialJson));

        return JsonSerializer.Deserialize<JsonElement>(json);
    }

    static void Fill(JsonNode? supplied, JsonNode? example)
    {
        if(supplied is not JsonObject target || example is not JsonObject source)
            return;

        foreach(var property in source)
            if(!target.ContainsKey(property.Key))
                target[property.Key] = property.Value?.DeepClone();
            else
                Fill(target[property.Key], property.Value);
    }
}
