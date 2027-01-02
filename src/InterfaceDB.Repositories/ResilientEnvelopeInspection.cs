// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Repositories.Resilient;

/// <summary>
/// Read-only inspection of local/remote repository extension metadata. A transport host
/// may use this after decoding an envelope to distinguish a synchronized deletion from
/// an ordinary upsert. This does not authenticate the envelope or authorize a mutation.
/// </summary>
public static class ResilientEnvelopeInspection
{
    /// <summary>
    /// Returns whether the metadata represents a deletion. Missing metadata is an ordinary
    /// non-resilient record. Foreign, malformed, oversized or unsupported metadata throws
    /// <see cref="InvalidDataException"/> so authorization callers can fail closed.
    /// </summary>
    public static bool IsTombstone(byte[]? extensionMetadata) =>
        ResilientEnvelopeMetadataCodec.Decode(extensionMetadata).IsTombstone;
}
