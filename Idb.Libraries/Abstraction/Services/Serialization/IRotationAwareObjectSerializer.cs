// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;

namespace InterfaceDB.Serialization;

public interface IRotationAwareObjectSerializer<TContract>
    where TContract : class, IStoredContract<TContract>
{
    RotationAwareDeserializationResult<TContract> DeserializeForRead(byte[] data);
}

public sealed record RotationAwareDeserializationResult<TContract>(
    IObjectEnvelope<TContract> Envelope,
    byte[]? ReplacementPayload)
    where TContract : class, IStoredContract<TContract>;
