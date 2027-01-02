// Copyright (c) 2025-2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Contracts;

/// <summary>
/// Contract implemented by storage-facing types that carry their persistence envelope.
/// </summary>
/// <typeparam name="TContract">Contract interface represented by the stored payload.</typeparam>
public interface IStoredContract<TContract>
    where TContract : class, IStoredContract<TContract>
{
    /// <summary>
    /// Envelope containing the serialized payload, version tag, and backing-location metadata for the contract instance.
    /// </summary>
    IObjectEnvelope<TContract>? Envelope { get; }
}
