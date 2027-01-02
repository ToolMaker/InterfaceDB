### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|------
IDB006 | InterfaceDB.Queries | Error | A filter property must have a declared search index
IDB007 | InterfaceDB.Queries | Error | A filter cannot pass an entire row to an opaque predicate
IDB008 | InterfaceDB.Queries | Warning | A search index over encrypted data exposes values in authorized memory
IDB009 | InterfaceDB.Queries | Error | A typed search selector requires the declared index mode
IDB010 | InterfaceDB.Tracking | Warning | A tracked property needs an unimplemented partial declaration
IDB011 | InterfaceDB.Indexes | Warning | Select a recovery strategy for persisted indexes that can fall out of sync
IDB012 | InterfaceDB.Tracking | Warning | Object-local tracking needs a sealed partial stored class
