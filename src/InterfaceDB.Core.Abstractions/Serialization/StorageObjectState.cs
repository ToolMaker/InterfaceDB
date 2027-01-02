// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Contracts;

/// <summary>
/// Describes whether an envelope still represents an active persisted object.
/// </summary>
public enum StorageObjectState
{
    Active = 0,
    Deleted = 1
}
