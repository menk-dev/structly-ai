# Gemini

Use the `Structly.AI.Gemini` package for free text and typed structured output
through the Gemini Developer API
[Interactions endpoint](https://aistudio.google.com/api-reference/interactions-api/create-interaction?api-version=v1)
(`POST /v1/interactions`).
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
text input or ordered text messages. Leading system and developer messages are
joined with blank lines into `system_instruction`. User and assistant messages
map to `user_input` and `model_output` steps in `input`, so the client sends the
full history on every call. Typed execution sends the Structly-generated JSON
schema in `response_format.schema` and validates the returned JSON locally,
including constraints the provider may ignore.

Single calls set `store: false`. Interactions stores requests and responses by
default, and single calls do not continue a stored interaction, so they opt out.
Conversations store interactions; see [Conversations](#conversations).

The response `status` determines the result. `completed` with nonblank text
succeeds, `incomplete` returns `IncompleteOutput`, and `failed` returns
`ProviderRejected`. Other statuses, steps other than `model_output` and
`thought`, and non-text content return `InvalidResponse`. Interactions does not
document a finish reason or safety block signal, so this client does not report
`Refused`; a blocked request surfaces as an HTTP error or a `failed` interaction.
Provider error messages are not copied into results.

Usage metadata maps reported token counts without computing totals:
`total_input_tokens` to `InputTokens`, `total_output_tokens` to `OutputTokens`,
`total_thought_tokens` to `ReasoningTokens`, `total_cached_tokens` to
`CachedInputTokens`, and `total_tokens` to `TotalTokens`. Gemini reports thought
tokens separately, so `OutputTokens` excludes `ReasoningTokens`. Interactions
returns no `id` when `store` is false, so `Metadata.ResponseId` is null for single
calls.

Non-text message parts return `InvalidRequest`. The client implements
`IStructuredClient`, `ITextClient` and `IConversationClient`.

## Conversations

`CreateConversation` and `CreateTextConversation` return typed and free-text
conversations. See [Bound output and conversations](conversations.md) for the shared
contract.

Every conversation turn sends `store: true`, and every turn after the first sends
`previous_interaction_id` with the interaction ID of the branch's last successful
turn. Gemini restores only the inputs and outputs of earlier turns. The client sends
`system_instruction`, `generation_config` and `response_format` again on every turn,
so instructions, model, reasoning settings and output schema can change between
turns through `ChangeConfiguration`, `ChangeOutput` and `ChangeToText`. When a turn
uses a different model, that model must accept the output modalities of the earlier
turns as input.

Turns accept only user messages. A successful response without an interaction ID
returns `InvalidResponse` and leaves the branch position unchanged. Failed turns can
still be stored and billed.

Gemini retains stored interactions for 55 days on the paid tier and 1 day on the
free tier; paid projects can set a shorter period in AI Studio. A turn that
references a deleted or expired interaction fails; Google does not document the error.
The client does not retry or restart the conversation.

## Streaming, reasoning and summaries

```csharp
var result = await client.ExecuteAsync(task, new StructuredRequest
{
    Input = input,
    Stream = true,
    InactivityTimeout = TimeSpan.FromSeconds(15),
    IncludeReasoningSummary = true,
    ModelSelection = new() { ModelId = modelId, ReasoningEffort = ReasoningEffort.High },
    Progress = (item, token) => DisplayAsync(item, token),
}, cancellationToken);
var summary = result.Metadata.ReasoningSummary;
```

`DisplayAsync` is an application callback. `ReasoningEffort` maps to
`generation_config.thinking_level` as `low`, `medium` or `high`, on requests and
named profiles. Model support for each level is provider-specific.

`IncludeReasoningSummary` sets `generation_config.thinking_summaries` to `auto`.
Gemini returns thought summaries in `thought` steps. Each thought step becomes
one summary entry with trailing whitespace removed, and entries are joined with newlines in
`Metadata.ReasoningSummary`. When summaries are not requested, thought steps are
excluded from output, metadata and progress. Thought signatures are ignored.

`Stream=true` sets `stream: true` on the same endpoint. The client reads
`interaction.created`, `step.start`, `step.delta`, `step.stop`,
`interaction.status_update` and `interaction.completed` events, and ignores
unknown event types and a trailing `[DONE]` frame. Progress reports `Started`,
then `ReasoningSummaryDelta` and `OutputTextDelta` fragments, then `Completed`
after output validation. `OutputIndex` is the step index and `SummaryIndex`
identifies the summary entry. The stream must deliver `interaction.completed`
before it closes. `error` events, deltas for unknown steps and unsupported step or
delta types return `InvalidResponse`. Usage is read from the latest event that
reports it. Streaming rejects `CaptureRawResponse` because the protocol supplies
events rather than one final envelope.

`GeminiOptions.InactivityTimeout` applies only to streaming; per-call settings
override it. `MaxResponseBytes` limits all SSE bytes in a streamed response.
`BaseAddress` defaults to `https://generativelanguage.googleapis.com/v1/`; set it
to the `v1beta/` directory to use the beta API.
