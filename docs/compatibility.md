# Compatibility matrix

## Source changes since preview 2

The current API comparison matches 665 of 849 entries with 184 missing and no extras. The remaining missing entries concern replication and remote data access. UpgradePublicTracking, SqlCeTransactionInProgressException and its serialization override are present. Synthetic error 25126 selects that exception in both providers. A live operation that produces this error remains unverified.

An unchanged Framework-compiled client exercises overlapping local transactions on one connection under .NET 10. The tests cover isolation from autocommit commands, out-of-order completion, rollback, schema visibility, command reuse and close. Simultaneous writers still serialize per file.

## 0.1.0-preview.2

This preview adds CE 4 primary-key and GUID change tracking. The API comparison covers 662 of 849 reference entries, with 187 missing and no extra entries. Preview 1 covered 626 entries. The counts measure public signatures, not behavioral equivalence.

Reference provider: Microsoft SQL Server Compact 4.0.8876.1. Package asset: `lib/net8.0/System.Data.SqlServerCe.dll`. Assembly identity: System.Data.SqlServerCe, Version=4.0.0.0, Culture=neutral, PublicKeyToken=null.

| Host | Runtime | Verification | Result |
| --- | --- | --- | --- |
| Windows ARM64 | .NET 8.0.34 | Isolated package client and managed interoperability suite | Passed |
| Windows ARM64 | .NET 10.0.15 | Isolated package client and unchanged Framework-compiled client | Passed |
| Windows x64 process on ARM64 | .NET 8.0.34 and 10.0.15 | Isolated package client | Passed |
| Windows x86 process | Original CE 4 runtime | Native verification and mutation of generated files, followed by managed reopen | Passed |
| Linux | .NET 8 and 10 | CI job configured | Pending |
| macOS | .NET 8 and 10 | CI job configured | Pending |
| .NET Framework runtime | Managed provider | Outside the package target | Unsupported |

The isolated client covers encrypted creation, transactional DDL, parameterized insert and update, immediate commit, verification, readback and tracked deletion. A passing row covers only the indicated test suite. See the [migration guide](migration.md) for reproduction steps and the [main README](../README.md) for native comparison commands.

| Area | Tested subset | Remaining gaps |
| --- | --- | --- |
| API contract | 662 of 849 reference entries, no extra entries | Replication, remote access, UpgradePublicTracking and SqlCeTransactionInProgressException. Attributes and binary loading require additional checks. |
| Change tracking | Enable and disable, context, change columns, tombstones, overlapping commits and retention cleanup | Tracking upgrades, compaction of tracked schemas, schema changes after enabling tracking |
| Storage | CE 4 plain and AES-128/SHA-256, selected CE 3.5 SP2 upgrades, multi-page rows and large values | Other format versions, encryption modes, collations, deeper indexes and damaged catalogs |
| Writes | SQL and cursor writes, primary and unique keys, foreign key actions, identity columns, defaults and selected schema changes | Additional DDL, crash recovery and cross-process contention |
| Queries | Parameters, filters, selected joins and subqueries, grouped aggregates and scrollable cursors | General expressions, writable joins, query-plan-dependent cursor behavior |
| Transactions | Local rollback and commit, read isolation, local System.Transactions scopes | Multiple concurrent transactions on one connection, distributed promotion, native lock and flush timing |
| Deployment | One managed library, no package dependencies, namespace and assembly name retained | Strong-name enforcement, additional consumer binaries and release qualification |

Run `dotnet run -c Release --project tests -- --contract` for the current member-level difference. A matching signature alone does not establish matching runtime behavior.
