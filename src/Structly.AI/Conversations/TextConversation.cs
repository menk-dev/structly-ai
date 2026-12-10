namespace Structly.AI;

/// <summary>A free-text conversation with explicit output and configuration transitions.
/// Conversations retain responses at the provider. Failed turns can still be stored or billed.
/// Each branch advances only on success; unavailable retained history is not retried or restarted.</summary>
public sealed class TextConversation
{
    readonly ConversationBackend _backend;
    int _active;

    /// <summary>Creates a free-text conversation backed by a provider.</summary>
    public TextConversation(ConversationConfiguration configuration, ConversationBackend backend)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(backend);
        Configuration = configuration;
        _backend = backend;
    }

    /// <summary>Gets the immutable resolved configuration.</summary>
    public ConversationConfiguration Configuration { get; }

    /// <summary>Executes new user input, returns the generated text and advances this branch only on success.</summary>
    public async Task<StructuredResult<string>> ExecuteAsync(ConversationRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        Enter();
        try
        {
            return await _backend.ExecuteText(Configuration, request, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Volatile.Write(ref _active, 0);
        }
    }

    /// <summary>Creates an independent typed branch at the current position, preserving configuration and credentials.</summary>
    public StructuredConversation<T> ChangeOutput<T>(BoundOutput<T> output)
    {
        ArgumentNullException.ThrowIfNull(output);
        Enter();
        try
        {
            return new(output, Configuration, _backend.Branch());
        }
        finally
        {
            Volatile.Write(ref _active, 0);
        }
    }

    /// <summary>Creates an independent branch with explicitly resolved replacement configuration.</summary>
    public TextConversation ChangeConfiguration(ConversationConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        Enter();
        try
        {
            return new(_backend.Resolve(configuration), _backend.Branch());
        }
        finally
        {
            Volatile.Write(ref _active, 0);
        }
    }

    void Enter()
    {
        if(Interlocked.CompareExchange(ref _active, 1, 0) != 0)
            throw new InvalidOperationException("A conversation operation is already active.");
    }
}
