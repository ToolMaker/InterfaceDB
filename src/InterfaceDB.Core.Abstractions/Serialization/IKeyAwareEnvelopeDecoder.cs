// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;

namespace InterfaceDB.Serialization;

/// <summary>
/// Optional capability for plain serializers. The supplied storage key may be reused only
/// if it exactly equals the encoded key. The stored value remains authoritative on mismatch.
/// </summary>
public interface IKeyAwareEnvelopeDecoder<TContract> where TContract : class, IStoredContract<TContract>
{
    IObjectEnvelope<TContract> Deserialize(byte[] data, string expectedKey);
}
