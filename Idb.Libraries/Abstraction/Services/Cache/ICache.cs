// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Engine.Caching;

public enum CacheRead { Bypass, ReadThrough, CacheOnly, Refresh }

/// <summary>Use immutable, value-comparable keys that distinguish repository, caller, scope, snapshot and selection.</summary>
public abstract record CacheKey;

/// <summary>The caller authorizes every access. Keys stay inside the trusted process.</summary>
public interface ICache<T> where T : class
{
    bool TryRead(CacheKey key, out T? value, out DateTimeOffset capturedAt);
    void Store(CacheKey key, T value, DateTimeOffset capturedAt, TimeSpan lifetime);
    void Invalidate(CacheKey key);
}
