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
            var details = Property(Property(document.RootElement, "error"), "details");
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
        execution.Metadata = execution.Metadata with
        {
            ResponseId = Text(root, "responseId"),
            ResolvedModel = Text(root, "modelVersion"),
            Usage = ReadUsage(Property(root, "usageMetadata"), execution.Warnings),
            RawResponse = request.CaptureRawResponse ? root : null,
        };

        if(IsPromptBlocked(root))
            return execution.CreateFailure<T>(StructuredErrorKind.Refused);

        var candidates = Property(root, "candidates");
        if(candidates.ValueKind != JsonValueKind.Array || candidates.GetArrayLength() != 1)
            return execution.CreateFailure<T>(StructuredErrorKind.InvalidResponse);

        var candidate = candidates[0];
        var summaries = new List<string>();
        var text = ReadParts(Property(Property(candidate, "content"), "parts"), summaries);
        return Finish(text, summaries, Text(candidate, "finishReason"), request, output, execution);
    }

    static StructuredResult<T> Finish<T>(string? text, List<string> summaries, string? finish, StructuredRequest request,
        BoundOutput<T>? output, ProviderExecution execution)
    {
        if(request.IncludeReasoningSummary && summaries.Count != 0)
            execution.Metadata = execution.Metadata with { ReasoningSummary = String.Join("\n", summaries) };

        if(finish is "SAFETY" or "RECITATION" or "BLOCKLIST" or "PROHIBITED_CONTENT" or "SPII" or "LANGUAGE" or
            "ESCALATION" or "PUP_LIMITED_DISABLED" or "IMAGE_SAFETY" or "IMAGE_PROHIBITED_CONTENT" or "IMAGE_RECITATION")
            return execution.CreateFailure<T>(StructuredErrorKind.Refused);

        if(request.CaptureOutputText)
            execution.Metadata = execution.Metadata with { OutputText = text };

        if(finish is "MAX_TOKENS" or "CONTINUATION")
            return execution.CreateFailure<T>(StructuredErrorKind.IncompleteOutput);

        if(finish != "STOP" || String.IsNullOrWhiteSpace(text))
            return execution.CreateFailure<T>(StructuredErrorKind.InvalidResponse);

        return output is null
            ? StructuredResult<T>.Success((T)(object)text, execution.Metadata)
            : output.ReadOutput(text, execution.Metadata);
    }

    static bool IsPromptBlocked(JsonElement root)
        => Text(Property(root, "promptFeedback"), "blockReason") is { Length: > 0 } block && block != "BLOCK_REASON_UNSPECIFIED";

    // Thought parts are summaries when includeThoughts is requested. Each part is one summary entry.
    static string? ReadParts(JsonElement parts, List<string> summaries)
    {
        if(parts.ValueKind != JsonValueKind.Array)
            return null;

        var text = new StringBuilder();
        foreach(var part in parts.EnumerateArray())
        {
            if(IsThought(part))
            {
                if(Text(part, "text") is { Length: > 0 } summary)
                    summaries.Add(summary);

                continue;
            }

            if(IsThoughtSignaturePart(part))
                continue;

            if(Text(part, "text") is not { } value)
                return null;

            text.Append(value);
        }

        return text.ToString();
    }

    static bool IsThought(JsonElement part) => Property(part, "thought").ValueKind == JsonValueKind.True;

    static bool IsThoughtSignaturePart(JsonElement part)
    {
        if(part.ValueKind != JsonValueKind.Object || Text(part, "thoughtSignature") is not { Length: > 0 })
            return false;

        foreach(var property in part.EnumerateObject())
            if(property.Name is not ("thoughtSignature" or "thought" or "partMetadata"))
                return false;

        return Property(part, "thought").ValueKind is JsonValueKind.Undefined or JsonValueKind.False;
    }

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
            InputTokens = ReadCount("promptTokenCount"),
            OutputTokens = ReadCount("candidatesTokenCount"),
            TotalTokens = ReadCount("totalTokenCount"),
            CachedInputTokens = ReadCount("cachedContentTokenCount"),
            ReasoningTokens = ReadCount("thoughtsTokenCount"),
        };
        return result is { InputTokens: null, OutputTokens: null, TotalTokens: null, CachedInputTokens: null, ReasoningTokens: null }
            ? null : result;
    }

    static JsonElement Property(JsonElement value, string name)
        => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property) ? property : default;

    static string? Text(JsonElement value, string name)
        => Property(value, name) is { ValueKind: JsonValueKind.String } text ? text.GetString() : null;
}
