namespace Structly.AI.Gemini;

public sealed partial class GeminiClient
{
    // Marks a stored conversation turn; PreviousInteractionId is null on the first turn.
    sealed record GeminiContinuation(string? PreviousInteractionId);

    /// <summary>Creates a conversation that stores interactions at Gemini, without resolving credentials or sending HTTP.</summary>
    public StructuredConversation<T> CreateConversation<T>(StructuredTask<T> task, ConversationOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(task);
        return CreateConversation(task.BindOutput(), options);
    }

    /// <summary>Creates a conversation that stores interactions at Gemini and continues them with
    /// <c>previous_interaction_id</c>, without resolving credentials or sending HTTP.</summary>
    public StructuredConversation<T> CreateConversation<T>(BoundOutput<T> output, ConversationOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(output);
        var backend = new GeminiConversationBackend(this, output.Task.CredentialResolver, output.Task.ExecutionDefaults);
        var configuration = backend.Resolve(new()
        {
            Instructions = options?.Instructions ?? output.Task.Instructions!,
            ModelSelection = options?.ModelSelection ?? output.Task.ModelSelection ?? _defaultModel
                ?? throw new ArgumentException("Conversation instructions and model selection are required."),
            IncludeReasoningSummary = options?.IncludeReasoningSummary ?? false,
        });
        return new(output, configuration, backend);
    }

    /// <summary>Creates a free-text conversation that stores interactions at Gemini, without resolving credentials or sending HTTP.</summary>
    public TextConversation CreateTextConversation(ConversationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var backend = new GeminiConversationBackend(this, null, new());
        var configuration = backend.Resolve(new()
        {
            Instructions = options.Instructions!,
            ModelSelection = options.ModelSelection ?? _defaultModel
                ?? throw new ArgumentException("Conversation instructions and model selection are required."),
            IncludeReasoningSummary = options.IncludeReasoningSummary,
        });
        return new(configuration, backend);
    }

    sealed class GeminiConversationBackend(GeminiClient client, Func<CancellationToken, ValueTask<string?>>? credentials,
        TaskExecutionDefaults defaults) : ConversationBackend
    {
        string? _previousInteractionId;

        public override ConversationConfiguration Resolve(ConversationConfiguration configuration)
        {
            if(String.IsNullOrWhiteSpace(configuration.Instructions) || configuration.ModelSelection is null)
                throw new ArgumentException("Conversation instructions and model selection are required.");

            return configuration with { ModelSelection = client.SelectModel(configuration.ModelSelection) };
        }

        public override ConversationBackend Branch()
            => new GeminiConversationBackend(client, credentials, defaults) { _previousInteractionId = _previousInteractionId };

        public override Task<StructuredResult<T>> Execute<T>(BoundOutput<T> output, ConversationConfiguration configuration,
            ConversationRequest request, CancellationToken cancellationToken)
            => Turn(configuration, request, output.SchemaName, () => output, cancellationToken);

        public override Task<StructuredResult<string>> ExecuteText(ConversationConfiguration configuration, ConversationRequest request,
            CancellationToken cancellationToken)
            => Turn<string>(configuration, request, null, null, cancellationToken);

        async Task<StructuredResult<T>> Turn<T>(ConversationConfiguration configuration, ConversationRequest request, string? schemaName,
            Func<BoundOutput<T>>? bind, CancellationToken cancellationToken)
        {
            var controls = defaults.Apply(new StructuredRequest
            {
                Input = request.Input,
                Messages = request.Messages?.Select(x => x is null ? null! : x with { Content = x.Content?.ToArray()! }).ToArray(),
                Instructions = configuration.Instructions,
                ModelSelection = configuration.ModelSelection,
                IncludeReasoningSummary = configuration.IncludeReasoningSummary,
                Stream = request.Stream,
                Progress = request.Progress,
                InactivityTimeout = request.InactivityTimeout,
                TotalTimeout = request.TotalTimeout,
                MaxOutputTokens = request.MaxOutputTokens,
                CredentialResolver = request.CredentialResolver,
                UsageObserver = request.UsageObserver,
                CorrelationId = request.CorrelationId,
            });
            var result = await client.Run(controls, null, credentials, schemaName, configuration.Instructions, bind,
                isBound: bind is not null, new GeminiContinuation(_previousInteractionId), cancellationToken).ConfigureAwait(false);
            if(result.IsSuccess)
                _previousInteractionId = result.Metadata.ResponseId;

            return result;
        }
    }
}
