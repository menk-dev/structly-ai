using Structly.AI.Providers;
using System.Text;
using System.Text.Json;

namespace Structly.AI.Gemini;

public sealed partial class GeminiClient
{
    // streamGenerateContent with alt=sse sends one GenerateContentResponse per frame and closes the stream
    // without a sentinel. The candidate's finishReason marks the terminal chunk; later chunks may carry usage only.
    async Task<StructuredResult<T>> ReadStream<T>(HttpResponseMessage response, StructuredRequest request,
        BoundOutput<T>? output, ProviderExecution execution)
    {
        var text = new StringBuilder();
        var summaries = new List<string>();
        var summary = new StringBuilder();
        string? finish = null;
        var blocked = false;
        await Progress(StructuredProgressKind.Started).ConfigureAwait(false);
        await using var source = await execution.Await(response.Content.ReadAsStreamAsync(execution.Token), stream => stream.Dispose()).ConfigureAwait(false);
        await SseStreamReader.ReadAsync(source, execution, request.InactivityTimeout ?? _inactivityTimeout, _maxResponseBytes, async (_, frame) =>
        {
            using var document = JsonDocument.Parse(frame);
            var root = document.RootElement;
            if(root.ValueKind != JsonValueKind.Object || Property(root, "error").ValueKind != JsonValueKind.Undefined)
                throw new JsonException("Stream error.");

            execution.Metadata = execution.Metadata with
            {
                ResponseId = Text(root, "responseId") ?? execution.Metadata.ResponseId,
                ResolvedModel = Text(root, "modelVersion") ?? execution.Metadata.ResolvedModel,
                Usage = ReadUsage(Property(root, "usageMetadata"), execution.Warnings) ?? execution.Metadata.Usage,
            };

            if(IsPromptBlocked(root))
            {
                blocked = true;
                return true;
            }

            var candidates = Property(root, "candidates");
            if(candidates.ValueKind == JsonValueKind.Undefined)
                return false;

            if(candidates.ValueKind != JsonValueKind.Array || candidates.GetArrayLength() != 1)
                throw new JsonException("Unexpected candidate count.");

            var candidate = candidates[0];
            var parts = Property(Property(candidate, "content"), "parts");
            if(parts.ValueKind == JsonValueKind.Array && parts.GetArrayLength() != 0)
            {
                if(finish is not null)
                    throw new JsonException("Content after finish reason.");

                foreach(var part in parts.EnumerateArray())
                {
                    if(IsThought(part))
                    {
                        if(Text(part, "text") is not { Length: > 0 } thought)
                            continue;

                        summary.Append(thought);
                        if(request.IncludeReasoningSummary)
                            await Progress(StructuredProgressKind.ReasoningSummaryDelta, thought, summaries.Count).ConfigureAwait(false);

                        continue;
                    }

                    if(IsThoughtSignaturePart(part))
                        continue;

                    var fragment = Text(part, "text") ?? throw new JsonException("Unsupported part.");
                    CompleteSummary();
                    text.Append(fragment);
                    if(fragment.Length != 0)
                        await Progress(StructuredProgressKind.OutputTextDelta, fragment).ConfigureAwait(false);
                }
            }

            finish = Text(candidate, "finishReason") ?? finish;
            return false;
        }).ConfigureAwait(false);

        CompleteSummary();
        if(blocked)
            return execution.CreateFailure<T>(StructuredErrorKind.Refused);

        if(finish is null)
            return execution.CreateFailure<T>(StructuredErrorKind.InvalidResponse);

        var result = Finish(text.ToString(), summaries, finish, request, output, execution);
        await Progress(StructuredProgressKind.Completed).ConfigureAwait(false);
        return result;

        // Contiguous thought fragments form one summary entry; output text ends the entry.
        void CompleteSummary()
        {
            if(summary.Length == 0)
                return;

            summaries.Add(summary.ToString());
            summary.Clear();
        }

        ValueTask Progress(StructuredProgressKind kind, string? fragment = null, int? summaryIndex = null)
            => execution.Progress(new()
            {
                Kind = kind,
                TextDelta = fragment,
                OutputIndex = fragment is null ? null : 0,
                SummaryIndex = summaryIndex,
                ResponseId = execution.Metadata.ResponseId,
                ModelId = execution.Metadata.ResolvedModel,
            });
    }
}
