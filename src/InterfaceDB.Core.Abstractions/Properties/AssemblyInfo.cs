// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("Idb.Libraries")]
[assembly: InternalsVisibleTo("InterfaceDB.Commercial.Repositories")]
[assembly: InternalsVisibleTo("InterfaceDB.Serialization.MessagePack")]
[assembly: InternalsVisibleTo("InterfaceDB.Serialization.Protobuf")]
[assembly: InternalsVisibleTo("InterfaceDB.Storage.AtlasCore")]
[assembly: InternalsVisibleTo("InterfaceDB.Storage.SegmentCore")]
[assembly: InternalsVisibleTo("InterfaceDB.Transport")]
[assembly: InternalsVisibleTo("InterfaceDB.Transport.Tests")]
[assembly: InternalsVisibleTo("InterfaceDb.IntegrationTests")]
[assembly: InternalsVisibleTo("InterfaceDb.Tests")]
[assembly: InternalsVisibleTo("StorageBenchmarks.Transactions")]
