// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Repositories.Envelopes;

/// <summary>Explicit infrastructure semantics. Every mode conditionally checks the destination's expected revision.</summary>
public enum EnvelopeRevisionAction { Advance, Import, MetadataOnly }

public sealed record EnvelopeWriteCondition(long ExpectedRevision, EnvelopeRevisionAction Action = EnvelopeRevisionAction.Advance,
    long SourceRevision = 0, byte[]? ExpectedExtensionMetadata = null, bool ExpectedMissing = false)
{
    // Operation-local metadata. Propagate an explicitly quiet import through composed providers.
    internal bool QuietImport { get; init; }

    // A composed application update proposes a new delivery receipt only if
    // the domain payload changes. The ordinary/unsupported path still receives
    // the full proposed metadata. Never set this on imports, deletes or acks.
    internal byte[]? ExtensionMetadataOnChange { get; init; }
}
