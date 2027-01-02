// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Engine.Storage.Atlas;
public sealed partial class AtlasCoreStore
{
    private string MaintenanceGroupDirectoryName(int group) => _placement.GroupDirectoryName(group);
}
