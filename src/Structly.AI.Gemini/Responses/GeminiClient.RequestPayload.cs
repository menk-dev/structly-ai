namespace Structly.AI.Gemini;

public sealed partial class GeminiClient
{
    // Interactions stores requests and responses unless store=false. Single calls (null continuation) opt out of
    // server-side storage. Conversation turns store the interaction and continue the previous one when present.
    // previous_interaction_id restores only inputs and outputs, so instructions and generation settings are sent every turn.
    static Dictionary<string, object> CreatePayload<T>(StructuredRequest request, string model, ReasoningEffort? effort,
        string? instructions, BoundOutput<T>? output, GeminiContinuation? continuation)
    {
        if((request.Input is null) == (request.Messages is null))
            throw new ArgumentException("Select text input or messages.");

        var input = new List<object>();
        var system = new List<string>();
        if(instructions is not null)
            system.Add(instructions);

        if(output?.Guidance is { } guidance)
            system.Add(guidance);

        if(request.Input is { } text)
        {
            if(String.IsNullOrWhiteSpace(text))
                throw new ArgumentException("Input must be nonblank.");

            input.Add(new { type = "user_input", content = new[] { new { type = "text", text } } });
        }
        else
        {
            foreach(var message in request.Messages!)
            {
                if(message?.Content is null || message.Content.Count == 0)
                    throw new ArgumentException("Messages must have content.");

                var parts = new List<string>();
                foreach(var part in message.Content)
                {
                    if(part is not TextPart { CacheBreakpoint: false } textPart || String.IsNullOrWhiteSpace(textPart.Text))
                        throw new ArgumentException("Gemini generation accepts nonblank text parts.");

                    parts.Add(textPart.Text);
                }

                switch(message.Role)
                {
                    case MessageRole.System or MessageRole.Developer when input.Count == 0:
                        system.AddRange(parts);
                        break;
                    case MessageRole.User or MessageRole.Assistant:
                        input.Add(new
                        {
                            type = message.Role == MessageRole.User ? "user_input" : "model_output",
                            content = parts.Select(x => new { type = "text", text = x }).ToArray(),
                        });
                        break;
                    default:
                        throw new ArgumentException("System and developer messages must precede conversation turns.");
                }
            }
        }

        if(input.Count == 0)
            throw new ArgumentException("Provide at least one conversation turn.");

        var payload = new Dictionary<string, object> { ["model"] = model, ["input"] = input, ["store"] = continuation is not null };
        if(continuation?.PreviousInteractionId is { } previous)
            payload["previous_interaction_id"] = previous;

        if(system.Count != 0)
            payload["system_instruction"] = String.Join("\n\n", system);

        if(request.Stream)
            payload["stream"] = true;

        var generationConfig = new Dictionary<string, object>();
        if(request.MaxOutputTokens is { } maxTokens)
            generationConfig["max_output_tokens"] = maxTokens;

        if(effort is { } level)
            generationConfig["thinking_level"] = level.ToString().ToLowerInvariant();

        if(request.IncludeReasoningSummary)
            generationConfig["thinking_summaries"] = "auto";

        if(generationConfig.Count != 0)
            payload["generation_config"] = generationConfig;

        if(output is not null)
            payload["response_format"] = new { type = "text", mime_type = "application/json", schema = output.CreateSchema() };

        return payload;
    }
}
