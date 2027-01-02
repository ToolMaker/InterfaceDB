// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Contracts;

/// <summary>
/// Defines the storage-format limit for opaque envelope extension metadata.
/// </summary>
public static class EnvelopeExtensionMetadataLimits
{
    /// <summary>
    /// Maximum number of extension-metadata bytes accepted for one envelope (64 KiB).
    /// </summary>
    public const int MaximumByteLength = 64 * 1024;

    // Reserved by the local/remote repository. A direct record projection cannot interpret
    // these bytes safely, because the record could be a tombstone.
    internal static ReadOnlySpan<byte> SynchronizationPrefix => "IDBR"u8;
}
