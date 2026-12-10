namespace Structly.AI.Gemini;

public sealed partial class GeminiClient
{
    static Dictionary<string, object> CreatePayload<T>(StructuredRequest request, ReasoningEffort? effort, string? instructions, BoundOutput<T>? output)
    {
        if((request.Input is null) == (request.Messages is null))
            throw new ArgumentException("Select text input or messages.");

        var contents = new List<object>();
        var systemParts = new List<object>();
        if(instructions is not null)
            systemParts.Add(new { text = instructions });

        if(output?.Guidance is { } guidance)
            systemParts.Add(new { text = guidance });

        if(request.Input is { } input)
        {
            if(String.IsNullOrWhiteSpace(input))
                throw new ArgumentException("Input must be nonblank.");

            contents.Add(new { role = "user", parts = new[] { new { text = input } } });
        }
        else
        {
            foreach(var message in request.Messages!)
            {
                if(message?.Content is null || message.Content.Count == 0)
                    throw new ArgumentException("Messages must have content.");

                var parts = new List<object>();
                foreach(var part in message.Content)
                {
                    if(part is not TextPart { CacheBreakpoint: false } text || String.IsNullOrWhiteSpace(text.Text))
                        throw new ArgumentException("Gemini generation accepts nonblank text parts.");

                    parts.Add(new { text = text.Text });
                }

                switch(message.Role)
                {
                    case MessageRole.System or MessageRole.Developer when contents.Count == 0:
                        systemParts.AddRange(parts);
                        break;
                    case MessageRole.User or MessageRole.Assistant:
                        contents.Add(new { role = message.Role == MessageRole.User ? "user" : "model", parts });
                        break;
                    default:
                        throw new ArgumentException("System and developer messages must precede conversation turns.");
                }
            }
        }

        if(contents.Count == 0)
            throw new ArgumentException("Provide at least one conversation turn.");

        var payload = new Dictionary<string, object> { ["contents"] = contents };
        if(systemParts.Count != 0)
            payload["systemInstruction"] = new { parts = systemParts };

        var generationConfig = new Dictionary<string, object>();
        if(request.MaxOutputTokens is { } maxTokens)
            generationConfig["maxOutputTokens"] = maxTokens;

        if(effort is not null || request.IncludeReasoningSummary)
        {
            var thinking = new Dictionary<string, object>();
            if(effort is { } level)
                thinking["thinkingLevel"] = level.ToString().ToLowerInvariant();

            if(request.IncludeReasoningSummary)
                thinking["includeThoughts"] = true;

            generationConfig["thinkingConfig"] = thinking;
        }

        if(output is not null)
        {
            generationConfig["responseMimeType"] = "application/json";
            generationConfig["responseJsonSchema"] = output.CreateSchema();
        }

        if(generationConfig.Count != 0)
            payload["generationConfig"] = generationConfig;

        return payload;
    }
}
