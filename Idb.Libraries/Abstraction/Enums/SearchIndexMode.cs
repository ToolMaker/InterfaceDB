// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Contracts;

[Flags]
public enum SearchIndexMode
{
    Default = 0,
    Exact = 1,
    Range = 2,
    Prefix = 4,
    Suffix = 8,
    Contains = 16,
    /// <summary>All original scalar modes. Text analysis and embeddings are always explicit.</summary>
    All = Exact | Range | Prefix | Suffix | Contains,
    FullText = 32,
    Vector = 64
}
