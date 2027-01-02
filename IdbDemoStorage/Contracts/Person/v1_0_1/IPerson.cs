// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System;
using System.IO;
using InterfaceDB.Contracts;

namespace InterfaceDB.Development.Samples.People.Contracts.Person.v1_0_1;

[StorageScope(VersionTag = "1.0.1")]
public interface IPerson : IStoredContract<IPerson>
{
    Guid Id { get; }
    string Name { get; }
    int Age { get; }
    string Role { get; }

    string Surname { get; set; }
}
