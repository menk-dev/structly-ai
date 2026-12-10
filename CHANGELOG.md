# Changelog

## 0.15.0

- Add free-text conversations: `IConversationClient.CreateTextConversation` returns a `TextConversation` whose turns return `StructuredResult<string>`. Implemented by the OpenAI, Mistral and Gemini clients with the same provider storage and continuation as typed conversations.
- Add `TextConversation.ChangeOutput` and `StructuredConversation<T>.ChangeToText` to branch between free-text and typed turns at the current position.
- Implement `IConversationClient` in `GeminiClient`. Conversation turns send `store: true` and continue the branch's last successful interaction with `previous_interaction_id`; instructions, generation settings and the output schema are sent on every turn. Single calls still send `store: false`.
- **Breaking:** add `CreateTextConversation` to `IConversationClient` and the abstract `ExecuteText` method to `ConversationBackend`. Custom implementations must implement both.

## 0.14.0

- **Breaking:** `Structly.AI.Gemini` now uses the generally available Interactions API (`POST /v1/interactions`) instead of `generateContent`. `GeminiOptions.BaseAddress` defaults to `https://generativelanguage.googleapis.com/v1/`. Every request sets `store: false`, so Gemini does not keep requests or responses.
- Support `ReasoningEffort` (`generation_config.thinking_level`), `IncludeReasoningSummary` (`thinking_summaries: auto`, exposed in `Metadata.ReasoningSummary` and `ReasoningSummaryDelta` progress) and `Stream` (Interactions SSE events) for Gemini. Add `GeminiOptions.InactivityTimeout` for streaming calls. Named Gemini profiles accept reasoning effort.
- Classify Gemini results by interaction status: `incomplete` returns `IncompleteOutput` and `failed` returns `ProviderRejected`. **Breaking:** Interactions documents no finish reason or safety block signal, so Gemini no longer reports `Refused`. Invalid API keys wrapped in an array error body return `Authentication`.
- **Breaking:** `ResponseEnvelopes.CompleteFromRequest` reads Gemini schemas from `response_format.schema` and no longer recognizes `generateContent` request bodies.
- Document how each provider maps `ReasoningEffort`, `IncludeReasoningSummary` and `Stream`. Mistral continues to reject reasoning summaries because its thinking chunks are raw traces.

## 0.13.0

- Add `Structly.AI.Gemini`, a BYOK `IStructuredClient` and `ITextClient` for the Gemini Developer API `generateContent` endpoint with named model profiles, `responseJsonSchema` structured output, HTTPS-only base addresses and disabled automatic redirects on the hosted transport.
- Support multiple providers in `AiProviderBuilder` and `StructlyAiBuilder` with `UseDefaultProvider`, per-provider HTTP client configuration, usage observers, keyed `IStructuredClient` registrations and provider-selecting `StructlyAi.ExecuteAsync` / `ExecuteTaskAsync` overloads.
- Make `DefaultModel` optional on `OpenAiClientOptions`, `OpenAiOptions` and `MistralOptions`; requests without a model return `InvalidRequest` before credential resolution.
- Add shared `ITextClient`, `IConversationClient`, `IEmbeddingClient` and `IImageClient` interfaces, implemented by the OpenAI and Mistral clients.
- Move batch contracts and shared provider runtime types into `Structly.AI`, and add `CaptureRawResponse` and `CaptureOutputText` to `StructuredRequest`.
- **Breaking:** `Structly.AI.Testing` no longer depends on `Structly.AI.OpenAI`. Replace `OpenAiTestFixture` with `ProviderTestFixture<TClient>` / `ProviderTestFixture.Create(...)`. `ResponseEnvelopes.CompleteFromSchema(...)` is new, and `CompleteFromRequest(...)` reads schemas from Responses, Chat Completions and Gemini requests.
- Require .NET SDK 10.0.405 and update Microsoft.Extensions packages to 11.0.1.

## 0.12.0

- Add SSE response and delta builders, reasoning-summary envelopes, and automatic streaming responses for queued OpenAI test fixture requests.
- Report a content-type diagnostic when a streamed OpenAI request receives a successful response without `text/event-stream`.
- Document request record copying and offline streaming test behavior.

## 0.11.1

- Report missing or blank effective instructions as `$.instructions` / `InstructionsRequired` for OpenAI typed execution and prewarming and Mistral typed execution.
- Clarify the task-or-request instruction requirement in XML API documentation while preserving instruction-free local contract operations.

## 0.11.0

- Add `DecisionSet<TAnswer>` and `AskEach` for runtime predicate, choice and score questions alongside fixed DTO answers.
- Support immutable LINQ enumeration in task question order, exact string-key lookup and complete-response validation for dynamic question collections.

## 0.10.0

- Add OpenAI Decisions with reusable typed tasks, contextual question instructions, enum descriptions, finite custom choices, predicate probabilities and rubric scores.
- Return complete typed decision contracts with immutable distributions, validate answers locally and retain accounting on refusal or invalid output. Add separate decision model defaults/profiles and an offline routing example.

## 0.9.0

- Default ordinary OpenAI responses to provider storage, preserving provider-side response inspection and logs. Add `OpenAiClientOptions.Store` and hosted `Structly:OpenAI:Store` settings to disable storage by default.
- Breaking: change `OpenAiResponseOptions.Store` to `bool?`; null inherits the client setting and explicit true/false overrides it per request, including response batch items. OpenAI conversations always store responses; prewarming always disables storage.
- Breaking: make Mistral `CreateConversation` use the beta provider-stored Conversations API and remove `CreateStoredConversation`. Continue from the last successful entry, preserve independent branches, and replay successful history when configuration changes.
- Expand Mistral support with streaming and progress, image inputs, reasoning effort, prompt cache keys, embeddings, image generation, file operations, and typed response and embedding batches.
- Preserve Mistral conversation and entry IDs, reported token usage, and signed thinking content across conversation transitions. Add offline consumer and package validation for the expanded provider APIs.

## 0.8.0

- Support opt-in OpenAI reasoning summaries without streaming, including conversation turns.
- Expose final summary text through `StructuredMetadata.ReasoningSummary` for buffered and streaming responses, retaining it on output validation and provider status failures.
- Default GPT model IDs with numeric major versions of 6 or later to modern cache controls, while preserving explicit application compatibility overrides.

## 0.7.0

- Add the independent Structly.AI.Mistral package for non-streaming typed output, text responses and hosting registration.
- Breaking: move OpenAI clients and provider options into `Structly.AI.OpenAI`; applications using OpenAI must reference that package.
- Make hosting provider-independent and select providers through `ConfigureOpenAiProvider` or `ConfigureMistralProvider`, retaining scoped usage observers.
- Make the testing package depend on the extracted OpenAI package.

## 0.6.0

- Breaking: batch imports return `BatchImportResult<T>` with ordered item wrappers exposing nonblank custom IDs and each item result.
- Add per-model reported batch usage sums with per-field coverage, including usage from failed output processing and nonfatal overflow warnings.
- Add `.AddUsageObserver<TObserver>()` in Hosting with a separate async DI scope per notification and request/import observer overrides.
- Add request-schema completion and asynchronous offline responders to the testing fixture, with construction-time client options and queued-response precedence.
- Add coarse error categories, safe error summaries and exception mapping to simplify consumer failure handling.
- Add image parts constructed from supported byte signatures.

## 0.5.0

- Add optional typed task references for hosting registration and execution; named string APIs remain available.
- Add validated task execution defaults for total timeout, streaming inactivity timeout and output-token limits, with per-call overrides.
- Add nullable flow annotations and `TryGetValue` to structured results.

- Add instruction-only task creation and text-input execution overloads for tasks and bound output.
- Add a disposable OpenAiTestFixture with queued envelopes, request snapshots and unused-response counts.
- Add reusable named AI tasks through `StructlyAi` in the hosting package.
- Add bound output contracts and typed conversations with independent output and configuration branches.
- Reorganize user guides and clarify runnable examples.

## 0.4.0

- Add validated examples, optional task instructions, vocabulary ordering, timeout budgets, missing-credential classification and direct usage-event accounting fields.
- Add callback hosting configuration and opt-in environment credentials; supply exact GPT-6 cache defaults.
- Add batch files, lifecycle operations, prepared embedding/typed Responses batches and manifest-based streaming result imports.
- Add Structly.AI.Testing envelope builders and explicit example completion.
- Breaking: missing credentials now return CredentialsMissing; typed execution still requires effective instructions.

## 0.3.0

- Supports default built-in string-enum converter attributes on enum types and properties.
- Preserves declaration order for properties and enum entries, with `JsonPropertyOrder`
  taking precedence for properties.
- Includes schema names in typed result and usage metadata.
- Treats explicitly null OpenAI request options as defaults and supports per-request
  instructions, including typed prewarming.
- Clarifies description attributes and developer-message instructions in the documentation.

## 0.2.0

- Adds `Structly.AI.Hosting` for ASP.NET Core and Generic Host. It registers `OpenAiClient`
  with dependency injection, reads settings from configuration, validates them at startup,
  and manages HTTP handlers through `IHttpClientFactory`.
- Rewrites the user and maintainer guides in plain language and documents installation
  of both packages.
- Updates GitHub Actions and enables automatic merging for Dependabot patch and minor
  updates after CI passes. Major and Roslyn updates still require review.

## 0.1.0

- First .NET 10 release. Supports typed and free-text OpenAI output, schema validation,
  streaming, text and image input, follow-up requests, and dynamic vocabularies.
- Includes timeouts, token usage callbacks, cache settings, embeddings and image generation.
- Includes a schema analyzer, user guides and an example that runs without provider calls.
