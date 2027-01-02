// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Serialization;

/// <summary>
/// Optional capability for comparing the complete proposed encoding with committed bytes
/// before assigning the next revision. The provider calls this only for a plain update
/// under its normal concurrency guard. The serializer must be thread-safe.
/// </summary>
public interface IDeferredEnvelopeRevision
{
    /// <summary>
    /// True only when a revision affects no other encoded field, computed property,
    /// callback, checksum or authentication tag on this implementation.
    /// </summary>
    bool CanDeferRevision(Type implementation);

    /// <summary>
    /// Update just the revision in a newly serialized, exclusively owned buffer. Return
    /// that buffer or a replacement if the encoded size changed. The result must be
    /// identical to a normal serialization at the new revision. Never pass a read buffer.
    /// </summary>
    byte[] WriteRevision(byte[] owned, long expectedRevision, long newRevision);
}
