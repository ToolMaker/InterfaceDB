# Preview.24 release verification

[Upgrade guide](preview24-release-notes.md) · [Runtime requirements](current-runtime.md) · [Package inventory](../Scripts/PackageProjects.json) · [Latest verification record](https://github.com/ToolMaker/InterfaceDB/blob/main/documentation/preview24-validation.md)

This is the preparation record for `1.0.0-preview.24`. The release tag fixes the
runtime source. Publication is confirmed separately on the default branch after
the signed packages have been downloaded and tested.

## Scope

- The same 18 MIT package IDs as preview.23, targeting .NET 10.
- Memory, File, SegmentCore and Atlas with the existing optional modules.
  The Studio viewer remains available from source.
- IDBT 4 on all TCP connections and a new lease protocol on typed connections.
  Upgrade clients and hosts
  together. Check [stored data requirements](current-runtime.md#required-formats)
  before installing on an existing store.

## Checks

The Windows release build passed with no warnings or errors. The project inventory
identified 14 standard suites and three container suites. A focused test verified
ordered reads, duplicate IDs, missing records and isolation of unsaved edits on
each local provider. See the [release procedure](releasing.md) for the full gates.
This release does not supply new comparative stress results, mobile device
qualification or a hardware power-loss test.

## Signed archive hashes

The [default-branch verification record](https://github.com/ToolMaker/InterfaceDB/blob/main/documentation/preview24-validation.md#signed-archive-hashes)
will list the signed archives after publication.
