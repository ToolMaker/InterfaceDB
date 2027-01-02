// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Engine.Revisions;

public interface IRevisionTimestampGenerator
{
    long Next(long observedRevisionTimestampUtcMicroseconds);
}
