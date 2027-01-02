// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Repositories.Envelopes;

/// <summary>
/// Describes a committed storage-level change observed for an envelope payload.
/// </summary>
public sealed record EnvelopeStorageChange(
    EnvelopeStorageChangeType ChangeType,
    string? OldPath,
    string? NewPath,
    Exception? Error = null);
