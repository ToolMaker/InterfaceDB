// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;

namespace InterfaceDB.Repositories.Envelopes;

/// <summary>
/// Result of applying a storage change to the envelope cache.
/// </summary>
public sealed record EnvelopeStorageChangeResult<TContract>(
    EnvelopeStorageChangeType ChangeType,
    IObjectEnvelope<TContract>? OldEnvelope,
    IObjectEnvelope<TContract>? NewEnvelope)
    where TContract : class, IStoredContract<TContract>;
