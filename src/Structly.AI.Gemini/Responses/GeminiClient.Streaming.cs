using Structly.AI.Providers;
using System.Text;
using System.Text.Json;

namespace Structly.AI.Gemini;

public sealed partial class GeminiClient
{
    // Interactions streams typed events: step.start opens an indexed step, step.delta appends to it and
    // interaction.completed carries the terminal status. A trailing [DONE] frame may follow.
    async Task<StructuredResult<T>> ReadStream<T>(HttpResponseMessage response, StructuredRequest request,
        BoundOutput<T>? output, ProviderExecution execution)
    {
        var text = new StringBuilder();
        var steps = new Dictionary<int, string>();
        var summaries = new List<StringBuilder>();
        var summarySlots = new Dictionary<int, int>();
        string? status = null;
        var completed = false;
        await Progress(StructuredProgressKind.Started).ConfigureAwait(false);
        await using var source = await execution.Await(response.Content.ReadAsStreamAsync(execution.Token), stream => stream.Dispose()).ConfigureAwait(false);
        await SseStreamReader.ReadAsync(source, execution, request.InactivityTimeout ?? _inactivityTimeout, _maxResponseBytes, async (eventName, frame) =>
        {
            if(frame == "[DONE]")
                return true;

            using var document = JsonDocument.Parse(frame);
            var root = document.RootElement;
            var type = Text(root, "event_type");
            if(String.IsNullOrWhiteSpace(type) || eventName is not null && eventName != type)
                throw new JsonException("Invalid event type.");

            switch(type)
            {
                case "interaction.created":
                    var created = Property(root, "interaction");
                    ReadIdentity(created, execution);
                    status = Text(created, "status") ?? status;
                    break;
                case "interaction.status_update":
                    status = Text(root, "status") ?? status;
                    execution.Metadata = execution.Metadata with { Usage = ReadUsage(Property(root, "usage"), execution.Warnings) ?? execution.Metadata.Usage };
                    break;
                case "step.start":
                    var index = Index(root);
                    var step = Property(root, "step");
                    var stepType = Text(step, "type");
                    if(stepType is not ("model_output" or "thought") || !steps.TryAdd(index, stepType))
                        throw new JsonException("Unsupported step.");

                    foreach(var part in Content(Property(step, stepType == "thought" ? "summary" : "content")))
                        await Append(index, stepType, PartText(part)).ConfigureAwait(false);

                    break;
                case "step.delta":
                    index = Index(root);
                    var delta = Property(root, "delta");
                    if(!steps.TryGetValue(index, out stepType))
                        throw new JsonException("Delta for unknown step.");

                    switch(Text(delta, "type"))
                    {
                        case "text" when stepType == "model_output":
                            await Append(index, stepType, Text(delta, "text") ?? throw new JsonException("Missing text.")).ConfigureAwait(false);
                            break;
                        case "thought_summary" when stepType == "thought":
                            await Append(index, stepType, PartText(Property(delta, "content"))).ConfigureAwait(false);
                            break;
                        case "thought_signature" or "text_annotation_delta":
                            break;
                        default:
                            throw new JsonException("Unsupported delta.");
                    }

                    break;
                case "step.stop":
                    execution.Metadata = execution.Metadata with { Usage = ReadUsage(Property(root, "usage"), execution.Warnings) ?? execution.Metadata.Usage };
                    break;
                case "interaction.completed":
                    var interaction = Property(root, "interaction");
                    ReadIdentity(interaction, execution);
                    status = Text(interaction, "status") ?? status;
                    completed = true;
                    return true;
                case "error":
                    throw new JsonException("Stream error.");
            }

            // Unknown event types are ignored; unsupported step content fails above.
            return false;
        }).ConfigureAwait(false);

        if(!completed)
            return execution.CreateFailure<T>(StructuredErrorKind.InvalidResponse);

        var result = Finish(text.ToString(), summaries.Select(x => x.ToString().TrimEnd()).Where(x => x.Length != 0).ToList(), status, request, output, execution);
        await Progress(StructuredProgressKind.Completed).ConfigureAwait(false);
        return result;

        // Each thought step is one summary entry. Entries are numbered when their first text arrives.
        async ValueTask Append(int index, string stepType, string fragment)
        {
            if(fragment.Length == 0)
                return;

            if(stepType == "model_output")
            {
                text.Append(fragment);
                await Progress(StructuredProgressKind.OutputTextDelta, fragment, index).ConfigureAwait(false);
                return;
            }

            if(!summarySlots.TryGetValue(index, out var slot))
            {
                slot = summaries.Count;
                summarySlots[index] = slot;
                summaries.Add(new());
            }

            summaries[slot].Append(fragment);
            if(request.IncludeReasoningSummary)
                await Progress(StructuredProgressKind.ReasoningSummaryDelta, fragment, index, slot).ConfigureAwait(false);
        }

        ValueTask Progress(StructuredProgressKind kind, string? fragment = null, int? outputIndex = null, int? summaryIndex = null)
            => execution.Progress(new()
            {
                Kind = kind,
                TextDelta = fragment,
                OutputIndex = outputIndex,
                SummaryIndex = summaryIndex,
                ResponseId = execution.Metadata.ResponseId,
                ModelId = execution.Metadata.ResolvedModel,
            });
    }

    static int Index(JsonElement root)
        => Property(root, "index") is { ValueKind: JsonValueKind.Number } index && index.TryGetInt32(out var value) && value >= 0
            ? value : throw new JsonException("Invalid step index.");
}
