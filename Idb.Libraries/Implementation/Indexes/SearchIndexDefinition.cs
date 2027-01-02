// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Reflection;
using InterfaceDB.Contracts;

namespace InterfaceDB.Engine.Indexes;

internal sealed record SearchIndexDefinition(
    string Path,
    Type ValueType,
    SearchIndexMode Mode,
    Func<object, object?> Getter)
{
    internal bool DerivedText => (Mode & (SearchIndexMode.FullText | SearchIndexMode.Vector)) != 0;
    internal bool StoreProjection => DerivedText || (Encoded && ValueType == typeof(string));
    internal bool Protected { get; init; }
    internal bool Encoded { get; init; }

    // Only declared scalar indexes authorize filters. Synthetic join indexes do not.
    internal IReadOnlyList<MemberInfo> Accessors { get; init; } = [];
}
