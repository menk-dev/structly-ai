using Structly.AI.Providers;
using System.Text.Json;

namespace Structly.AI.OpenAI;

public sealed partial class OpenAiClient
{
    async Task<JsonDocument> ReadEvents(Stream stream, StructuredRequest request, ProviderExecution execution)
    {
        var idle = request.InactivityTimeout ?? _options.InactivityTimeout;
        JsonDocument? terminal = null;
        await SseStreamReader.ReadAsync(stream, execution, idle, _options.MaxResponseBytes, async (eventName, frameData) =>
        {
            using var document = JsonDocument.Parse(frameData);
            var root = document.RootElement;
            var type = Text(root, "type");
            if(String.IsNullOrWhiteSpace(type) || eventName is not null && eventName != type)
                throw new JsonException("Invalid event type.");

            if(type is "response.created" or "response.in_progress")
            {
                var envelope = Property(root, "response");
                if(envelope.ValueKind != JsonValueKind.Object)
                    throw new JsonException("Invalid response event.");

                execution.Metadata = execution.Metadata with
                {
                    ResponseId = Text(envelope, "id") ?? execution.Metadata.ResponseId,
                    ResolvedModel = Text(envelope, "model") ?? execution.Metadata.ResolvedModel,
                };
            }
            else if(type is "response.completed" or "response.incomplete" or "response.failed")
            {
                var envelope = Property(root, "response");
                if(Text(envelope, "status") != type[9..])
                    throw new JsonException("Invalid terminal status.");

                terminal = JsonDocument.Parse(envelope.GetRawText());
                return true;
            }
            else if(type is "response.output_text.delta" or "response.reasoning_summary_text.delta")
            {
                var delta = Text(root, "delta");
                var outputIndex = Property(root, "output_index");
                if(delta is null || outputIndex.ValueKind != JsonValueKind.Number || !outputIndex.TryGetInt32(out var output) || output < 0)
                    throw new JsonException("Invalid delta.");

                int? summary = null;
                if(type == "response.reasoning_summary_text.delta")
                {
                    var summaryIndex = Property(root, "summary_index");
                    if(summaryIndex.ValueKind != JsonValueKind.Number || !summaryIndex.TryGetInt32(out var part) || part < 0)
                        throw new JsonException("Invalid summary index.");

                    summary = part;
                    if(!request.IncludeReasoningSummary)
                        return false;
                }

                await execution.Progress(new()
                {
                    Kind = summary is null ? StructuredProgressKind.OutputTextDelta : StructuredProgressKind.ReasoningSummaryDelta,
                    TextDelta = delta,
                    OutputIndex = output,
                    SummaryIndex = summary,
                    ResponseId = execution.Metadata.ResponseId,
                    ModelId = execution.Metadata.ResolvedModel,
                }).ConfigureAwait(false);
            }
            else if(type == "error")
                throw new JsonException("Stream error without terminal response.");

            // Ancillary and unknown events, including raw reasoning, are never exposed.
            return false;
        }).ConfigureAwait(false);

        return terminal ?? throw new JsonException("Missing terminal event.");
    }
}
