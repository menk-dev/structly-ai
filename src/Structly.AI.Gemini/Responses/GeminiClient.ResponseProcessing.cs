using Structly.AI.Providers;
using System.Text;
using System.Text.Json;

namespace Structly.AI.Gemini;

public sealed partial class GeminiClient
{
    async Task<bool> IsInvalidApiKey(HttpResponseMessage response, ProviderExecution execution)
    {
        try
        {
            using var document = await ProviderTransport.ReadJsonDocumentAsync(response, _maxResponseBytes, execution).ConfigureAwait(false);
            // The Interactions endpoint wraps the Google API error object in a one-element array.
            var root = document.RootElement;
            if(root.ValueKind == JsonValueKind.Array && root.GetArrayLength() == 1)
                root = root[0];

            var details = Property(Property(root, "error"), "details");
            return details.ValueKind == JsonValueKind.Array && details.EnumerateArray().Any(detail =>
                Text(detail, "@type") == "type.googleapis.com/google.rpc.ErrorInfo" &&
                Text(detail, "domain") == "googleapis.com" &&
                Text(detail, "reason") is "API_KEY_INVALID" or "API_KEY_EXPIRED");
        }
        catch(Exception exception) when(exception is JsonException or IOException or HttpRequestException)
        {
            return false;
        }
    }

    static StructuredResult<T> ReadResponse<T>(JsonElement root, StructuredRequest request, BoundOutput<T>? output, ProviderExecution execution)
    {
        ReadIdentity(root, execution);
        if(request.CaptureRawResponse)
            execution.Metadata = execution.Metadata with { RawResponse = root };

        var steps = Property(root, "steps");
        if(steps.ValueKind != JsonValueKind.Array)
            return execution.CreateFailure<T>(StructuredErrorKind.InvalidResponse);

        var text = new StringBuilder();
        var summaries = new List<string>();
        foreach(var step in steps.EnumerateArray())
        {
            switch(Text(step, "type"))
            {
                case "model_output":
                    foreach(var part in Content(Property(step, "content")))
                        text.Append(PartText(part));

                    break;
                case "thought":
                    var summary = String.Concat(Content(Property(step, "summary")).Select(PartText)).TrimEnd();
                    if(summary.Length != 0)
                        summaries.Add(summary);

                    break;
                default:
                    throw new JsonException("Unsupported step.");
            }
        }

        return Finish(text.ToString(), summaries, Text(root, "status"), request, output, execution);
    }

    // Gemini ends each summary paragraph with blank lines; entries are trimmed before joining.
    // Interactions reports completion through status. It documents no finish reason or safety block signal,
    // so provider refusals surface as failed interactions.
    static StructuredResult<T> Finish<T>(string text, List<string> summaries, string? status, StructuredRequest request,
        BoundOutput<T>? output, ProviderExecution execution)
    {
        if(request.IncludeReasoningSummary && summaries.Count != 0)
            execution.Metadata = execution.Metadata with { ReasoningSummary = String.Join("\n", summaries) };

        if(request.CaptureOutputText)
            execution.Metadata = execution.Metadata with { OutputText = text };

        return status switch
        {
            "incomplete" => execution.CreateFailure<T>(StructuredErrorKind.IncompleteOutput),
            "failed" => execution.CreateFailure<T>(StructuredErrorKind.ProviderRejected),
            "completed" when !String.IsNullOrWhiteSpace(text) => output is null
                ? StructuredResult<T>.Success((T)(object)text, execution.Metadata)
                : output.ReadOutput(text, execution.Metadata),
            _ => execution.CreateFailure<T>(StructuredErrorKind.InvalidResponse),
        };
    }

    static void ReadIdentity(JsonElement interaction, ProviderExecution execution)
        => execution.Metadata = execution.Metadata with
        {
            ResponseId = Text(interaction, "id") ?? execution.Metadata.ResponseId,
            ResolvedModel = Text(interaction, "model") ?? execution.Metadata.ResolvedModel,
            Usage = ReadUsage(Property(interaction, "usage"), execution.Warnings) ?? execution.Metadata.Usage,
        };

    static JsonElement.ArrayEnumerator Content(JsonElement content)
        => content.ValueKind switch
        {
            JsonValueKind.Array => content.EnumerateArray(),
            JsonValueKind.Undefined or JsonValueKind.Null => default,
            _ => throw new JsonException("Content must be an array."),
        };

    static string PartText(JsonElement part)
        => Text(part, "type") == "text" && Text(part, "text") is { } text ? text : throw new JsonException("Unsupported content.");

    static StructuredUsage? ReadUsage(JsonElement usage, List<StructuredWarning> warnings)
    {
        if(usage.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
            return null;

        if(usage.ValueKind != JsonValueKind.Object)
        {
            warnings.Add(new("InvalidUsage", "Usage must be an object."));
            return null;
        }

        long? ReadCount(string name)
        {
            var value = Property(usage, name);
            if(value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
                return null;

            if(value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var count) && count >= 0)
                return count;

            warnings.Add(new("InvalidUsage", "Usage count must be a nonnegative integer."));
            return null;
        }

        var result = new StructuredUsage
        {
            InputTokens = ReadCount("total_input_tokens"),
            OutputTokens = ReadCount("total_output_tokens"),
            TotalTokens = ReadCount("total_tokens"),
            CachedInputTokens = ReadCount("total_cached_tokens"),
            ReasoningTokens = ReadCount("total_thought_tokens"),
        };
        return result is { InputTokens: null, OutputTokens: null, TotalTokens: null, CachedInputTokens: null, ReasoningTokens: null }
            ? null : result;
    }

    static JsonElement Property(JsonElement value, string name)
        => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property) ? property : default;

    static string? Text(JsonElement value, string name)
        => Property(value, name) is { ValueKind: JsonValueKind.String } text ? text.GetString() : null;
}
