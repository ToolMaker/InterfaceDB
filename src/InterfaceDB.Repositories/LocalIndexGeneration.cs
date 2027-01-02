// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Repositories;

// An owner can advance a derived inventory only by the physical changes it
// committed. An overlapping writer, disabled index or in-flight publication
// invalidates that shortcut. A generation is never a durable cursor.
internal static class LocalIndexGeneration
{
    internal static long? Advance(long? previous, long? observed, int changes) =>
        previous is { } start && observed == unchecked(start + changes) ? observed : null;
}
