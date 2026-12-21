# Preview.22 validation and publication

[Upgrade from preview.21](preview22-release-notes.md) · [Performance measurements](radixforge-sql-20261221.md) · [Release procedure](releasing.md)

This is the candidate record for `1.0.0-preview.22` on 21 December 2026.
The [release record on main](https://github.com/ToolMaker/InterfaceDB/blob/main/documentation/preview22-validation.md)
will include the workflow results and signed package hashes once verified.

## Local release checks

We restored the solution with dependency auditing and built in Release on Windows
with .NET SDK 10.0.403. The build completed with zero warnings and zero errors.
The vulnerability check covered direct and transitive packages.

| Check | Passed | Failed | Skipped |
| --- | ---: | ---: | ---: |
| Windows source, all 14 standard projects | 2,345 | 0 | 15 |
| Docker and Keycloak, all 3 container projects | 19 | 0 | 0 |
| Integration harness | 50 | 0 | 0 |

Local selection rules were checked independently. The release ran the full
project inventory. The public source, version, package boundary and isolated
relationship sample checks passed for the coordinated set of 18 packages.
The materialization, repository smoke and storage review checks also passed.

## Upgrade checks

- APICompat 10.0.403 compared each candidate package with its signed preview.21
  counterpart in strict baseline mode, including parameter names. It reported no
  breaking public API changes.
- Two separate .NET 10 applications used preview.21 and the candidate packages.
  For File, SegmentCore and Atlas, each version created a pair of records with the
  same long Unicode text. The other build reopened and edited one record and both
  builds verified the result. The checks covered exact, prefix, suffix and substring
  searches, saved revisions, isolation of unsaved edits and create/change event
  counts. The applications called `InitializeAsync` before searching a reopened store.
- The SegmentCore upgrade check reopened a preview.21 store and verified backup and
  restore with two entries at checkpoint generation 3. The separate SegmentCore pilot
  verified 2,100 restored records. Strict conversion also verified an encrypted
  record on each durable provider.
