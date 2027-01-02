<!--
Copyright (c) 2026 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# Contract Versioning And Migrations

> **Preview.24.** See [the upgrade requirements](current-runtime.md) before using this guide with existing databases.

InterfaceDB treats a stored interface version as a persistence contract. Do not edit an already-persisted contract shape in place. Create a new baseline, implement an adjacent migration, and then move the repository's `ActiveVersion` forward.

## Inspect the running baseline

`IRepository<TContract>.RunningVersion` reports the contract baseline selected by the repository.
The built-in local repository reports its configured `ActiveVersion`; custom implementations may
return `null` when they do not expose a selection. This value is not the NuGet package version or
proof that every stored record has been converted: lazy and tolerant migration can retain older
records. The local repository's configuration remains responsible for activation. The public
`ContractRepositoryType.Remote` marker is an extension point and does not perform version negotiation.

## Choose A Runtime Strategy

| Strategy | Behavior | Typical use |
|---|---|---|
| `None` | No version conversion is attempted. | A new store or a contract that has never changed. |
| `Lazy` | Converts an older object when it is read. A failed conversion leaves the legacy record available. | Large stores where startup time matters. |
| `EagerStrict` | Converts all older records during initialization and fails startup on any error. | Controlled deployments that require an all-current store. |
| `EagerTolerant` | Attempts all conversions during initialization and retains records that fail. | Recovery and staged cleanup workflows. |

## Create Or Increment A Baseline

Run the maintenance tool from the repository root. Point it either at the contract-baseline root or at an options file that contains `ContractPath`, `ImplementationsPath`, and `MigrationsPath`.

```powershell
dotnet run --project MigrationTool -- `
  baseline Person `
  --contracts-dir .\IdbDemoStorage\Contracts\Person `
  --storage-dir .\IdbDemoStorage\Storage\Person `
  --migration-dir .\IdbDemoStorage\Migrations\Person `
  --increment patch
```

For an existing options class:

```powershell
dotnet run --project MigrationTool -- `
  baseline Person `
  --config-file-dir .\IdbDemoStorage\Options\PersonOptions.cs `
  --increment patch
```

The tool creates an immutable baseline manifest and, when two adjacent versions exist, scaffolds the missing migration. Review generated files before compiling or touching production data.

## Implement The Migration

A migration implements the source contract, target contract, and `IMigration`. Its state is deserialized from the old payload; `Up()` maps or initializes the new shape.

```csharp
using Idb.Libraries.Abstractions.Services.Migrations;

public sealed class Person_1_0_0_To_1_0_1 :
    Contracts.v1_0_0.IPerson,
    Contracts.v1_0_1.IPerson,
    IMigration
{
    public string SourceVersion => "1.0.0";
    public string TargetVersion => "1.0.1";

    public bool Up()
    {
        Surname = string.IsNullOrWhiteSpace(Surname) ? "Unknown" : Surname;
        return true;
    }

    public bool Down() => true;

    // Implement members from both versioned contracts, including their envelopes.
}
```

Keep migrations deterministic and side-effect free. Preserve unchanged values explicitly, initialize new required values deliberately, and never silently discard data in `Down()` without documenting that decision.

## Register And Activate

Register every migration before the repository, select a strategy, and set the options object's `ActiveVersion` to the target version:

```csharp
services.AddSingleton<IMigration, Person_1_0_0_To_1_0_1>();
services.AddRepository<Contracts.v1_0_1.IPerson>(
    personOptions,
    MigrationStrategyType.EagerStrict);
```

`InitializeAsync()` executes eager strategies. Lazy conversion runs on access. Migration chains must form an unambiguous path from every stored source version to the active version; missing, duplicate, or cyclic definitions are rejected.

## Migrate A SegmentCore Store

SegmentCore migration is an explicit provider maintenance operation. It never scans sibling
directories automatically, never deletes the source, and requires source and target to be
different store roots. Register the complete `IMigration` chain, configure the repository at the
target `ActiveVersion`, initialize it, and then invoke:

```csharp
var maintenance = provider.GetSegmentCoreMaintenance<IPerson>();

SegmentCoreMigrationResult result = await maintenance.MigrateFromAsync(
    sourceStoreDirectory: @"D:\Data\People\.segment-core\1.0.0",
    sourceVersion: "1.0.0",
    options: new SegmentCoreMigrationOptions
    {
        BatchSize = 256,
        ContinueOnError = false,
        VerifyAfterMigration = true
    });

Console.WriteLine(
    $"Migrated {result.Migrated:N0}; already present {result.AlreadyPresent:N0}; " +
    $"failures {result.Failures.Count:N0}.");
```

The operation reads current envelopes using the registered serializer, decrypts them with the
configured provider encryptor, executes each adjacent migration, writes target envelopes through
normal atomic SegmentCore batches, publishes a target checkpoint, and optionally runs integrity
verification. Existing physical keys are skipped, making a stopped run resumable. Strict mode is
the default; `ContinueOnError = true` records per-object failures and continues. Retain the source
and its encryption keys until application-level verification and backup promotion are complete.

For each record being migrated, a canonical envelope's stored version must parse as a
`System.Version` equal to `sourceVersion`. Missing, malformed, or different versions are rejected
before `Up()` executes for that record. Headerless legacy DTO payloads have no embedded version and
continue to use the explicitly supplied source version. Validation is per record: previously
committed batches remain if a later record fails, and tolerant mode records the failure and continues.

Property-encrypted values are restored into the first migration DTO before its `Up()` method runs.
The DTO must expose an unambiguous readable/writable property with each source encrypted field's
CLR property name and a compatible declared type, including fields being renamed or removed by
the migration. A MessagePack key alias does not change that CLR field name. Unreadable ciphertext
or an unmappable field fails the record rather than discarding its value. Later migration steps
receive the previous step's output; normal target writes encrypt the final values again, preserving
intentional updates and nulls. Keep source fields in the migration DTO until `Up()` has handled them.

The target import preserves the positive source revision and up to 64 KiB of opaque extension metadata.

### Serializer capability

An application version change can keep its provider and on-disk envelope format.
The built-in MessagePack serializer implements `IContractMigrationCodec` for that
case. A custom serializer that needs contract migrations must implement the same
capability and be registered with DI. The codec validates the source envelope,
decodes each registered `IMigration` type and encodes the next step. A stored type
name cannot select executable migration code. File, SegmentCore and Atlas use the
codec on the decrypted source and carry the original revision into the import.
A serializer without this capability cannot execute this migration chain.
Ordinary reads and writes do not require an application migration codec.

## Deployment Checklist

1. Back up the data root and encryption keys.
2. Test against a copy containing every known stored version and concrete implementation.
3. Verify success, failure, restart, and rollback behavior.
4. Prefer `EagerStrict` when deployment must stop on the first incompatible record.
5. Do not remove old contracts or migration steps while older payloads or backups may still require them.

The executable integration harness covers adjacent and chained migration behavior, strict and tolerant failures, lazy migration, concurrent initialization, and encrypted migration paths.
