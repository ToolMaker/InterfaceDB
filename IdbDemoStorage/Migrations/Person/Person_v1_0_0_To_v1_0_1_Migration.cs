// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System;
using System.IO;
using System.Runtime.Serialization;
using InterfaceDB.Contracts;
using InterfaceDB.Contracts.Migrations;

namespace InterfaceDB.Development.Samples.People.Migrations;

public sealed partial class Person_v1_0_0_To_v1_0_1_Migration : InterfaceDB.Development.Samples.People.Contracts.Person.v1_0_0.IPerson, InterfaceDB.Development.Samples.People.Contracts.Person.v1_0_1.IPerson, IMigration
{
    [IgnoreDataMember]
    public IObjectEnvelope<InterfaceDB.Development.Samples.People.Contracts.Person.v1_0_0.IPerson>? LegacyEnvelope { get; set; }

    [IgnoreDataMember]
    public IObjectEnvelope<InterfaceDB.Development.Samples.People.Contracts.Person.v1_0_1.IPerson>? CurrentEnvelope { get; set; }

    public string SourceVersion => "1.0.0";
    public string TargetVersion => "1.0.1";

    [IgnoreDataMember]
    IObjectEnvelope<InterfaceDB.Development.Samples.People.Contracts.Person.v1_0_0.IPerson>? IStoredContract<InterfaceDB.Development.Samples.People.Contracts.Person.v1_0_0.IPerson>.Envelope
        => LegacyEnvelope;

    [IgnoreDataMember]
    IObjectEnvelope<InterfaceDB.Development.Samples.People.Contracts.Person.v1_0_1.IPerson>? IStoredContract<InterfaceDB.Development.Samples.People.Contracts.Person.v1_0_1.IPerson>.Envelope
        => CurrentEnvelope;

    public Guid Id { get; set; }

    public string Name { get; set; } = string.Empty;

    public int Age { get; set; }

    public string Role { get; set; } = string.Empty;

    public string Surname { get; set; } = string.Empty;

    public bool Up()
    {
        // v1.0.1 adds Surname. Preserve all shared members and initialize the new value.
        Surname = string.IsNullOrWhiteSpace(Surname) ? "Unknown" : Surname;
        return true;
    }

    public bool Down()
    {
        // v1.0.0 has no Surname member; the shared members already represent the legacy shape.
        return true;
    }
}
