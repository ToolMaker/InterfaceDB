// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;

namespace InterfaceDB.Engine.Caching;

/// <summary>Notifies an optional cache directory after an existing envelope is hydrated in place.</summary>
public interface ICachedEnvelopeTracker<TContract> where TContract : class, IStoredContract<TContract>
{
    /// <summary>Refreshes only if this exact envelope is still present; never restores removed entries.</summary>
    void RefreshCachedObject(IObjectEnvelope<TContract> envelope);
}
