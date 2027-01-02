// Copyright (c) 2027 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB


namespace InterfaceDB.Engine.Indexes;

/// <summary>The logical use of a property, independent of the physical index chosen.</summary>
public enum QueryAccessOperation { Filter, Exact, FullText, Vector, Order, Read, Join }

/// <summary>Host-validated identity. Embedded policies may inject their own current-user service.</summary>
public readonly record struct QueryIdentity(string Authority, string UserId,
    IReadOnlyDictionary<string, IReadOnlyCollection<string>> Memberships);

/// <summary>One query field, without literals. Store is the registration key or server alias.
/// Scope and Identity are supplied by the server when it evaluates a wire predicate.</summary>
public readonly record struct QueryAccessRequest(Type Contract, Type RowType, string PropertyPath,
    QueryAccessOperation Operation, object? Store, string? Scope = null, QueryIdentity? Identity = null);

/// <summary>Additional permission for using an index field. Return false to reject the whole query.
/// Implementations must be thread safe. Grants never widen a record view or data partition.</summary>
public interface IQueryAccessPolicy
{
    bool IsAllowed(in QueryAccessRequest request);
}

/// <summary>
/// Opt into property visibility and separate join-key permissions. Register this implementation
/// as IQueryAccessPolicy. IsAllowed receives Read for returned properties (including unindexed
/// fields) and Join for relationship keys. A hidden property prevents returning a complete row.
/// For confidentiality on the wire, expose only approved properties in the server record view.
/// </summary>
public interface IPropertyAccessPolicy : IQueryAccessPolicy
{
    /// <summary>
    /// Explicit exception for a permitted operation on an unreadable field, e.g. joining on
    /// an opaque key. The operation must also pass IsAllowed. Never grants Read permission.
    /// Deny by default because matches, order and counts can reveal hidden values.
    /// </summary>
    bool IsAllowedWhenHidden(in QueryAccessRequest request) => false;
}
