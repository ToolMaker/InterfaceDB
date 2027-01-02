// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Engine.Revisions;

public static class RevisionRules
{
    internal static bool Matches(bool isInsert, long? current, long expected, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return Matches(isInsert, current, expected);
    }

    public static bool Matches(bool isInsert, long? current, long expected)
        => isInsert ? current is null && expected == 0 : current.HasValue && current.Value == expected;
}
