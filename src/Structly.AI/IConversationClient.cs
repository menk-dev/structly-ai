namespace Structly.AI;

/// <summary>Creates provider-backed structured and free-text conversations.</summary>
public interface IConversationClient
{
    /// <summary>Creates a typed conversation from a task without resolving credentials or sending HTTP.</summary>
    StructuredConversation<T> CreateConversation<T>(StructuredTask<T> task, ConversationOptions? options = null);

    /// <summary>Creates a typed conversation from bound output without resolving credentials or sending HTTP.</summary>
    StructuredConversation<T> CreateConversation<T>(BoundOutput<T> output, ConversationOptions? options = null);

    /// <summary>Creates a free-text conversation without resolving credentials or sending HTTP.
    /// Options must supply nonblank instructions; the model falls back to the client default.</summary>
    TextConversation CreateTextConversation(ConversationOptions options);
}
