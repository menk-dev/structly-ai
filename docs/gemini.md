# Gemini

Use the `Structly.AI.Gemini` package for free text and typed structured output
through the [Gemini Developer API](https://aistudio.google.com/api-reference/generate-content).
Use matching versions of the provider, core and optional hosting packages.

## Bring your own key

Register Gemini alongside any other providers. A named task can run on any
registered provider. Omit the client key and default model when each caller
supplies both.

```csharp
using Structly.AI;
using Structly.AI.Gemini;
using Structly.AI.Hosting;

builder.Services.AddStructlyAi(ai =>
{
    ai.ConfigureGeminiProvider();
    ai.AddTask<Answer>("extract", "Extract the requested value.");
});
```

In your request handler, use the authenticated caller's key and selected Gemini
model. The application supplies the key lookup and controls which models callers
can select.

```csharp
var result = await ai.ExecuteTaskAsync<Answer>("Gemini", "extract", new()
{
    Input = input,
    ModelSelection = new() { ModelId = modelId },
    CredentialResolver = Credentials.FromStatic(callerGeminiKey),
}, cancellationToken);
```

The resolver can also retrieve a key asynchronously. Credential precedence is
request, task, then client. A selected resolver that returns no key produces
`CredentialsMissing`. Client settings can also supply `ApiKey` or opt in to
`UseEnvironmentApiKey` for `GEMINI_API_KEY`. Hosting binds settings from
`Structly:Gemini` by default.

The default hosted transport disables redirects because the API key is sent in
the `x-goog-api-key` header. When constructing `GeminiClient` directly or
replacing its hosted HTTP handler, disable automatic redirects on that handler.

```csharp
using var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false })
{
    Timeout = Timeout.InfiniteTimeSpan,
};
var client = new GeminiClient(http, new GeminiOptions
{
    DefaultModel = new() { ModelId = modelId },
    CredentialResolver = Credentials.FromStatic(callerGeminiKey),
});

var text = await client.GenerateTextAsync(new()
{
    Instructions = "Summarize in one sentence.",
    Request = new() { Input = input },
}, cancellationToken);
```

## Supported requests

Use a Gemini model that supports the requested operation. The client accepts
text input or ordered text messages. Leading system and developer messages map
to Gemini's system instruction, and assistant messages map to the model role.
Typed execution sends the Structly-generated JSON schema and validates the
returned JSON locally, including constraints the provider may ignore. Usage
metadata maps Gemini's reported token counts without computing totals:
`promptTokenCount` to `InputTokens`, `candidatesTokenCount` to `OutputTokens`,
`thoughtsTokenCount` to `ReasoningTokens`, `cachedContentTokenCount` to
`CachedInputTokens`, and `totalTokenCount` to `TotalTokens`. Because Gemini
reports `candidatesTokenCount` separately from `thoughtsTokenCount`,
`OutputTokens` excludes `ReasoningTokens`.

This version supports non-streaming generation. Streaming controls, reasoning
controls, and non-text message parts return `InvalidRequest`. The client
implements `IStructuredClient` and `ITextClient`.
