// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Serialization;

/// <summary>
/// Optional companion to deferred revisions. For an eligible plain update the
/// serializer can replace just the envelope revision and synchronization receipt
/// in an exclusively owned proposal. The encoded object must remain unchanged.
/// </summary>
public interface IDeferredEnvelopeMetadata : IDeferredEnvelopeRevision
{
    /// <summary>
    /// Return exactly the encoding of a regular save with these new header values.
    /// The caller supplies only freshly encoded, unshared buffers. Never pass stored bytes.
    /// </summary>
    byte[] WriteRevisionAndMetadata(byte[] owned, long expectedRevision, long newRevision, byte[] metadata);
}
