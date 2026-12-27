# Changelog

All notable changes to SyncFramework are documented here.
Format follows [Keep a Changelog](https://keepachangelog.com/en/1.0.0/).

---

## [Unreleased]

---

## [BIT.Data.Sync 4.0.0 · EF Core packages 10.1.0] — 2026-12-27

The server now finds conflicts, knows its devices, and starts new ones from a snapshot. The core goes to 4.0.0 because a pull throws another
exception type and deltas reach their store at another moment; see Changed. What is new on the server is off until you turn it on.

### Added
- `SyncCoordinator`: checks every push for conflicts, holds only the change in question, and sends the decision to every device (#61, #62). `PushOperationResponse.HeldDeltas` lists what waits. Needs row changes.
- `SyncPolicies`: one shared policy, special ones for some nodes, and rules per table and field; from code or a JSON file, changeable while the server runs (#70). Closed records (#55), late work (#53), the oldest app version with an optional converter (#56), and clock differences (#54).
- Device states: active, late, expired and blocked, with `BlockDeviceAsync`, `UnblockDeviceAsync` and `ExtendDeviceAsync` (#52).
- `SqliteSnapshotBuilder` and `FileSyncSnapshotStore` on the server, `InitializeAsync` on the device (#57, #58, #59).
- `SyncCoordinator.PurgeAsync` and `PurgeAfterDays`: remove deltas that every active device and the snapshot have, with a dry run and an archive (#60).
- `BIT.Data.Sync.Console`: a console for any ASP.NET Core app with `MapSyncConsole` (#65, #66).
- `SyncFramework.Server`: the command `syncframework`, a server with its console, as a `dotnet tool` (#63).
- `ISyncAgent`, `PromptSyncAgent` and `SyncAgentRunner`: an agent that proposes or decides conflicts, by table (#67).
- `SyncSigner`, `SigningSyncClient` and `ISyncKeyStore`: signed deltas and snapshots (part of #68).
- `EfSyncServerNode.Create`, `AddSyncMaintenance` and `RowChangeOperation.Upsert`.
- `OrderScenarioTests`: a mobile order app with an office client and three offline phones, lost connections and repeated pushes (#44). Tests marked `KnownIssue` show open problems and fail once the problem is fixed, so the mark gets removed.
- GitHub Actions workflow that runs the core and EF Core tests on every pull request, with SQL Server, PostgreSQL and MySQL.

- `TableWriteRules`: which tables each device or group of devices may insert into, update or delete from. Refused deltas are listed in `PushOperationResponse.RefusedDeltas` with the reason (#51).
- `SyncServerNode.Guards` and `IDeltaGuard`, to check pushed deltas, and `RowChangesOnlyGuard`, to refuse deltas with SQL (#50, #51).
- Device login for sync servers: `AddSyncDeviceLogin` with one token per device, or `AddSyncAccessControl` with the login of the application. A device can only push and fetch as itself, on its own nodes, and only an administrator can register nodes. Off by default (#49).
- `AccessDenied` in push and fetch responses, and `SyncFrameworkHttpClient.SetDeviceToken` (#49).
- The Dashboard reads its devices from the `SyncDevices` configuration and warns when there are none (#49).
- Delta format 2, turned on with `AddRowChangeDeltas`: a delta carries the changed rows, their original values, the last index the device had seen and the schema version, and no SQL. The receiver builds its own commands, only for tables and columns of its model and only by primary key, so no delta generators are needed (#50, #29).
- `AddRowChangeDeltas(acceptSqlDeltas: false)` refuses deltas in format 1, which run SQL text of the sender. By default clients keep writing format 1 and reading both, so turn format 2 on once every client has this version (#50).
- `DeltaProcessorBase.DeltaProblem`: tells the application when an update or delete matches no row, or a delta fails, and lets it stop or continue (#48).
- `EfDeltaProcessor.TrackAppliedDeltas` (on by default) remembers the applied deltas in a new table, `BitSyncAppliedDeltas`, in the data database. Turn it off when the database user may not create tables (#46).
- `SyncFrameworkDbContext.UseDeltaOutbox` (on by default) saves each change and its delta in one transaction, through a new table, `BitSyncOutbox`, in the data database. Turn it off when the database user may not create tables (#71).
- `IDeltaOutbox.FlushDeltasAsync`: moves waiting deltas to their delta stores. A push does it first (#71).

### Removed
- The pages of `SyncFramework.Dashboard`. The console replaces them; its export replaces Replay, which copied deltas and did not rebuild data (#63).

### Changed
- Inside a transaction of the application, the delta reaches the delta store at the next save or push after the commit, no longer during `SaveChanges` (#71).
- When the delta store fails, `SaveChanges` succeeds, because the change and its delta are safe in the outbox. The next save or push tries again, and a push throws the error (#71).
- `EfDeltaProcessor` throws `DeltaProcessingException`, which names the delta and holds the original error as `InnerException`, instead of the provider's exception. Code that catches `DbException` around a pull must catch it instead (#48).
- `EfDeltaProcessor` raises `ProcessedDelta` once per delta, after it is committed, instead of once per command (#46).
- `EfDeltaStore.SaveDeltasAsync` raises `SavingDelta` for the whole batch before it saves, and `SavedDelta` after all of it is saved. With an `EfSequenceService` on the same database, a batch is saved completely or not at all.
- New delta databases get a unique index on `DeltaId`. Existing ones keep working without it, but looking for repeated deltas is slower and only one server process at a time is protected. To add it, first remove repeated deltas, then:
  - SQLite and PostgreSQL: `CREATE UNIQUE INDEX "IX_Deltas_DeltaId" ON "Deltas" ("DeltaId");`
  - SQL Server: `ALTER TABLE [Deltas] ALTER COLUMN [DeltaId] nvarchar(128) NULL; CREATE UNIQUE INDEX [IX_Deltas_DeltaId] ON [Deltas] ([DeltaId]) WHERE [DeltaId] IS NOT NULL;`
  - MySQL: ``ALTER TABLE `Deltas` MODIFY `DeltaId` varchar(128) NULL; CREATE UNIQUE INDEX `IX_Deltas_DeltaId` ON `Deltas` (`DeltaId`);``

### Fixed
- Studio: Purge Deltas cleared the first node instead of the selected one (#64).
- `EfDeltaStore.GetDeltaAsync` compared the delta id with the index and never found a delta (#51).
- Saving a row with an enum column failed while delta tracking was on (#50).
- Dates and binary data in format 1 deltas were applied as text or refused. They are now read back as they were saved, to the millisecond, also from deltas that are already stored (#50).
- An app closed between saving a change and saving its delta kept a change that never synced. A transaction that was rolled back left a delta that did (#71).
- A push repeated after a lost reply was stored twice, and other clients then failed on the second copy. Delta stores now keep one copy per `DeltaId` and the repeated push succeeds (#45).
- With two pushes at once, a client could pull the higher index before the lower one was saved and never receive the lower one. Indexes now become visible in order (#47).
- An interrupted pull could leave an order without all its lines, and the next pull then failed on what was already there. Each delta is applied completely or not at all, and only once (#46).
- A failed fetch was reported as "Nothing to receive"; `PullAsync` now keeps the error message (#48).
- `EfDeltaStore` returned deltas in no defined order; every fetch is now sorted by index (#47).

---

## [BIT.Data.Sync 3.0.0 · EF Core packages 10.0.0] — 2026-10-28

The first release built for .NET 10, and the first published since BIT.Data.Sync 2.34.0 and the EF Core packages
9.2.33 (both net9.0). It also ships the changes listed under 10.0.0 below, which were never published. The core goes
to 3.0.0 because it drops net9.0 and `SimpleDatabase.Update`/`Delete` change their return type. The EF Core packages
follow EF Core's major version. `BIT.Data.Sync.EfCore.MySql` is new and replaces `BIT.Data.Sync.EfCore.Pomelo.MySql`,
which gets no further releases.

### Added
- **`SyncFrameworkInMemoryClient`** (`BIT.Data.Sync.Client`): an `ISyncFrameworkClient` that talks to an `ISyncFrameworkServer` in the same process, with no HTTP. It answers Push, Fetch and HandShake as `SyncControllerBase` does and copies deltas at the boundary, as serialization would. For tests, simulations and apps that host their own server.
- `InMemorySyncServerTests`: three databases converge through an in-memory server; updates and deletes propagate; pushing never renumbers a client's own deltas; an unknown node fails with a message.

### Changed
- Packages updated to the latest stable .NET 10 releases: EF Core 10.0.14, Npgsql EF 10.0.3, MySql.EntityFrameworkCore 10.0.12, ASP.NET Core 10.0.14, test SDK 18.11.0, NUnit 3.14.0 (NUnit 4+ would need the classic asserts rewritten), MudBlazor 8.15.0.
- `BIT.Data.Sync.AspNetCore` uses the shared framework (`Microsoft.AspNetCore.App`) instead of `Microsoft.AspNetCore.Mvc.Core` 2.2.5.
- **Breaking (binary):** `SimpleDatabase.Update` and `Delete` return `Task` instead of `async void`, so callers can await them and see their exceptions. Source-compatible; already-compiled callers of these two methods must be rebuilt.
- The cross-database EF Core tests are skipped, with the missing connection strings named, instead of failing when SQL Server, PostgreSQL and MySQL are not available.

### Removed
- **`BIT.Data.Sync.EfCore.Pomelo.MySql`**, finishing the move to the official MySQL driver that 10.0.0 started: Pomelo has no EF Core 10 release. The playground and the Studio now use `MySqlDeltaGenerator` from `BIT.Data.Sync.EfCore.MySql`, which is also now in `All.sln`. The `MySqlPomelo` updater alias stays so deltas stored by Pomelo clients remain readable.

### Fixed
- `MemoryDeltaStore`: a client that pulled before its first push had its push cursor set to the server's index, which counts ahead of the client's own, so its deltas were never pushed. A pull now sets only the pull cursor, and an identity with no push yet reads as nothing pushed. Found while syncing Creatura's work ledger; covered by `ADatabaseThatPullsBeforeItsFirstPushStillPushesAllItsDeltas`.
- `SyncFrameworkServer`: the explicit `ISyncFrameworkServer.RegisterNodeFunction` threw `NotImplementedException`, so the server failed when used through its interface.
- `SyncFrameworkHttpClient.PushAsync` returned `null` on a non-success HTTP status; it now returns a failed response with the status and body.
- `MemoryDeltaStore`: a push moved the pull cursor to the client's own push index, so after pushing a client skipped other clients' deltas with lower server indexes; and the pull cursor came back `null` for a status created by a push.
- `SyncControllerBase.Push` returned `Success = false` with no message for three kinds of exception.
- The solution did not build: `SynFrameworkStudio.Module` failed its restore with NU1605 (SqlClient, Azure.Identity, IdentityModel.Tokens.Jwt downgrades).
- Release builds failed on macOS, Linux and CI: each package's `CopyPackage` step copied to `$(USERPROFILE)\Documents\MyNugets`, which is `/Documents` where `USERPROFILE` is unset. The step now runs only when `USERPROFILE` is set, so the Windows local feed works as before.

### Security
- No known vulnerable package remains, transitive included. Removed or overridden: Newtonsoft.Json 9.0.1, SQLitePCLRaw.lib.e_sqlite3 2.1.11, System.Security.Cryptography.Pkcs 8.0.1 and 9.0.x, System.Security.Cryptography.Xml 8.0.2, MessagePack 3.1.4.

---

## [10.0.0] — 2026-04-01 (never published; shipped in the release above)

### Added
- **SyncFramework.Dashboard** — new Blazor Server admin UI (`src/Tools/SyncFramework.Dashboard`)
  - Nodes page: lists all active nodes with delta count and store type
  - Add Node page: spin up new nodes dynamically (Memory or SQLite store)
  - Replay page: fetch all deltas from a node and replay them into a SQLite database for inspection
  - Sync API endpoint (`/sync/*`) via `SyncControllerBase` — fully functional server included
  - Bootstrap 5 + Bootstrap Icons via CDN, no npm/build step required
- **`MySqlDeltaGenerator`** in `BIT.Data.Sync.EfCore.MySql` — delta generator for the official Oracle MySQL EF Core provider, using reflection to access internal types (`MySQLUpdateSqlGenerator`, `MySQLSqlGenerationHelper`, `MySQLTypeMappingSource`)
- **`MySqlOfficial`** updater alias in `SyncFrameworkDbContextExtensions` for `MySQLUpdateSqlGenerator`

### Changed
- **MySQL provider migrated from Pomelo to official Oracle driver**
  - `Pomelo.EntityFrameworkCore.MySql` 9.0.0 was incompatible with EF Core 10 at runtime (`MissingMethodException` on `AbstractionsStrings.ArgumentIsEmpty`)
  - Replaced with `MySql.EntityFrameworkCore` 10.0.1 (official Oracle driver, fully EF Core 10 compatible)
  - `EfCoreMySqlVersion` updated to `10.0.1` in `Directory.Build.props`
  - `AddEntityFrameworkMySQL()` added to `AddSyncFrameworkForMySql` extension (required for `IUpdateSqlGenerator` DI resolution)
  - Tests updated to use `UseMySQL()`, `MySqlDeltaGenerator`, and `AddSyncFrameworkForMySql`
- **Target framework** upgraded to `.NET 10.0`
- **EF Core packages** upgraded to `10.0.0` / `10.0.1`

### Fixed
- **Test isolation bug** in `EfDeltaStoreTests` — `SetAndGetLastProcessedDelta_Test` and `GetDeltasAsync_Test` shared the same in-memory database name (`nameof(SaveDeltasAsync_Test)`), causing intermittent count failures. Each test now uses its own unique database name.
- **Linux environment variable loading** in `AllDatabaseTests.LoadConnectionStrings` — `EnvironmentVariableTarget.User` is Windows-only; changed to default (process-level) so tests work correctly on Linux
- **Build error NU1107** in `BIT.Data.Sync.EfCore.Pomelo.MySql` — added direct `Microsoft.EntityFrameworkCore.Relational` reference to resolve version conflict (Pomelo package retained in solution for reference)

### Tests — All 6 passing on .NET 10 against real databases
| Test | Database | Result |
|---|---|---|
| `SyncFramework_CrossDatabaseSync_SuccessfullyExchangesData` | SQL Server + SQLite + PostgreSQL + MySQL | ✅ |
| `DeltasMarkedAsSentAfterPush` | SQL Server | ✅ |
| `SaveDeltasAsync_Test` | In-memory | ✅ |
| `SetAndGetLastProcessedDelta_Test` | In-memory | ✅ |
| `GetDeltasAsync_Test` | In-memory | ✅ |
| `PurgeDeltasAsync_Test` | In-memory | ✅ |

---

## [2.0.1-beta]

### Added
- `IDeltaStore.GetDeltaAsync(string deltaId, CancellationToken)` — fetch a single delta by ID
- `ISyncServer.GetDeltaAsync(string nodeId, string deltaId, CancellationToken)`
- `ISyncServerNode.GetDeltaAsync(string deltaId, CancellationToken)`

---

## [2.0.0-beta]

### Added
- `ISyncServerWithEvents` interface
- `ISyncServerNodeWithEvents` interface
- `IDeltaStoreWithEvents` interface
- `IDeltaProcessorWithEvents` interface

---

## [1.0.12]

### Changed
- EF Core package versions updated:
  - `EfCorePostgresVersion` → 8.0.4
  - `EfCorePomeloMysqlVersion` → 8.0.2
  - `EfCoreSqliteVersion` → 8.0.5
  - `EfCoreSqlServerVersion` → 8.0.5

---

## [1.0.4]

### Added
- `AddSyncServerWithDeltaStoreNode` extension method in `AspNetCoreServiceExtensions`

---

## [1.0.3]

### Changed
- `IDelta.Index` is now a read/write `string` property
- `DeltaStoreBase` constructor now requires `ISequenceService`
- `IDeltaProcessor` exposes `ISequenceService SequenceService { get; }`

### Fixed
- `IDeltaStoreExtensions.CreateDeltaCore` now saves delta creation date in UTC

---

## [7.0.3.2]

### Added
- `AddSyncFrameworkForMysql`, `AddSyncFrameworkForNpgsql`, `AddSyncFrameworkForSqlite`, `AddSyncFrameworkForSqlServer` extension methods
- `BIT.Data.Sync.AspNetCore` package — hosts controllers and sync server extensions
- `AddSyncServerWithMemoryNode` and `AddSyncServerWithNodes` to `AspNetCoreServiceExtensions`
- `SyncServer` sample project

---

## [1.0.1]

### Added
- `ISequenceService` — interface for delta sequence number generation
- `EfSequenceService` and `MemorySequenceService` implementations

### Changed
- Delta index comparison now uses strings instead of GUIDs

### Breaking Changes
- Delta indexes changed from `Guid` to `string`

---

## [1.0.0]

### Added
- `Date` property in `IDelta` (prevents null exceptions when date not supplied)
- `DateTimeOffset` registered as known type in `SerializeHelper`
- New functions in `IDeltaStore` to support multiple client nodes on a single store
- Sample console application (`src/SyncFramework.Console`)
- Sample `SyncServer` project

### Fixed
- `SyncFrameworkBatchExecutor`: parameter naming bug — was generating `parameter1` instead of `@p1`, `@p2`, etc.
- `Delta.cs`: default date set to prevent exceptions in edge cases
