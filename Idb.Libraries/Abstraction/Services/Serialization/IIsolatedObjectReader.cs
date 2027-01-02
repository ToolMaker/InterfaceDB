// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;

namespace InterfaceDB.Repositories.Envelopes;

/// <summary>
/// Reader capability: returned objects are isolated from the committed cache, including
/// their nested data. Custom readers should implement this only when they uphold that guarantee.
/// </summary>
public interface IIsolatedObjectReader<TContract> : IObjectReader<TContract>
    where TContract : class, IStoredContract<TContract>
{
}
