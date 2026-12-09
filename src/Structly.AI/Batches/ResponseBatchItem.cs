namespace Structly.AI;

/// <summary>One typed response request with a unique application custom ID.</summary>
public sealed record ResponseBatchItem(string CustomId, StructuredRequest Request);
