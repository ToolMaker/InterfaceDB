// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Engine.Caching;

/// <summary>A single writer domain's stamp for detached reads. Not a storage revision or a credential.</summary>
public interface ICacheGeneration
{
    /// <summary>Unavailable during changes and after an unknown outcome.</summary>
    Guid? Current { get; }

    /// <summary>Begin before changing data or permissions. Call Complete only after the outcome is known.</summary>
    ICacheChange BeginChange();
}

public interface ICacheChange : IDisposable
{
    /// <summary>Ends the change. Dispose without completion blocks future cached reads until recovery.</summary>
    void Complete();
}
