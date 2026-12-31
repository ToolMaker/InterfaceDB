namespace InterfaceDB.Repositories.Relationships;

/// <summary>A writer overlapped every attempt. The operation returned no results and can be retried.</summary>
public sealed class RelationshipConcurrencyException()
    : InvalidOperationException("A stable read of both repositories was unavailable. Retry the linked query.");

/// <summary>A bounded linked read exceeded a configured work limit. Narrow the query or review the limit.</summary>
public sealed class RelationshipLimitException(string limit)
    : InvalidOperationException($"The linked read exceeded {limit}. Narrow the query or review its limits.")
{
    public string Limit { get; } = limit;
}
