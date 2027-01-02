// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Engine.Storage;

/// <summary>
/// Identifies a provider-neutral storage operation.
/// </summary>
public enum StorageOperation
{
    Initialize = 0,
    Read = 1,
    Query = 2,
    Write = 3,
    Delete = 4,
    Migrate = 5
}
