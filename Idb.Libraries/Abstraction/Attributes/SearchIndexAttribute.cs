// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Contracts;

[AttributeUsage(AttributeTargets.Interface | AttributeTargets.Class | AttributeTargets.Property | AttributeTargets.Field)]
public sealed class SearchIndexAttribute : Attribute
{
    public SearchIndexAttribute(SearchIndexMode mode = SearchIndexMode.Default)
    {
        Mode = mode;
    }

    public SearchIndexMode Mode { get; }
}
