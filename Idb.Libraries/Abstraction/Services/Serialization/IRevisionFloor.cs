// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Engine.Revisions;

/// <summary>Optional local writer capability. Returns a lower bound for the next newly generated
/// revision, including previously deleted records. Read only after initialization and under
/// exclusive ownership. No write, reservation or record enumeration is performed.</summary>
public interface IRevisionFloor
{
    long ReadRevisionFloor();
}
