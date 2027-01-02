// Copyright (c) 2025-2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System;
using InterfaceDB.Contracts;
using ContractPerson = InterfaceDB.Development.Samples.People.Contracts.Person.v1_0_0;

namespace InterfaceDB.Development.Samples.People.Storage.Person.v1_0_0;

public sealed class Student : ContractPerson.IPerson
{
    public Student(Guid id, string name, int age, string course)
    {
        Id = id;
        Name = name;
        Age = age;
        Role = "Student";
        Course = course;
    }

    public Guid Id { get; }
    public string Name { get; }
    public int Age { get; }
    public string Role { get; }
    public string Course { get; }
    public IObjectEnvelope<ContractPerson.IPerson>? Envelope { get; private set; }
}
